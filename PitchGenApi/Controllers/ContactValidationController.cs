using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.SqlClient;
using Newtonsoft.Json;
using PitchGenApi.Background;
using PitchGenApi.Database;
using PitchGenApi.Interfaces;
using PitchGenApi.Model;
using PitchGenApi.Model.DTOs;
using PitchGenApi.Services;

namespace PitchGenApi.Controllers
{
    /// <summary>
    /// Audience Assurance: the saved targeting briefs, the validation runs and
    /// their results.
    ///
    /// Runs are queued rather than executed here. A hundred contacts with web
    /// search enabled takes minutes, so the caller gets a job id back at once
    /// and polls <c>job/{id}</c> while the background worker does the work.
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    public class ContactValidationController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly IContactValidationService _validationService;
        private readonly IValidationSettingsService _validationSettings;
        private readonly ValidationRunnerDiagnostics _runnerDiagnostics;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly ILogger<ContactValidationController> _logger;

        public ContactValidationController(
            AppDbContext context,
            IContactValidationService validationService,
            IValidationSettingsService validationSettings,
            ValidationRunnerDiagnostics runnerDiagnostics,
            IServiceScopeFactory scopeFactory,
            ILogger<ContactValidationController> logger)
        {
            _context = context;
            _validationService = validationService;
            _validationSettings = validationSettings;
            _runnerDiagnostics = runnerDiagnostics;
            _scopeFactory = scopeFactory;
            _logger = logger;
        }

        // =============================================================
        // Admin tuning
        // =============================================================

        /// <summary>
        /// The tuning values behind a run, for the admin page.
        ///
        /// Readable without an admin check: the numbers are not sensitive, and
        /// the page that shows them is already admin-only. Changing one is
        /// what requires proving it.
        /// </summary>
        [HttpGet("settings")]
        public async Task<IActionResult> GetSettings()
        {
            var metadata = await _validationSettings.GetBatchSizeMetadataAsync();

            return Ok(new
            {
                success = true,
                batchSize = await _validationSettings.GetBatchSizeAsync(),
                defaultBatchSize = ValidationSettingKeys.DefaultBatchSize,
                minBatchSize = ValidationSettingKeys.MinBatchSize,
                maxBatchSize = ValidationSettingKeys.MaxBatchSize,
                updatedAt = metadata?.UpdatedAt,
                updatedBy = metadata?.UpdatedBy
            });
        }

        /// <summary>
        /// Sets how many contacts go into one model request. Applies to the
        /// next run — a run already going keeps the size it started with.
        /// </summary>
        [HttpPost("settings/batch-size")]
        public async Task<IActionResult> UpdateBatchSize(
            [FromBody] UpdateValidationBatchSizeRequest request)
        {
            if (request == null)
                return BadRequest(new { success = false, message = "Request body is required." });

            if (request.BatchSize < ValidationSettingKeys.MinBatchSize ||
                request.BatchSize > ValidationSettingKeys.MaxBatchSize)
            {
                return BadRequest(new
                {
                    success = false,
                    message =
                        $"The batch size must be between {ValidationSettingKeys.MinBatchSize} " +
                        $"and {ValidationSettingKeys.MaxBatchSize}."
                });
            }

            // This changes what every client's runs cost, so the caller has to
            // be an admin — the UI hiding the page is not enough on its own.
            var isAdmin = await _context.ClientDetails
                .AsNoTracking()
                .Where(client => client.Id == request.UpdatedBy)
                .Select(client => (bool?)client.IsAdmin)
                .FirstOrDefaultAsync();

            if (isAdmin != true)
            {
                return StatusCode(403, new
                {
                    success = false,
                    message = "Only an admin can change validation settings."
                });
            }

            var saved = await _validationSettings.SetBatchSizeAsync(
                request.BatchSize,
                request.UpdatedBy.ToString());

            return Ok(new
            {
                success = true,
                batchSize = saved,
                message = $"Runs will now send {saved} contact{(saved == 1 ? "" : "s")} per request."
            });
        }

        public class UpdateValidationBatchSizeRequest
        {
            public int BatchSize { get; set; }

            /// <summary>Client id of the admin making the change.</summary>
            public int UpdatedBy { get; set; }
        }

        // =============================================================
        // Runner health
        // =============================================================

        /// <summary>
        /// What the background runner is doing right now, readable over HTTP.
        ///
        /// The console output of the deployed process is not reachable, so
        /// when runs pile up at "queued" there is otherwise no way to tell
        /// whether the loop never started, crashed, or is running and failing
        /// every cycle. <c>isAlive</c> is the field that matters: the loop
        /// polls every three seconds, so anything but a single-digit
        /// <c>secondsSinceLastPoll</c> means it is not running.
        /// </summary>
        [HttpGet("runner/status")]
        public IActionResult RunnerStatus()
        {
            return Ok(new { success = true, runner = _runnerDiagnostics.Snapshot() });
        }

        /// <summary>
        /// Claims and runs queued jobs on demand, without waiting for the
        /// background loop.
        ///
        /// An escape hatch, not the normal path: if the hosted service is not
        /// running on a given deployment, this is what gets a stuck queue
        /// moving without a redeploy or a database edit. It uses the same
        /// atomic claim as the runner, so calling it while the runner is alive
        /// is safe — the two cannot pick up the same job.
        /// </summary>
        [HttpPost("runner/drain")]
        public async Task<IActionResult> DrainQueue([FromQuery] int maxJobs = 3)
        {
            if (maxJobs is < 1 or > 25)
                return BadRequest(new { success = false, message = "maxJobs must be between 1 and 25." });

            var owner = $"manual-drain:{Environment.MachineName}";

            var claimed = await _validationService.ClaimQueuedJobsAsync(maxJobs, owner);

            if (claimed.Count == 0)
                return Ok(new { success = true, claimed = 0, message = "Nothing was queued." });

            // Deliberately not awaited: these runs take minutes and the request
            // must not be held open for them. Each gets its own scope because
            // this request's scope is disposed as soon as the response is sent.
            foreach (var jobId in claimed)
            {
                var id = jobId;

                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var scope = _scopeFactory.CreateScope();

                        var service = scope.ServiceProvider
                            .GetRequiredService<IContactValidationService>();

                        await service.ProcessJobAsync(id, CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"❌ Manual drain of job {id} failed: {ex}");
                    }
                });
            }

            return Ok(new
            {
                success = true,
                claimed = claimed.Count,
                jobIds = claimed,
                message = "Claimed and started. Poll job/{id} for progress."
            });
        }

        // =============================================================
        // Briefs
        // =============================================================

        [HttpGet("briefs")]
        public async Task<IActionResult> GetBriefs([FromQuery] int clientId)
        {
            if (clientId <= 0)
                return BadRequest(new { success = false, message = "clientId must be greater than 0." });

            // The account's own briefs plus the system ones, which have no
            // client of their own and belong to everybody.
            var briefs = await _context.contact_fit_briefs
                .AsNoTracking()
                .Where(b => b.ClientId == clientId || b.IsSystem)
                // Default first, then the admin-maintained briefs, then the
                // account's own - each alphabetical. The run panel preselects
                // the default and the rest read as a plain list.
                .OrderByDescending(b => b.IsDefault)
                .ThenByDescending(b => b.IsSystem)
                .ThenBy(b => b.Name)
                .Select(b => new ContactFitBriefDto
                {
                    Id = b.Id,
                    Name = b.Name,
                    Description = b.Description,
                    IsSystem = b.IsSystem,
                    BriefText = b.BriefText,
                    IsDefault = b.IsDefault,
                    CreatedAt = b.CreatedAt,
                    UpdatedAt = b.UpdatedAt,
                    UpdatedBy = b.UpdatedBy
                })
                .ToListAsync();

            return Ok(new { success = true, briefs });
        }

        [HttpPost("briefs")]
        public async Task<IActionResult> SaveBrief([FromBody] SaveContactFitBriefDto dto)
        {
            if (dto == null || dto.ClientId <= 0)
                return BadRequest(new { success = false, message = "A valid client is required." });

            if (string.IsNullOrWhiteSpace(dto.Name))
                return BadRequest(new { success = false, message = "Give the brief a name." });

            if (string.IsNullOrWhiteSpace(dto.BriefText))
                return BadRequest(new { success = false, message = "The brief cannot be empty." });

            var name = dto.Name.Trim();

            // The brief being overwritten, if any. Fetched before the admin
            // check, because editing a system brief needs the same rights as
            // creating one however the request is dressed.
            var existing = dto.Id > 0
                ? await _context.contact_fit_briefs.FirstOrDefaultAsync(b => b.Id == dto.Id)
                : null;

            if (dto.Id > 0 && existing == null)
                return NotFound(new { success = false, message = "That brief no longer exists." });

            var wantsSystem = dto.IsSystem || (existing?.IsSystem ?? false);

            if (wantsSystem && !await CallerIsAdminAsync(dto.ClientId))
            {
                return StatusCode(403, new
                {
                    success = false,
                    message = "Only an admin can create or change a system brief."
                });
            }

            // A brief the caller neither owns nor may manage.
            if (existing != null && !existing.IsSystem && existing.ClientId != dto.ClientId)
                return NotFound(new { success = false, message = "That brief no longer exists." });

            // A system brief is unique among the system briefs; an account's
            // own is unique within that account. Either is also checked
            // against the other set, because the panel lists both in one
            // dropdown, where two identical names say nothing about which is
            // which.
            var clash = await _context.contact_fit_briefs
                .AnyAsync(b => (b.IsSystem || b.ClientId == dto.ClientId) &&
                               b.Name == name &&
                               b.Id != dto.Id);

            if (clash)
                return BadRequest(new { success = false, message = $"A brief called '{name}' already exists." });

            var description = dto.Description?.Trim();
            if (description?.Length > MaxBriefDescriptionLength)
                description = description[..MaxBriefDescriptionLength];

            ContactFitBrief brief;

            if (existing != null)
            {
                brief = existing;
                brief.Name = name;
                brief.Description = string.IsNullOrWhiteSpace(description) ? null : description;
                brief.BriefText = dto.BriefText;
                brief.UpdatedAt = DateTime.UtcNow;
                brief.UpdatedBy = dto.UpdatedBy;

                // Promoting an account's brief to a system one gives up its
                // owner; demoting one hands it to the admin who did it, a
                // system brief having no other account to fall back to.
                brief.IsSystem = wantsSystem;
                brief.ClientId = wantsSystem ? null : (brief.ClientId ?? dto.ClientId);
            }
            else
            {
                brief = new ContactFitBrief
                {
                    ClientId = wantsSystem ? null : dto.ClientId,
                    IsSystem = wantsSystem,
                    Name = name,
                    Description = string.IsNullOrWhiteSpace(description) ? null : description,
                    BriefText = dto.BriefText,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedBy = dto.UpdatedBy
                };

                _context.contact_fit_briefs.Add(brief);
            }

            if (dto.IsDefault)
                await ClearOtherDefaultsAsync(brief.ClientId, brief);

            brief.IsDefault = dto.IsDefault;

            await _context.SaveChangesAsync();

            return Ok(new { success = true, brief = ToDto(brief) });
        }

        [HttpPost("briefs/set-default")]
        public async Task<IActionResult> SetDefaultBrief([FromQuery] int clientId, [FromQuery] int briefId)
        {
            var brief = await _context.contact_fit_briefs
                .FirstOrDefaultAsync(b => b.Id == briefId &&
                                          (b.ClientId == clientId || b.IsSystem));

            if (brief == null)
                return NotFound(new { success = false, message = "That brief no longer exists." });

            if (brief.IsSystem && !await CallerIsAdminAsync(clientId))
            {
                return StatusCode(403, new
                {
                    success = false,
                    message = "Only an admin can change a system brief."
                });
            }

            await ClearOtherDefaultsAsync(brief.ClientId, brief);
            brief.IsDefault = true;
            brief.UpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            return Ok(new { success = true, brief = ToDto(brief) });
        }

        [HttpPost("briefs/delete/{id}")]
        public async Task<IActionResult> DeleteBrief(int id, [FromQuery] int clientId)
        {
            var brief = await _context.contact_fit_briefs
                .FirstOrDefaultAsync(b => b.Id == id && (b.ClientId == clientId || b.IsSystem));

            if (brief == null)
                return NotFound(new { success = false, message = "That brief no longer exists." });

            // One account deleting a brief the whole platform scores against
            // is not something a hidden Delete button can be trusted to stop.
            if (brief.IsSystem && !await CallerIsAdminAsync(clientId))
            {
                return StatusCode(403, new
                {
                    success = false,
                    message = "Only an admin can delete a system brief."
                });
            }

            _context.contact_fit_briefs.Remove(brief);
            await _context.SaveChangesAsync();

            // Scores stay: contact_validations.contact_fit_brief_id is kept as a
            // record of what was scored against, and deleting the brief must not
            // silently erase results the user is still looking at.
            return Ok(new { success = true, message = "Brief deleted. Existing scores were kept." });
        }

        /// <summary>Matches the description column.</summary>
        private const int MaxBriefDescriptionLength = 500;

        /// <summary>
        /// Clears the flag on whatever else currently holds it, so the filtered
        /// unique index cannot be violated by promoting a second brief.
        /// </summary>
        private async Task ClearOtherDefaultsAsync(int? clientId, ContactFitBrief keeping)
        {
            var others = await _context.contact_fit_briefs
                .Where(b => b.ClientId == clientId && b.IsDefault)
                .ToListAsync();

            foreach (var other in others.Where(o => !ReferenceEquals(o, keeping)))
                other.IsDefault = false;
        }

        private static ContactFitBriefDto ToDto(ContactFitBrief brief) => new()
        {
            Id = brief.Id,
            Name = brief.Name,
            Description = brief.Description,
            IsSystem = brief.IsSystem,
            BriefText = brief.BriefText,
            IsDefault = brief.IsDefault,
            CreatedAt = brief.CreatedAt,
            UpdatedAt = brief.UpdatedAt,
            UpdatedBy = brief.UpdatedBy
        };

        // =============================================================
        // Enrichment presets
        // =============================================================
        //
        // A preset is the enrich panel's column selection and instruction,
        // saved under a name so the same run is one click next week. Scoped to
        // the client, like a brief, because that is the account the panel runs
        // in wherever it is opened from.

        /// <summary>
        /// The ceiling a run enforces, repeated so a preset cannot be saved
        /// that no run would accept.
        /// </summary>
        private const int MaxPresetFields = 25;

        /// <summary>Matches the description column.</summary>
        private const int MaxPresetDescriptionLength = 500;

        /// <summary>Matches the name column.</summary>
        private const int MaxPresetNameLength = 200;

        /// <summary>Matches the destination_attribute column.</summary>
        private const int MaxDestinationAttributeLength = 200;

        /// <summary>
        /// The two shapes a row in this table can take: the enrich panel's
        /// column selection with an instruction, and an insights research
        /// question with one attribute to write its answer to.
        /// </summary>
        /// <remarks>
        /// A second axis to <see cref="EnrichmentPreset.CheckType"/> rather
        /// than a replacement for it. The type says what the preset holds; the
        /// check says which run reads it. A Data Integrity preset has the
        /// enrichment shape - columns and an instruction - so it is stored
        /// under that type and told apart by its check, and an insights preset
        /// keeps the default check, which no insights run looks at. Every
        /// list, name clash and default is scoped by both, so the dropdowns
        /// the panels show cannot bleed into one another.
        /// </remarks>
        private const string EnrichmentPresetType = "enrichment";

        private const string InsightsPresetType = "insights";

        /// <summary>
        /// The type a request is asking about, or null if it named one that
        /// does not exist. Omitted means enrichment: that is what every row
        /// was before insights presets, and a caller that asks for no type has
        /// to keep getting the list it used to.
        /// </summary>
        private static string? NormalizePresetType(string? presetType)
        {
            if (string.IsNullOrWhiteSpace(presetType)) return EnrichmentPresetType;

            var trimmed = presetType.Trim().ToLowerInvariant();

            return trimmed is EnrichmentPresetType or InsightsPresetType ? trimmed : null;
        }

        /// <summary>
        /// Whether the account making the call is an admin. System presets are
        /// shared by every client, so the panel hiding their Edit and Delete
        /// buttons is a convenience, not the rule that enforces them.
        /// </summary>
        private async Task<bool> CallerIsAdminAsync(int clientId) =>
            clientId > 0 &&
            await _context.ClientDetails
                .AsNoTracking()
                .AnyAsync(client => client.Id == clientId && client.IsAdmin);

        [HttpGet("presets")]
        public async Task<IActionResult> GetPresets(
            [FromQuery] int clientId,
            [FromQuery] string? checkType = null,
            [FromQuery] string? presetType = null)
        {
            if (clientId <= 0)
                return BadRequest(new { success = false, message = "clientId must be greater than 0." });

            var forType = NormalizePresetType(presetType);

            if (forType == null)
                return BadRequest(new { success = false, message = "Unknown preset type." });

            // Omitted means enrichment: that is what every preset was before
            // the integrity check had any, and an older panel that asks for
            // none must keep getting exactly the list it used to.
            var forCheck = ValidationCheckTypes.Normalize(
                string.IsNullOrWhiteSpace(checkType)
                    ? ValidationCheckTypes.DataEnhancement
                    : checkType);

            if (!ValidationCheckTypes.AcceptsFields(forCheck))
            {
                return BadRequest(new
                {
                    success = false,
                    message = "That check does not take presets."
                });
            }

            // The account's own presets plus the system ones, which have no
            // client of their own and belong to everybody.
            var rows = await _context.enrichment_presets
                .AsNoTracking()
                .Where(p => p.PresetType == forType &&
                            p.CheckType == forCheck &&
                            (p.ClientId == clientId || p.IsSystem))
                // Default first, then the admin-maintained presets, then the
                // account's own - each alphabetical. The panel preselects the
                // default and the rest read as a plain list.
                .OrderByDescending(p => p.IsDefault)
                .ThenByDescending(p => p.IsSystem)
                .ThenBy(p => p.Name)
                .ToListAsync();

            return Ok(new { success = true, presets = rows.Select(ToDto).ToList() });
        }

        [HttpPost("presets")]
        public async Task<IActionResult> SavePreset([FromBody] SaveEnrichmentPresetDto dto)
        {
            if (dto == null || dto.ClientId <= 0)
                return BadRequest(new { success = false, message = "A valid client is required." });

            if (string.IsNullOrWhiteSpace(dto.Name))
                return BadRequest(new { success = false, message = "Give the preset a name." });

            var name = dto.Name.Trim();

            if (name.Length > MaxPresetNameLength)
            {
                return BadRequest(new
                {
                    success = false,
                    message = $"A preset name can be at most {MaxPresetNameLength} characters."
                });
            }

            // The preset being overwritten, if any. Fetched before the admin
            // check, because editing a system preset needs the same rights as
            // creating one however the request is dressed. Fetched before the
            // rest of the validation too: what this preset is allowed to leave
            // out depends on the kind it already is, not on the kind the
            // request claims.
            var existing = dto.Id > 0
                ? await _context.enrichment_presets.FirstOrDefaultAsync(p => p.Id == dto.Id)
                : null;

            if (dto.Id > 0 && existing == null)
                return NotFound(new { success = false, message = "That preset no longer exists." });

            // An existing preset keeps the kind and the check it was written
            // for. The fields mean something different to each one - this
            // fills a column, that judges it, the other is not a column list
            // at all - so a save that could move a preset between them would
            // be a save that silently rewrites what it does.
            var forType = existing?.PresetType is { Length: > 0 } storedType
                ? NormalizePresetType(storedType)
                : NormalizePresetType(dto.PresetType);

            if (forType == null)
                return BadRequest(new { success = false, message = "Unknown preset type." });

            var forCheck = existing?.CheckType is { Length: > 0 } stored
                ? ValidationCheckTypes.Normalize(stored)
                : ValidationCheckTypes.Normalize(
                    string.IsNullOrWhiteSpace(dto.CheckType)
                        ? ValidationCheckTypes.DataEnhancement
                        : dto.CheckType);

            if (!ValidationCheckTypes.AcceptsFields(forCheck))
            {
                return BadRequest(new
                {
                    success = false,
                    message = "That check does not take presets."
                });
            }

            var destination = dto.DestinationAttribute?.Trim();

            // An insights preset is a question and somewhere to put the
            // answer. Missing either, it is a saved row no run could do
            // anything with - so both are required where a column list is not.
            if (forType == InsightsPresetType)
            {
                if (string.IsNullOrWhiteSpace(dto.Instructions))
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Add the research question this preset asks."
                    });
                }

                if (string.IsNullOrWhiteSpace(destination) ||
                    destination.Length > MaxDestinationAttributeLength)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message =
                            "Name an attribute of up to " +
                            $"{MaxDestinationAttributeLength} characters for the answer to be " +
                            "written to."
                    });
                }
            }

            // Duplicates would make the chips lie about how many columns a run
            // covers, and the ceiling is the run's, not this endpoint's.
            var fields = (dto.Fields ?? new List<string>())
                .Select(f => f?.Trim() ?? "")
                .Where(f => f.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Not asked of an insights preset: its one output is the
            // destination attribute, and its column list is stored empty.
            if (forType == EnrichmentPresetType && fields.Count == 0)
                return BadRequest(new { success = false, message = "Pick at least one column before saving a preset." });

            if (fields.Count > MaxPresetFields)
            {
                return BadRequest(new
                {
                    success = false,
                    message = $"A preset can hold at most {MaxPresetFields} columns."
                });
            }

            var wantsSystem = dto.IsSystem || (existing?.IsSystem ?? false);

            if (wantsSystem && !await CallerIsAdminAsync(dto.ClientId))
            {
                return StatusCode(403, new
                {
                    success = false,
                    message = "Only an admin can create or change a system preset."
                });
            }

            // A preset the caller neither owns nor may manage.
            if (existing != null && !existing.IsSystem && existing.ClientId != dto.ClientId)
                return NotFound(new { success = false, message = "That preset no longer exists." });

            // A system preset is unique among the system presets; an account's
            // own is unique within that account. Either is also checked
            // against the other set, because the panel lists both in one
            // dropdown, where two identical names say nothing about which is
            // which.
            var clash = await _context.enrichment_presets
                .AnyAsync(p => p.PresetType == forType &&
                               p.CheckType == forCheck &&
                               (p.IsSystem || p.ClientId == dto.ClientId) &&
                               p.Name == name &&
                               p.Id != dto.Id);

            if (clash)
                return BadRequest(new { success = false, message = $"A preset called '{name}' already exists." });

            // Length is not capped: the column is NVARCHAR(MAX) and the run
            // no longer truncates either.
            var instructions = dto.Instructions?.Trim();

            var description = dto.Description?.Trim();
            if (description?.Length > MaxPresetDescriptionLength)
                description = description[..MaxPresetDescriptionLength];

            EnrichmentPreset preset;

            if (existing != null)
            {
                preset = existing;
                preset.Name = name;
                preset.Description = string.IsNullOrWhiteSpace(description) ? null : description;
                preset.FieldsJson = JsonConvert.SerializeObject(fields);
                preset.Instructions = string.IsNullOrWhiteSpace(instructions) ? null : instructions;
                preset.KeepOriginal = dto.KeepOriginal;
                preset.UpdatedAt = DateTime.UtcNow;
                preset.UpdatedBy = dto.UpdatedBy;

                // Promoting an account's preset to a system one gives up its
                // owner; demoting one hands it to the admin who did it, a
                // system preset having no other account to fall back to.
                preset.IsSystem = wantsSystem;
                preset.ClientId = wantsSystem ? null : (preset.ClientId ?? dto.ClientId);
            }
            else
            {
                preset = new EnrichmentPreset
                {
                    ClientId = wantsSystem ? null : dto.ClientId,
                    PresetType = forType,
                    CheckType = forCheck,
                    IsSystem = wantsSystem,
                    Name = name,
                    Description = string.IsNullOrWhiteSpace(description) ? null : description,
                    FieldsJson = JsonConvert.SerializeObject(fields),
                    Instructions = string.IsNullOrWhiteSpace(instructions) ? null : instructions,
                    KeepOriginal = dto.KeepOriginal,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedBy = dto.UpdatedBy
                };

                _context.enrichment_presets.Add(preset);
            }

            // Written after the common fields because for this kind they
            // replace two of them: the column list is not a column list, and
            // the answer needs a column of its own to land in.
            if (forType == InsightsPresetType)
            {
                preset.FieldsJson = "[]";
                preset.ResearchScope = dto.ResearchScope == "contact" ? "contact" : "organisation";
                preset.DestinationAttribute = destination;
            }

            if (dto.IsDefault)
                await ClearOtherPresetDefaultsAsync(preset.ClientId, preset);

            preset.IsDefault = dto.IsDefault;

            try
            {
                await _context.SaveChangesAsync();
            }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException sql)
            {
                // Both unique indexes on this table have to take preset_type
                // and check_type in. On a database where they do not, two
                // presets of different kinds sharing a name collide, and what
                // SQL Server says about it names neither column - so the
                // likely cause is named here rather than returned as a 500
                // with nothing in it.
                _logger.LogWarning(
                    "Preset save failed for kind {PresetType} and check {CheckType}. " +
                    "SQL error {SqlError}, trace {TraceId}.",
                    forType, forCheck, sql.Number, HttpContext.TraceIdentifier);

                if (sql.Number is 2601 or 2627)
                {
                    return Conflict(new
                    {
                        success = false,
                        message =
                            "A conflicting preset already exists. If the name is free in the " +
                            "list you are looking at, check that the unique indexes on " +
                            "enrichment_presets include preset_type and check_type.",
                        sqlError = sql.Number
                    });
                }

                if (sql.Number is 8152 or 2628)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "One of the preset's values is too long for its column.",
                        sqlError = sql.Number
                    });
                }

                return StatusCode(500, new
                {
                    success = false,
                    message = "The database rejected the preset save.",
                    sqlError = sql.Number,
                    traceId = HttpContext.TraceIdentifier
                });
            }

            return Ok(new { success = true, preset = ToDto(preset) });
        }

        [HttpPost("presets/set-default")]
        public async Task<IActionResult> SetDefaultPreset(
            [FromQuery] int clientId,
            [FromQuery] int presetId,
            [FromQuery] string? presetType = null)
        {
            // The id already says which row this is, so the kind is only a
            // guard against a panel promoting a default in a list it is not
            // showing. Omitted it guards nothing, which is what the callers
            // that have one list to worry about send.
            var preset = await _context.enrichment_presets
                .FirstOrDefaultAsync(p => p.Id == presetId &&
                                          (presetType == null || p.PresetType == presetType) &&
                                          (p.ClientId == clientId || p.IsSystem));

            if (preset == null)
                return NotFound(new { success = false, message = "That preset no longer exists." });

            if (preset.IsSystem && !await CallerIsAdminAsync(clientId))
            {
                return StatusCode(403, new
                {
                    success = false,
                    message = "Only an admin can change a system preset."
                });
            }

            await ClearOtherPresetDefaultsAsync(preset.ClientId, preset);
            preset.IsDefault = true;
            preset.UpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            return Ok(new { success = true, preset = ToDto(preset) });
        }

        [HttpPost("presets/delete/{id}")]
        public async Task<IActionResult> DeletePreset(
            int id,
            [FromQuery] int clientId,
            [FromQuery] string? presetType = null)
        {
            var preset = await _context.enrichment_presets
                .FirstOrDefaultAsync(p => p.Id == id &&
                                          (presetType == null || p.PresetType == presetType) &&
                                          (p.ClientId == clientId || p.IsSystem));

            if (preset == null)
                return NotFound(new { success = false, message = "That preset no longer exists." });

            // One account deleting a preset the whole platform runs from is
            // not something a hidden Delete button can be trusted to prevent.
            if (preset.IsSystem && !await CallerIsAdminAsync(clientId))
            {
                return StatusCode(403, new
                {
                    success = false,
                    message = "Only an admin can delete a system preset."
                });
            }

            _context.enrichment_presets.Remove(preset);
            await _context.SaveChangesAsync();

            // Runs started from it are untouched: a preset is a shortcut to a
            // selection, not a record of what was run.
            return Ok(new { success = true, message = "Preset deleted." });
        }

        /// <summary>
        /// Clears the flag on whatever else currently holds it, so the
        /// filtered unique index cannot be violated by promoting a second one.
        /// </summary>
        private async Task ClearOtherPresetDefaultsAsync(int? clientId, EnrichmentPreset keeping)
        {
            // Scoped to the same owner the unique index is: one default per
            // account, and one among the system presets, which stands in for
            // an account that has not chosen its own.
            //
            // And one per kind and per check. Each is a separate dropdown, so
            // an account picking a default integrity preset must not clear the
            // enrichment default it chose last week.
            var check = keeping.CheckType;
            var type = keeping.PresetType;

            var others = await _context.enrichment_presets
                .Where(p => p.ClientId == clientId &&
                            p.PresetType == type &&
                            p.CheckType == check &&
                            p.IsDefault)
                .ToListAsync();

            foreach (var other in others.Where(o => !ReferenceEquals(o, keeping)))
                other.IsDefault = false;
        }

        private static EnrichmentPresetDto ToDto(EnrichmentPreset preset)
        {
            List<string> fields;

            try
            {
                // A row hand-edited in SSMS should cost one empty preset, not
                // a 500 that takes the whole list down with it.
                fields = JsonConvert.DeserializeObject<List<string>>(preset.FieldsJson ?? "[]")
                         ?? new List<string>();
            }
            catch (JsonException)
            {
                fields = new List<string>();
            }

            return new EnrichmentPresetDto
            {
                Id = preset.Id,
                PresetType = string.IsNullOrWhiteSpace(preset.PresetType)
                    ? EnrichmentPresetType
                    : preset.PresetType,
                ResearchScope = preset.ResearchScope,
                DestinationAttribute = preset.DestinationAttribute,
                CheckType = string.IsNullOrWhiteSpace(preset.CheckType)
                    ? ValidationCheckTypes.DataEnhancement
                    : preset.CheckType,
                Name = preset.Name,
                Description = preset.Description,
                IsSystem = preset.IsSystem,
                Fields = fields,
                Instructions = preset.Instructions,
                KeepOriginal = preset.KeepOriginal,
                IsDefault = preset.IsDefault,
                CreatedAt = preset.CreatedAt,
                UpdatedAt = preset.UpdatedAt,
                UpdatedBy = preset.UpdatedBy
            };
        }

         //=============================================================
         //Runs
         //=============================================================

        [HttpPost("run")]
        public async Task<IActionResult> Run([FromBody] RunValidationRequestDto request)
        {
            try
            {
                var job = await _validationService.QueueAsync(request);
                return Ok(new { success = true, job });
            }
            catch (InvalidOperationException ex)
            {
                // QueueAsync raises these with a message written for the user —
                // no brief chosen, prompt not configured, not enough credit.
                return BadRequest(new { success = false, message = ex.Message });
            }
        }

        [HttpGet("job/{id}")]
        public async Task<IActionResult> GetJob(int id, [FromQuery] int clientId)
        {
            var job = await _context.contact_validation_jobs
                .AsNoTracking()
                .FirstOrDefaultAsync(j => j.Id == id && j.ClientId == clientId);

            if (job == null)
                return NotFound(new { success = false, message = "No such validation run." });

            var dto = ContactValidationService.ToDto(job, await CallerIsAdminAsync(clientId));

            (dto.HighScoreCount, dto.LowScoreCount, dto.InconclusiveCount,
             dto.ProposedUpdateCount, dto.ConfirmedCount) = await RunTallyAsync(job);

            return Ok(new { success = true, job = dto });
        }

        /// <summary>
        /// Stops a run that is still going. What it scored before the stop is
        /// kept — those contacts were paid for and the work is done — and the
        /// credits it never earned are refunded, exactly as when a run ends any
        /// other way.
        /// </summary>
        [HttpPost("job/{id}/stop")]
        public async Task<IActionResult> StopJob(int id, [FromQuery] int clientId)
        {
            if (clientId <= 0)
                return BadRequest(new { success = false, message = "clientId must be greater than 0." });

            var (stopped, message) = await _validationService.RequestStopAsync(id, clientId);

            if (!stopped)
                return BadRequest(new { success = false, message });

            return Ok(new { success = true, message });
        }

        /// <summary>
        /// The score at or above which a result reads as a pass. The same
        /// boundary the grid's colour bands start at, so the run's tiles and
        /// the cells they summarise can never disagree.
        /// </summary>
        private const int PassingScoreFloor = 70;

        /// <summary>
        /// How one run's scores are spread: at or above the passing mark, below
        /// it, and finished but unscored.
        ///
        /// Counted over the job's own items rather than over every validation
        /// row the contact has, because a contact carries a score from the last
        /// run of this check until this one overwrites it. Counting those would
        /// show a full set of results the moment a run started. Only items this
        /// run has marked completed are included, so the tiles climb with the
        /// progress bar instead of running ahead of it.
        /// </summary>
        private async Task<(int High, int Low, int Inconclusive, int Proposed, int Confirmed)>
            RunTallyAsync(ContactValidationJob job)
        {
            var done = _context.contact_validation_job_items
                .AsNoTracking()
                .Where(item => item.JobId == job.Id &&
                               item.Status == ValidationItemStatuses.Completed)
                .Select(item => item.ContactId);

            var rows = _context.contact_validations
                .AsNoTracking()
                .Where(v => v.ClientId == job.ClientId && done.Contains(v.ContactId));

            // Both the score and the proposals live in a different column per
            // check, and which one is known only at run time — so the columns
            // are chosen here rather than in the query.
            IQueryable<RunTallyRow>? picked = ValidationCheckTypes.Normalize(job.CheckType) switch
            {
                ValidationCheckTypes.ContactFit => rows.Select(v => new RunTallyRow
                {
                    Score = v.ContactFitConfidence,
                    Suggestions = v.ContactFitSuggestionsJson
                }),
                ValidationCheckTypes.DataIntegrity => rows.Select(v => new RunTallyRow
                {
                    Score = v.DataIntegrityConfidence,
                    Suggestions = v.DataIntegritySuggestionsJson
                }),
                ValidationCheckTypes.LiveContact => rows.Select(v => new RunTallyRow
                {
                    Score = v.LiveContactConfidence,
                    Suggestions = v.LiveContactSuggestionsJson
                }),
                ValidationCheckTypes.EmailVerification => rows.Select(v => new RunTallyRow
                {
                    Score = v.EmailValidityConfidence,
                    Suggestions = v.EmailValiditySuggestionsJson
                }),
                ValidationCheckTypes.DataEnhancement => rows.Select(v => new RunTallyRow
                {
                    Score = v.DataEnhancementConfidence,
                    Suggestions = v.DataEnhancementSuggestionsJson
                }),
                _ => null
            };

            if (picked == null)
                return (0, 0, 0, 0, 0);

            var high = await picked.CountAsync(r => r.Score.HasValue && r.Score.Value >= PassingScoreFloor);
            var low = await picked.CountAsync(r => r.Score.HasValue && r.Score.Value < PassingScoreFloor);

            // Finished, but the model gave back nothing usable. Worth its own
            // tile rather than being folded into the failures, which are the
            // contacts the run could not process at all.
            var completed = await done.CountAsync();

            // An empty array is a contact the run looked at and had nothing to
            // say about, which is a confirmation rather than a proposal — so it
            // is excluded here as deliberately as a null is.
            var proposed = await picked.CountAsync(r =>
                r.Suggestions != null && r.Suggestions != "" && r.Suggestions != "[]");

            // Reached a conclusion and proposed no change: the record was
            // already right, which for an enrich run is a result rather than
            // the absence of one.
            var confirmed = Math.Max(0, high + low - proposed);

            return (high, low, Math.Max(0, completed - high - low), proposed, confirmed);
        }

        /// <summary>The two columns the run tally reads, per contact.</summary>
        private sealed class RunTallyRow
        {
            public int? Score { get; set; }
            public string? Suggestions { get; set; }
        }

        /// <summary>
        /// The cost log: what each run consumed and what it cost. This is the
        /// table the searches-per-100 figure comes out of, which is what credit
        /// pricing has to be set from.
        /// </summary>
        [HttpGet("jobs")]
        public async Task<IActionResult> GetJobs([FromQuery] int clientId, [FromQuery] int take = 50)
        {
            if (clientId <= 0)
                return BadRequest(new { success = false, message = "clientId must be greater than 0." });

            var jobs = await _context.contact_validation_jobs
                .AsNoTracking()
                .Where(j => j.ClientId == clientId)
                .OrderByDescending(j => j.CreatedAt)
                .Take(Math.Clamp(take, 1, 200))
                .ToListAsync();

            var isAdmin = await CallerIsAdminAsync(clientId);

            return Ok(new
            {
                success = true,
                jobs = jobs.Select(job => ContactValidationService.ToDto(job, isAdmin))
            });
        }

        // =============================================================
        // Results
        // =============================================================

        [HttpGet("results")]
        public async Task<IActionResult> GetResults(
            [FromQuery] int clientId,
            [FromQuery] string? contactIds = null)
        {
            if (clientId <= 0)
                return BadRequest(new { success = false, message = "clientId must be greater than 0." });

            var query = _context.contact_validations
                .AsNoTracking()
                .Where(v => v.ClientId == clientId);

            if (!string.IsNullOrWhiteSpace(contactIds))
            {
                var ids = contactIds
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(value => int.TryParse(value, out var id) ? id : 0)
                    .Where(id => id > 0)
                    .ToList();

                if (ids.Count == 0)
                    return Ok(new { success = true, results = Array.Empty<ContactValidationDto>() });

                query = query.Where(v => ids.Contains(v.ContactId));
            }

            var rows = await query.ToListAsync();

            return Ok(new { success = true, results = rows.Select(ToDto) });
        }

        [HttpPost("mark-verified")]
        public async Task<IActionResult> MarkVerified([FromBody] MarkVerifiedRequestDto request)
        {
            if (request == null || request.ClientId <= 0)
                return BadRequest(new { success = false, message = "A valid client is required." });

            var ids = (request.ContactIds ?? new List<int>()).Where(id => id > 0).Distinct().ToList();

            if (ids.Count == 0)
                return BadRequest(new { success = false, message = "Select at least one contact." });

            var existing = await _context.contact_validations
                .Where(v => v.ClientId == request.ClientId && ids.Contains(v.ContactId))
                .ToListAsync();

            var byContact = existing.ToDictionary(v => v.ContactId);
            var now = DateTime.UtcNow;

            foreach (var contactId in ids)
            {
                if (!byContact.TryGetValue(contactId, out var row))
                {
                    // A contact can be marked verified before any check has run
                    // — the user has confirmed it themselves — so the row is
                    // created with the scores left null.
                    row = new ContactValidation
                    {
                        ClientId = request.ClientId,
                        ContactId = contactId,
                        CreatedAt = now
                    };

                    _context.contact_validations.Add(row);
                }

                row.IsVerified = request.IsVerified;
                row.VerifiedAt = request.IsVerified ? now : null;
                row.VerifiedBy = request.IsVerified ? request.VerifiedBy : null;
                row.UpdatedAt = now;

                if (request.IsVerified)
                {
                    // Marking a contact verified is a person saying they have
                    // checked the record themselves, so every check that has
                    // actually run is stored at 100 — their judgement outranks
                    // the model's, and the score is what the grid sorts,
                    // filters and exports on, so it has to be the one that
                    // carries the verdict.
                    //
                    // A check that never ran keeps its null. Writing 100 there
                    // would claim an email had been validated when no email
                    // check has ever been run against it, which is the one
                    // thing a confidence score must never do.
                    //
                    // This overwrites the model's number rather than shadowing
                    // it: removing the mark afterwards leaves the 100s in
                    // place, and only re-running a check produces a fresh
                    // score.
                    if (row.ContactFitConfidence.HasValue)
                        row.ContactFitConfidence = 100;

                    if (row.DataIntegrityConfidence.HasValue)
                        row.DataIntegrityConfidence = 100;

                    if (row.LiveContactConfidence.HasValue)
                        row.LiveContactConfidence = 100;

                    if (row.EmailValidityConfidence.HasValue)
                        row.EmailValidityConfidence = 100;

                    // Each raised score is marked as hand-set, so a cell can
                    // say where its 100 came from. Only checks that actually
                    // moved are marked: one that never ran has no score for the
                    // note to explain.
                    foreach (var check in ValidationCheckTypes.All)
                    {
                        if (row.ConfidenceFor(check).HasValue)
                        {
                            row.ManualScoresJson = ManualScoreMarks.Set(
                                row.ManualScoresJson, check, now, request.VerifiedBy);
                        }
                    }
                }
            }

            await _context.SaveChangesAsync();

            return Ok(new
            {
                success = true,
                message = request.IsVerified
                    ? $"{ids.Count} contact(s) marked as verified."
                    : $"The verified mark was removed from {ids.Count} contact(s)."
            });
        }

        /// <summary>
        /// Sets one check's score to 100, for a user overruling that verdict
        /// alone.
        /// </summary>
        /// <remarks>
        /// Distinct from mark-verified, which speaks for the whole contact and
        /// raises all four checks. A user who has looked at a data integrity
        /// score of 40, decided the record is actually fine and wants to move
        /// on should not thereby be claiming the email address was validated —
        /// so this writes one column and leaves the rest alone.
        ///
        /// It does not touch any pending corrections. Saying a score is
        /// acceptable and wanting a name typo fixed are not the same decision,
        /// and folding them together would mean one click silently discarding
        /// the other.
        /// </remarks>
        [HttpPost("score/verify")]
        public async Task<IActionResult> VerifyScore([FromBody] VerifyScoreRequestDto request)
        {
            if (request == null || request.ClientId <= 0 || request.ContactId <= 0)
                return BadRequest(new { success = false, message = "A valid client and contact are required." });

            var checkType = ValidationCheckTypes.Normalize(request.CheckType ?? "");

            if (!ValidationCheckTypes.IsKnown(checkType))
                return BadRequest(new { success = false, message = "Unknown check." });

            var row = await _context.contact_validations
                .FirstOrDefaultAsync(v =>
                    v.ClientId == request.ClientId && v.ContactId == request.ContactId);

            if (row == null)
                return NotFound(new { success = false, message = "This contact has not been validated." });

            var verifiedAt = DateTime.UtcNow;

            row.SetConfidence(checkType, 100);

            // A hand-set 100 is indistinguishable from an earned one once it is
            // in the column, so the mark is what lets the cell say which it is.
            row.ManualScoresJson = ManualScoreMarks.Set(
                row.ManualScoresJson, checkType, verifiedAt, request.VerifiedBy);

            row.UpdatedAt = verifiedAt;
            await _context.SaveChangesAsync();

            var (label, _) = ValidationCheckTypes.Describe(checkType);

            return Ok(new
            {
                success = true,
                message = $"{label} set to 100.",
                checkType,
                score = 100,
                verifiedAt,
                manualScores = ManualScoreMarks.Read(row.ManualScoresJson)
            });
        }

        /// <summary>
        /// Sets one check's score to 100 across many contacts at once — the
        /// bulk update panel's version of the single-score override.
        /// </summary>
        /// <remarks>
        /// One check, many contacts, which is the opposite axis to
        /// mark-verified: that one speaks for a whole contact and raises all
        /// four of its scores. A user working down an Employment Match column
        /// who can see that fifty rows are fine is making one judgement about
        /// one check, and should not have to claim their email addresses were
        /// validated to record it.
        ///
        /// Contacts with no validation row yet get one. The judgement is the
        /// user's own and does not depend on a run having happened first, and
        /// the mark written beside the score says plainly that no run produced
        /// it — the other three checks stay null, so nothing claims to have
        /// been checked that has not been.
        ///
        /// Pending corrections are left alone, for the same reason the
        /// single-contact override leaves them: deciding a score is acceptable
        /// and wanting a typo fixed are two different decisions, and folding
        /// them together would have one click silently discard the other.
        /// </remarks>
        [HttpPost("score/verify-bulk")]
        public async Task<IActionResult> VerifyScores([FromBody] VerifyScoresRequestDto request)
        {
            if (request == null || request.ClientId <= 0)
                return BadRequest(new { success = false, message = "A valid client is required." });

            var checkType = ValidationCheckTypes.Normalize(request.CheckType ?? "");

            if (!ValidationCheckTypes.IsKnown(checkType))
                return BadRequest(new { success = false, message = "Unknown check." });

            var ids = (request.ContactIds ?? new List<int>())
                .Where(id => id > 0)
                .Distinct()
                .ToList();

            if (ids.Count == 0)
                return BadRequest(new { success = false, message = "Select at least one contact." });

            var existing = await _context.contact_validations
                .Where(v => v.ClientId == request.ClientId && ids.Contains(v.ContactId))
                .ToListAsync();

            var byContact = existing.ToDictionary(v => v.ContactId);
            var now = DateTime.UtcNow;

            foreach (var contactId in ids)
            {
                if (!byContact.TryGetValue(contactId, out var row))
                {
                    row = new ContactValidation
                    {
                        ClientId = request.ClientId,
                        ContactId = contactId,
                        CreatedAt = now
                    };

                    _context.contact_validations.Add(row);
                }

                row.SetConfidence(checkType, 100);
                row.ManualScoresJson = ManualScoreMarks.Set(
                    row.ManualScoresJson, checkType, now, request.VerifiedBy);
                row.UpdatedAt = now;
            }

            await _context.SaveChangesAsync();

            var (bulkLabel, _) = ValidationCheckTypes.Describe(checkType);

            return Ok(new
            {
                success = true,
                message = $"{bulkLabel} set to 100 for {ids.Count} contact(s).",
                checkType,
                score = 100,
                verifiedAt = now,
                updated = ids.Count
            });
        }

        // =============================================================
        // Suggested corrections
        // =============================================================

        /// <summary>
        /// Applies one suggested correction to the contact and marks the
        /// suggestion accepted. Works for any of the four checks; the body says
        /// which one's list the id belongs to.
        /// </summary>
        /// <remarks>
        /// Both halves happen here, in one save, rather than the browser
        /// calling <c>Crm/update-contact</c> and then a second endpoint to
        /// record the outcome. Two reasons.
        ///
        /// First, <c>update-contact</c> writes the whole record from the DTO it
        /// is given, so every field the caller omits is written as null. The
        /// grid row behind an Accept button does not carry every field, and
        /// accepting a job-title fix from it would blank the telephone number
        /// and the industry on the way past. This writes one column.
        ///
        /// Second, the field being written has to be one of the small set the
        /// check is allowed to correct, and that has to be decided on this side
        /// of the wire - the suggestion arrives from a language model, and its
        /// field name is only a claim until something checks it against
        /// <see cref="ValidationSuggestionFields"/>.
        ///
        /// The response returns the applied field and value so the caller can
        /// patch the one row it has on screen instead of refetching the list.
        /// </remarks>
        [HttpPost("suggestions/accept")]
        public Task<IActionResult> AcceptSuggestion(
            [FromBody] ResolveSuggestionRequestDto request) =>
            ResolveSuggestionAsync(request, accept: true);

        /// <summary>
        /// Marks a suggestion dismissed without touching the contact.
        ///
        /// It stays on the row rather than being deleted: a user who dismissed
        /// a correction and wants to see what it was still can, and the record
        /// of having decided is what stops the same suggestion reading as
        /// unreviewed to the next person looking at the contact.
        /// </summary>
        [HttpPost("suggestions/dismiss")]
        public Task<IActionResult> DismissSuggestion(
            [FromBody] ResolveSuggestionRequestDto request) =>
            ResolveSuggestionAsync(request, accept: false);

        /// <summary>
        /// Applies every correction one check still has pending on one contact,
        /// in a single save.
        /// </summary>
        /// <remarks>
        /// The per-suggestion endpoint exists because accepting a correction is
        /// a write to a customer record and each one deserves to be read first.
        /// This one exists because that stops being true the moment a run comes
        /// back with eight proposals for the same contact: an enhancement run
        /// is asked for several columns at once, and clicking Accept eight
        /// times - each a round trip, each re-patching the same row - is the
        /// review happening once and the clicking happening eight times.
        ///
        /// Every proposal is still applied through the same checks as a single
        /// Accept, one at a time: a field that no longer resolves is left
        /// pending and reported, rather than failing the other seven with it.
        /// </remarks>
        [HttpPost("suggestions/accept-all")]
        public async Task<IActionResult> AcceptAllSuggestions(
            [FromBody] ResolveSuggestionRequestDto request)
        {
            if (request == null || request.ClientId <= 0 || request.ContactId <= 0)
                return BadRequest(new { success = false, message = "A valid client and contact are required." });

            var checkType = ValidationCheckTypes.Normalize(
                request.CheckType ?? ValidationCheckTypes.DataIntegrity);

            if (!ValidationCheckTypes.IsKnown(checkType))
                return BadRequest(new { success = false, message = "Unknown check." });

            var row = await _context.contact_validations
                .FirstOrDefaultAsync(v =>
                    v.ClientId == request.ClientId && v.ContactId == request.ContactId);

            if (row == null)
                return NotFound(new { success = false, message = "This contact has not been validated." });

            var suggestions = ValidationSuggestionJson.Deserialize(
                row.SuggestionsJsonFor(checkType));

            var pending = suggestions
                .Where(item => item.Status == ValidationSuggestionStatuses.Pending)
                .ToList();

            if (pending.Count == 0)
            {
                return BadRequest(new
                {
                    success = false,
                    message = "There is nothing left to accept on this contact."
                });
            }

            var contact = await _context.contacts
                .FirstOrDefaultAsync(c =>
                    c.id == request.ContactId &&
                    _context.data_files.Any(f =>
                        f.id == c.DataFileId && f.client_id == request.ClientId));

            if (contact == null)
                return NotFound(new { success = false, message = "Contact not found." });

            var now = DateTime.UtcNow;

            var (applied, refused) = await ApplyPendingSuggestionsAsync(
                request.ClientId, contact, checkType, pending, request.ResolvedBy, now,
                KeepsOriginals(checkType, row));

            if (applied.Count == 0)
            {
                return BadRequest(new
                {
                    success = false,
                    message = "None of these corrections could be applied: " +
                              string.Join(", ", refused) +
                              " no longer name columns this check can write."
                });
            }

            contact.updated_at = now;

            row.SetSuggestionsJson(checkType, ValidationSuggestionJson.Serialize(suggestions));
            row.UpdatedAt = now;

            await _context.SaveChangesAsync();

            var message = $"{applied.Count} correction{(applied.Count == 1 ? "" : "s")} applied.";

            if (refused.Count > 0)
                message += $" {string.Join(", ", refused)} could not be written and {(refused.Count == 1 ? "is" : "are")} still waiting.";

            return Ok(new
            {
                success = true,
                message,
                applied,
                checkType,
                suggestions,
                suggestionsJson = row.SuggestionsJsonFor(checkType)
            });
        }

        /// <summary>
        /// Applies every correction one check still has pending, across a whole
        /// selection of contacts, in a single save.
        /// </summary>
        /// <remarks>
        /// The per-contact endpoint above is the one a popover calls, and it
        /// stays the normal path. This one is for the other shape the same job
        /// takes: an enhancement run over five hundred contacts comes back with
        /// a proposal on nearly every row, the user reads a sample, decides the
        /// run was good, and the remaining work is clicking Accept five hundred
        /// times. That is not review, it is typing, and it is five hundred
        /// round trips each rewriting one row.
        ///
        /// Every proposal still goes through exactly the same checks as a
        /// single Accept - the field is re-resolved against this client's live
        /// columns and attributes, and anything that no longer names a writable
        /// column is left pending and counted rather than silently dropped. A
        /// contact with nothing pending is skipped rather than failing the
        /// request: in a bulk selection, most rows being done already is the
        /// normal case.
        ///
        /// Everything is written in one SaveChanges, so the selection either
        /// lands or it does not - a half-applied bulk accept would leave the
        /// user with no way to tell which rows they still have to read.
        /// </remarks>
        [HttpPost("suggestions/accept-all-bulk")]
        public async Task<IActionResult> AcceptAllSuggestionsBulk(
            [FromBody] AcceptAllSuggestionsBulkRequestDto request)
        {
            if (request == null || request.ClientId <= 0)
                return BadRequest(new { success = false, message = "A valid client is required." });

            var checkType = ValidationCheckTypes.Normalize(
                request.CheckType ?? ValidationCheckTypes.DataEnhancement);

            if (!ValidationCheckTypes.IsKnown(checkType))
                return BadRequest(new { success = false, message = "Unknown check." });

            var ids = (request.ContactIds ?? new List<int>())
                .Where(id => id > 0)
                .Distinct()
                .ToList();

            if (ids.Count == 0)
                return BadRequest(new { success = false, message = "Select at least one contact." });

            var rows = await _context.contact_validations
                .Where(v => v.ClientId == request.ClientId && ids.Contains(v.ContactId))
                .ToListAsync();

            // Scoped to the client's own data files, like every other write in
            // here: a contact id arriving in the body must not be able to reach
            // another client's record.
            var contacts = await _context.contacts
                .Where(c => ids.Contains(c.id) &&
                            _context.data_files.Any(f =>
                                f.id == c.DataFileId && f.client_id == request.ClientId))
                .ToListAsync();

            var contactById = contacts.ToDictionary(c => c.id);
            var now = DateTime.UtcNow;

            var appliedCount = 0;
            var refusedCount = 0;
            var contactsChanged = 0;
            var contactsWithNothingPending = 0;
            var results = new List<object>();

            foreach (var row in rows)
            {
                var suggestions = ValidationSuggestionJson.Deserialize(
                    row.SuggestionsJsonFor(checkType));

                var pending = suggestions
                    .Where(item => item.Status == ValidationSuggestionStatuses.Pending)
                    .ToList();

                if (pending.Count == 0)
                {
                    contactsWithNothingPending++;
                    continue;
                }

                if (!contactById.TryGetValue(row.ContactId, out var contact))
                    continue;

                var (applied, refused) = await ApplyPendingSuggestionsAsync(
                    request.ClientId, contact, checkType, pending, request.ResolvedBy, now,
                    KeepsOriginals(checkType, row));

                refusedCount += refused.Count;

                if (applied.Count == 0) continue;

                contact.updated_at = now;
                row.SetSuggestionsJson(checkType, ValidationSuggestionJson.Serialize(suggestions));
                row.UpdatedAt = now;

                appliedCount += applied.Count;
                contactsChanged++;

                // Returned per contact so a caller that keeps rows on screen
                // can patch them, the same way the single-contact endpoint lets
                // a popover patch its own row.
                results.Add(new
                {
                    contactId = row.ContactId,
                    applied,
                    suggestions,
                    suggestionsJson = row.SuggestionsJsonFor(checkType)
                });
            }

            if (contactsChanged > 0)
                await _context.SaveChangesAsync();

            // Nothing to apply is reported as a success with a count of zero
            // rather than as a failure: the caller usually has another step
            // after this one, and "these were all done already" must not read
            // to it as a broken request.
            var message = contactsChanged == 0
                ? (contactsWithNothingPending > 0
                    ? "There was nothing left to accept on the selected contacts."
                    : "None of the selected contacts have corrections waiting.")
                : $"{appliedCount} correction{(appliedCount == 1 ? "" : "s")} applied across " +
                  $"{contactsChanged} contact{(contactsChanged == 1 ? "" : "s")}.";

            if (refusedCount > 0)
                message += $" {refusedCount} could not be written and {(refusedCount == 1 ? "is" : "are")} still waiting.";

            return Ok(new
            {
                success = true,
                message,
                checkType,
                appliedCount,
                refusedCount,
                contactsUpdated = contactsChanged,
                contactsSkipped = ids.Count - contactsChanged,
                results
            });
        }

        /// <summary>
        /// Writes one contact's pending corrections and marks each one
        /// accepted, returning what landed and what was refused.
        /// </summary>
        /// <remarks>
        /// Shared by the single-contact and bulk accept-all endpoints so the
        /// two cannot drift: the rules about which field a check may write are
        /// the whole safety of this feature, and keeping them in two loops is
        /// how one of them ends up out of date.
        ///
        /// It mutates the suggestion objects it is given - the caller still
        /// holds the full list, including the ones already resolved, and is the
        /// one that serializes it back onto the row.
        /// </remarks>
        private async Task<(List<object> Applied, List<string> Refused)> ApplyPendingSuggestionsAsync(
            int clientId,
            PitchGenApi.Models.Contact contact,
            string checkType,
            List<ValidationSuggestionDto> pending,
            string? resolvedBy,
            DateTime now,
            bool preserveOriginals)
        {
            var applied = new List<object>();
            var refused = new List<string>();

            foreach (var suggestion in pending)
            {
                object? outcome;

                if (ValidationCheckTypes.AcceptsFields(checkType))
                {
                    outcome = await ApplyEnhancementValueAsync(
                        clientId, contact, suggestion, now, resolvedBy, preserveOriginals);
                }
                else if (ValidationSuggestionFields.IsWritableBy(checkType, suggestion.Field) &&
                         ValidationSuggestionFields.Apply(contact, suggestion.Field, suggestion.Suggested))
                {
                    outcome = new
                    {
                        field = suggestion.Field,
                        columnKey = suggestion.Field,
                        // The other four checks keep no originals: they correct
                        // what the record claims rather than filling columns
                        // the user chose. Sent as null so every accept response
                        // has the same shape.
                        originalColumnKey = (string?)null,
                        originalValue = (string?)null,
                        value = suggestion.Suggested,
                        fullName = contact.full_name,
                        firstName = contact.first_name,
                        lastName = contact.last_name,
                        customFieldId = (int?)null,
                        customFieldName = (string?)null
                    };
                }
                else
                {
                    outcome = null;
                }

                if (outcome == null)
                {
                    // Left pending on purpose. The user can still see what it
                    // was and decide, which is more use than a correction that
                    // quietly disappeared into a bulk action.
                    refused.Add(SuggestionLabel(checkType, suggestion));
                    continue;
                }

                applied.Add(outcome);

                suggestion.Status = ValidationSuggestionStatuses.Accepted;
                suggestion.ResolvedAt = now;
                suggestion.ResolvedBy = resolvedBy;
            }

            return (applied, refused);
        }

        private async Task<IActionResult> ResolveSuggestionAsync(
            ResolveSuggestionRequestDto request,
            bool accept)
        {
            if (request == null || request.ClientId <= 0 || request.ContactId <= 0)
                return BadRequest(new { success = false, message = "A valid client and contact are required." });

            if (string.IsNullOrWhiteSpace(request.SuggestionId))
                return BadRequest(new { success = false, message = "No suggestion was identified." });

            var checkType = ValidationCheckTypes.Normalize(
                request.CheckType ?? ValidationCheckTypes.DataIntegrity);

            if (!ValidationCheckTypes.IsKnown(checkType))
                return BadRequest(new { success = false, message = "Unknown check." });

            var row = await _context.contact_validations
                .FirstOrDefaultAsync(v =>
                    v.ClientId == request.ClientId && v.ContactId == request.ContactId);

            if (row == null)
                return NotFound(new { success = false, message = "This contact has not been validated." });

            var suggestions = ValidationSuggestionJson.Deserialize(
                row.SuggestionsJsonFor(checkType));

            var suggestion = suggestions.FirstOrDefault(
                item => string.Equals(item.Id, request.SuggestionId, StringComparison.OrdinalIgnoreCase));

            if (suggestion == null)
            {
                // Most often the check was re-run since the grid loaded, which
                // replaced the list. Saying so is more use than "not found",
                // because the fix is to reload rather than to try again.
                return NotFound(new
                {
                    success = false,
                    message = "That suggestion is no longer on this contact. Reload the list to see the current ones."
                });
            }

            if (suggestion.Status != ValidationSuggestionStatuses.Pending)
            {
                return BadRequest(new
                {
                    success = false,
                    message = $"This suggestion has already been {suggestion.Status}."
                });
            }

            var now = DateTime.UtcNow;
            object? applied = null;

            if (accept)
            {
                // Scoped to the client's own data files: a suggestion id from
                // one client's validation row must not be able to name another
                // client's contact.
                var contact = await _context.contacts
                    .FirstOrDefaultAsync(c =>
                        c.id == request.ContactId &&
                        _context.data_files.Any(f =>
                            f.id == c.DataFileId && f.client_id == request.ClientId));

                if (contact == null)
                    return NotFound(new { success = false, message = "Contact not found." });

                if (ValidationCheckTypes.AcceptsFields(checkType))
                {
                    applied = await ApplyEnhancementValueAsync(
                        request.ClientId, contact, suggestion, now,
                        request.ResolvedBy, KeepsOriginals(checkType, row));

                    if (applied == null)
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message =
                                $"{suggestion.Label ?? suggestion.Field} is no longer a column this " +
                                "client has, so the value could not be written."
                        });
                    }
                }
                else
                {
                    // Checked again here rather than trusting what was stored:
                    // the field sets are what stop one check rewriting
                    // another's evidence, and a row written before a set was
                    // narrowed must not still be applyable.
                    if (!ValidationSuggestionFields.IsWritableBy(checkType, suggestion.Field) ||
                        !ValidationSuggestionFields.Apply(contact, suggestion.Field, suggestion.Suggested))
                    {
                        return BadRequest(new
                        {
                            success = false,
                            message = $"{suggestion.Field} is not a field this check can correct."
                        });
                    }

                    applied = new
                    {
                        field = suggestion.Field,
                        // The seven fields these checks write are all named
                        // after their database column, so the key is already
                        // the name the row carries. Sent anyway, so a caller
                        // patching a row never has to know which checks that
                        // is true of.
                        columnKey = suggestion.Field,
                        originalColumnKey = (string?)null,
                        originalValue = (string?)null,
                        value = suggestion.Suggested,
                        // The name write also rebuilds the two split columns,
                        // and the grid shows those rather than full_name, so it
                        // needs all three back or the row it patches goes
                        // stale.
                        fullName = contact.full_name,
                        firstName = contact.first_name,
                        lastName = contact.last_name,
                        customFieldId = (int?)null,
                        customFieldName = (string?)null
                    };
                }

                contact.updated_at = now;
            }

            suggestion.Status = accept
                ? ValidationSuggestionStatuses.Accepted
                : ValidationSuggestionStatuses.Dismissed;
            suggestion.ResolvedAt = now;
            suggestion.ResolvedBy = request.ResolvedBy;

            row.SetSuggestionsJson(checkType, ValidationSuggestionJson.Serialize(suggestions));
            row.UpdatedAt = now;

            await _context.SaveChangesAsync();

            return Ok(new
            {
                success = true,
                message = accept
                    ? $"{SuggestionLabel(checkType, suggestion)} updated."
                    : "Suggestion dismissed.",
                applied,
                checkType,
                // The whole list back, serialised the way the grid stores it,
                // so one row can be patched from this response alone.
                suggestions,
                suggestionsJson = row.SuggestionsJsonFor(checkType)
            });
        }

        /// <summary>
        /// How a suggestion is named in the message the user reads.
        ///
        /// The label the run stored wins. Both column-driven checks set it,
        /// and for the enhancement check it is the only name there is: its
        /// fields can be the client's own attributes, whose names are not
        /// compiled in anywhere. Without one, a contact column is named from
        /// the catalogue and anything else falls back to its key.
        /// </summary>
        private static string SuggestionLabel(
            string checkType,
            ValidationSuggestionDto suggestion) =>
            !string.IsNullOrWhiteSpace(suggestion.Label)
                ? suggestion.Label!
                : ValidationCheckTypes.AcceptsFields(checkType)
                    ? DataEnhancementFields.SystemLabel(suggestion.Field)
                    : ValidationSuggestionFields.Label(suggestion.Field);

        /// <summary>
        /// Writes one accepted enhancement value, to a contact column or to a
        /// custom attribute, and returns what the grid needs to patch its row.
        /// Null when the column no longer exists or is not one this check may
        /// write.
        /// </summary>
        /// <remarks>
        /// The field name is re-resolved against the client's live attributes
        /// rather than trusted from the stored suggestion, for the same reason
        /// the other four checks re-check their field sets here: what is in the
        /// column is a language model's claim until something on this side of
        /// the wire has checked it. Resolving it against this client's own
        /// attributes is also what stops a suggestion row naming
        /// <c>custom:17</c> from reaching another client's attribute 17.
        /// </remarks>
        /// <summary>
        /// Whether this contact's enhancement run was told to keep the values
        /// it replaces. Null - a run from before the box existed - reads as
        /// yes, because an unwanted copy costs a hidden column and a missing
        /// one costs the value.
        /// </summary>
        private static bool PreservesOriginals(ContactValidation row) =>
            row.DataEnhancementPreserveOriginals != false;

        /// <summary>
        /// Whether accepting this check's correction should leave a copy of
        /// the value it replaces in an "Original ..." column.
        ///
        /// Only enrichment does. The integrity check now writes the same
        /// columns through the same code, but it corrects what the record
        /// claims rather than filling columns the user chose, its panel offers
        /// no such choice, and the flag on the row was written by whichever
        /// enrichment run touched this contact last - reading it here would
        /// let one check's setting decide another check's writes.
        /// </summary>
        private static bool KeepsOriginals(string checkType, ContactValidation row) =>
            checkType == ValidationCheckTypes.DataEnhancement && PreservesOriginals(row);

        /// <summary>
        /// A copy that was taken just now, and what the grid should call it.
        /// Null from <see cref="CaptureOriginalAsync"/> when there was nothing
        /// new to take.
        /// </summary>
        private sealed record CapturedOriginal(string ColumnKey, string? Value);

        /// <summary>
        /// Keeps the value a column is about to lose, unless this contact and
        /// column have been through enrichment before.
        /// </summary>
        /// <remarks>
        /// The second-run rule lives here and in the unique index on
        /// (contact_id, field_key). This check is what keeps the common path
        /// quiet; the index is what makes the rule true, including for two
        /// accepts that race on the same cell.
        ///
        /// Returns null when a copy already exists, which is also the right
        /// answer for the caller: the row on screen was loaded with that
        /// earlier copy already in it, so there is nothing to patch. The value
        /// returned is the one just captured, not the one already stored, so a
        /// patched row can never disagree with the database.
        /// </remarks>
        private async Task<CapturedOriginal?> CaptureOriginalAsync(
            int clientId,
            int contactId,
            string fieldKey,
            string fieldLabel,
            string? previousValue,
            DateTime now,
            string? capturedBy)
        {
            var label = string.IsNullOrWhiteSpace(fieldLabel) ? fieldKey : fieldLabel.Trim();

            // Local first: a bulk accept adds rows it has not saved yet, and
            // the database cannot see those. Without this, two suggestions for
            // the same cell in one request would both insert and the save would
            // fail on the index, losing the whole batch.
            var alreadyPending = _context.contact_original_values.Local.Any(
                existing => existing.ContactId == contactId &&
                            string.Equals(existing.FieldKey, fieldKey, StringComparison.OrdinalIgnoreCase));

            if (alreadyPending) return null;

            var alreadyStored = await _context.contact_original_values
                .AnyAsync(existing =>
                    existing.ContactId == contactId && existing.FieldKey == fieldKey);

            if (alreadyStored) return null;

            _context.contact_original_values.Add(new ContactOriginalValue
            {
                ClientId = clientId,
                ContactId = contactId,
                FieldKey = fieldKey,
                FieldLabel = label.Length > 200 ? label[..200] : label,
                OriginalValue = previousValue,
                CapturedAt = now,
                CapturedBy = capturedBy
            });

            return new CapturedOriginal(ContactOriginalValues.LabelFor(label), previousValue);
        }

        private async Task<object?> ApplyEnhancementValueAsync(
            int clientId,
            PitchGenApi.Models.Contact contact,
            ValidationSuggestionDto suggestion,
            DateTime now,
            string? resolvedBy,
            bool preserveOriginals)
        {
            var value = suggestion.Suggested?.Trim();

            if (string.IsNullOrWhiteSpace(value)) return null;

            if (!DataEnhancementFields.TryParseCustomKey(suggestion.Field, out var customFieldId))
            {
                var key = DataEnhancementFields.NormalizeSystem(suggestion.Field);

                if (key == null) return null;

                // Read before the write, and captured before it too: once
                // ApplySystem has run, what the column used to hold exists
                // nowhere - the suggestion's own "current" side is replaced
                // wholesale by the next run over this contact.
                var previous = DataEnhancementFields.ReadSystem(contact, key);

                if (!DataEnhancementFields.ApplySystem(contact, key, value))
                    return null;

                var captured = preserveOriginals
                    ? await CaptureOriginalAsync(
                        clientId, contact.id, key,
                        DataEnhancementFields.SystemLabel(key), previous, now, resolvedBy)
                    : null;

                return new
                {
                    field = key,
                    originalColumnKey = captured?.ColumnKey,
                    originalValue = captured?.Value,
                    // Not the same string as the key for the four company
                    // columns: they reach the browser camel-cased, and a patch
                    // written under the key would change nothing on screen.
                    columnKey = DataEnhancementFields.RowKeyFor(key),
                    value,
                    fullName = contact.full_name,
                    firstName = contact.first_name,
                    lastName = contact.last_name,
                    customFieldId = (int?)null,
                    customFieldName = (string?)null
                };
            }

            var customField = await _context.crm_custom_fields
                .FirstOrDefaultAsync(field =>
                    field.id == customFieldId && field.client_id == clientId);

            if (customField == null) return null;

            var existing = await _context.contact_custom_field_values
                .FirstOrDefaultAsync(row =>
                    row.contact_id == contact.id && row.field_id == customField.id);

            // A contact with no row for this attribute had it empty, which is
            // the commonest case for this check and a real original: captured
            // as null so a later run cannot mistake the enriched value for one.
            var previousCustom = existing?.value;

            var capturedCustom = preserveOriginals
                ? await CaptureOriginalAsync(
                    clientId, contact.id,
                    DataEnhancementFields.CustomKey(customField.id),
                    customField.field_name, previousCustom, now, resolvedBy)
                : null;

            if (existing == null)
            {
                _context.contact_custom_field_values.Add(new ContactCustomFieldValue
                {
                    client_id = clientId,
                    contact_id = contact.id,
                    field_id = customField.id,
                    value = value,
                    created_at = now
                });
            }
            else
            {
                existing.value = value;
            }

            return new
            {
                field = suggestion.Field,
                originalColumnKey = capturedCustom?.ColumnKey,
                originalValue = capturedCustom?.Value,
                // A custom attribute has no column of its own on the row; the
                // name below is where it actually lives.
                columnKey = (string?)null,
                value,
                fullName = contact.full_name,
                firstName = contact.first_name,
                lastName = contact.last_name,
                customFieldId = (int?)customField.id,
                // The grid keys a row's custom values by the attribute's name,
                // not its id, so the name is what a patch needs to find the
                // cell it has just changed.
                customFieldName = customField.field_name
            };
        }

        private static ContactValidationDto ToDto(ContactValidation row)
        {
            var sources = new List<ValidationSourceDto>();

            if (!string.IsNullOrWhiteSpace(row.SourcesJson))
            {
                try
                {
                    sources = JsonConvert.DeserializeObject<List<ValidationSourceDto>>(row.SourcesJson)
                              ?? new List<ValidationSourceDto>();
                }
                catch (JsonException)
                {
                    // A malformed sources blob must not take the whole row's
                    // scores down with it.
                    sources = new List<ValidationSourceDto>();
                }
            }

            return new ContactValidationDto
            {
                ContactId = row.ContactId,
                ContactFitConfidence = row.ContactFitConfidence,
                ContactFitComments = row.ContactFitComments,
                ContactFitBriefId = row.ContactFitBriefId,
                ContactFitCheckedAt = row.ContactFitCheckedAt,
                DataIntegrityConfidence = row.DataIntegrityConfidence,
                DataIntegrityComments = row.DataIntegrityComments,
                DataIntegrityCheckedAt = row.DataIntegrityCheckedAt,
                LiveContactConfidence = row.LiveContactConfidence,
                LiveContactComments = row.LiveContactComments,
                LiveContactCheckedAt = row.LiveContactCheckedAt,
                EmailValidityConfidence = row.EmailValidityConfidence,
                EmailValidityStatus = row.EmailValidityStatus,
                EmailValiditySource = row.EmailValiditySource,
                EmailValidityComments = row.EmailValidityComments,
                EmailCheckedAt = row.EmailCheckedAt,
                DataEnhancementConfidence = row.DataEnhancementConfidence,
                DataEnhancementComments = row.DataEnhancementComments,
                DataEnhancementCheckedAt = row.DataEnhancementCheckedAt,
                Sources = sources,
                ContactFitSuggestions = ValidationSuggestionJson.Deserialize(row.ContactFitSuggestionsJson),
                DataIntegritySuggestions = ValidationSuggestionJson.Deserialize(row.DataIntegritySuggestionsJson),
                LiveContactSuggestions = ValidationSuggestionJson.Deserialize(row.LiveContactSuggestionsJson),
                EmailValiditySuggestions = ValidationSuggestionJson.Deserialize(row.EmailValiditySuggestionsJson),
                DataEnhancementSuggestions = ValidationSuggestionJson.Deserialize(row.DataEnhancementSuggestionsJson),
                IsVerified = row.IsVerified,
                VerifiedAt = row.VerifiedAt,
                VerifiedBy = row.VerifiedBy,
                ManualScores = ManualScoreMarks.Read(row.ManualScoresJson)
            };
        }

        // =============================================================
        // Metadata for the run panel
        // =============================================================

        /// <summary>
        /// The four checks with their labels, so the run panel does not have to
        /// keep its own copy of the descriptions.
        /// </summary>
        /// <summary>
        /// The columns a Customisable Data Enhancement run can be pointed at:
        /// the contact's own, then this client's custom attributes.
        /// </summary>
        /// <remarks>
        /// Served from here rather than assembled in the browser from the CRM's
        /// column endpoints, because the keys have to be the ones the run will
        /// accept. The picker offering a column the runner would then drop is
        /// the failure this endpoint exists to make impossible: one list, built
        /// from the same <see cref="EnhancementFieldSet"/> the run resolves
        /// against.
        ///
        /// The custom attributes are listed in the order the client arranged
        /// them, so the picker reads like their own grid rather than like the
        /// database.
        /// </remarks>
        [HttpGet("enhancement-fields")]
        public async Task<IActionResult> GetEnhancementFields([FromQuery] int clientId)
        {
            if (clientId <= 0)
                return BadRequest(new { success = false, message = "A valid client is required." });

            var fields = DataEnhancementFields.SystemFields
                .Select(field => new EnhancementFieldDto
                {
                    Key = field.Key,
                    Label = field.Label,
                    Description = field.Description,
                    IsCustom = false
                })
                .ToList();

            var customFields = await _context.crm_custom_fields
                .AsNoTracking()
                .Where(field => field.client_id == clientId)
                .OrderBy(field => field.sort_order)
                .ThenBy(field => field.id)
                .ToListAsync();

            var custom = EnhancementFieldSet.Build(
                customFields.Select(field => DataEnhancementFields.CustomKey(field.id)),
                customFields);

            fields.AddRange(custom.Fields.Select(field => new EnhancementFieldDto
            {
                Key = field.Key,
                Label = field.Label,
                Description = field.Description,
                IsCustom = true,
                CustomFieldId = field.CustomFieldId,
                FieldType = field.FieldType,
                Options = field.Options.ToList()
            }));

            return Ok(new { success = true, fields });
        }

        [HttpGet("check-types")]
        public IActionResult GetCheckTypes() => Ok(new
        {
            success = true,
            checkTypes = ValidationCheckTypes.All.Select(key =>
            {
                var (label, description) = ValidationCheckTypes.Describe(key);

                return new
                {
                    key,
                    label,
                    description,
                    requiresBrief = ValidationCheckTypes.RequiresBrief(key),
                    usesWebSearch = ValidationCheckTypes.UsesWebSearch(key),
                    // True for exactly one check, and it is what tells the run
                    // panel to show the column picker and the instruction box
                    // instead of starting the run on the next click.
                    requiresFields = ValidationCheckTypes.RequiresFields(key)
                };
            })
        });
    }
}
