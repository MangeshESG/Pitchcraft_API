using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PitchGenApi.Database;
using PitchGenApi.Model;

namespace PitchGenApi.Controllers
{
    /// <summary>
    /// The email search's saved stage pipelines.
    ///
    /// A controller of its own rather than more endpoints on
    /// ContactValidationController: that one is the validate/enrich run itself,
    /// and the extension talks to the email search through
    /// <see cref="ExtensionController"/>. Neither needed to change for presets
    /// to exist, and neither did — the extension sends no stage list and so
    /// keeps running every stage in its default order, exactly as before.
    /// </summary>
    [ApiController]
    [Route("api/[controller]")]
    public class EmailEnrichmentController : ControllerBase
    {
        private readonly AppDbContext _context;

        private const int MaxDescriptionLength = 500;

        public EmailEnrichmentController(AppDbContext context)
        {
            _context = context;
        }

        // ------------------------------------------------------------ shapes

        public sealed class EmailPresetDto
        {
            public int Id { get; set; }
            public int? ClientId { get; set; }
            public string Name { get; set; } = "";
            public string? Description { get; set; }
            public bool IsSystem { get; set; }
            public bool IsDefault { get; set; }
            public List<string> Stages { get; set; } = new();

            /// <summary>The branching flow, or null for a plain list preset.</summary>
            public EmailEnrichmentFlow? Flow { get; set; }
        }

        public sealed class SaveEmailPresetDto
        {
            public int Id { get; set; }
            public int ClientId { get; set; }
            public string Name { get; set; } = "";
            public string? Description { get; set; }
            public bool IsSystem { get; set; }
            public bool IsDefault { get; set; }
            /// <summary>The stages to run, in the order to run them.</summary>
            public List<string> Stages { get; set; } = new();

            /// <summary>
            /// The preset as a branching flow. When sent, it is what the run
            /// follows and <see cref="Stages"/> is worked out from it; when
            /// null the preset is a plain list and any flow it had is dropped.
            /// </summary>
            public EmailEnrichmentFlow? Flow { get; set; }

            public string? UpdatedBy { get; set; }
        }

        private static EmailPresetDto ToDto(EmailEnrichmentPreset preset) => new()
        {
            Id = preset.Id,
            ClientId = preset.ClientId,
            Name = preset.Name,
            Description = preset.Description,
            IsSystem = preset.IsSystem,
            IsDefault = preset.IsDefault,
            Stages = preset.Stages,
            Flow = preset.Flow
        };

        /// <summary>
        /// Whether this account may write system presets. Read from
        /// ClientDetails, never from anything the caller sent.
        /// </summary>
        private async Task<bool> CallerIsAdminAsync(int clientId) =>
            clientId > 0 &&
            await _context.ClientDetails
                .AsNoTracking()
                .AnyAsync(client => client.Id == clientId && client.IsAdmin);

        // ------------------------------------------------------------ stages

        /// <summary>
        /// The stages a preset can run, in their default order.
        ///
        /// Served rather than hard-coded in the panel so the names, the default
        /// order, the keys and — now that presets reorder them — which stages
        /// need what have exactly one home. Adding a sixth stage is an entry in
        /// <see cref="EmailEnrichmentStages.Definitions"/>; the preset editor
        /// picks it up from here without being changed.
        /// </summary>
        [HttpGet("stages")]
        public IActionResult GetStages() => Ok(new
        {
            success = true,

            // The order is what a preset starts from, not what it is held to.
            defaultOrder = EmailEnrichmentStages.DefaultOrder,

            stages = EmailEnrichmentStages.Definitions.Select(stage => new
            {
                key = stage.Key,

                // Its position in the default order. A run reports its own
                // numbers, because a reordered preset makes those two
                // different things.
                number = EmailEnrichmentStages.NumberOf(stage.Key),
                label = stage.Label,
                description = stage.Description,

                // "finder" produces an address, "verifier" judges one. The
                // editor needs the difference to warn about a verifier with no
                // search in front of it.
                kind = stage.Kind == EmailStageKind.Verifier ? "verifier" : "finder",
                needsLinkedInUrl = stage.NeedsLinkedInUrl,
                needsEmail = stage.NeedsEmail
            })
        });

        // ----------------------------------------------------------- presets

        [HttpGet("presets")]
        public async Task<IActionResult> GetPresets([FromQuery] int clientId)
        {
            if (clientId <= 0)
                return BadRequest(new { success = false, message = "clientId must be greater than 0." });

            // The account's own presets plus the system ones, which have no
            // client of their own and belong to everybody.
            var rows = await _context.email_enrichment_presets
                .AsNoTracking()
                .Where(p => p.ClientId == clientId || p.IsSystem)
                .OrderByDescending(p => p.IsDefault)
                .ThenByDescending(p => p.IsSystem)
                .ThenBy(p => p.Name)
                .ToListAsync();

            return Ok(new { success = true, presets = rows.Select(ToDto) });
        }

        [HttpPost("presets")]
        public async Task<IActionResult> SavePreset([FromBody] SaveEmailPresetDto dto)
        {
            if (dto == null || dto.ClientId <= 0)
                return BadRequest(new { success = false, message = "A valid client is required." });

            if (string.IsNullOrWhiteSpace(dto.Name))
                return BadRequest(new { success = false, message = "Give the preset a name." });

            // Order-preserving: the sequence the editor sent is the
            // sequence the run uses, which is the whole point of a reorderable
            // pipeline. Unknown keys and duplicates are dropped.
            var stages = EmailEnrichmentStages.Normalize(dto.Stages);

            // A flow, when sent, is the preset: it is checked here so a broken
            // drawing is refused with a reason instead of failing every
            // contact of the next run. Its stage list is derived from it, so
            // the two can never disagree.
            if (dto.Flow != null)
            {
                var flowErrors = EmailEnrichmentFlows.Validate(dto.Flow);

                if (flowErrors.Count > 0)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = string.Join(" ", flowErrors),
                        errors = flowErrors
                    });
                }

                stages = EmailEnrichmentFlows.StageKeys(dto.Flow);
                dto.Stages = stages;
            }

            // Normalize turns an empty selection into every stage, which is
            // right for reading a stored row and wrong for saving one: a user
            // who ticked nothing meant nothing, and should be told rather than
            // quietly given the opposite.
            if (dto.Stages == null || !dto.Stages.Any(EmailEnrichmentStages.IsKnown))
            {
                return BadRequest(new
                {
                    success = false,
                    message = "Choose at least one stage for this preset to run."
                });
            }

            var name = dto.Name.Trim();

            var existing = dto.Id > 0
                ? await _context.email_enrichment_presets.FirstOrDefaultAsync(p => p.Id == dto.Id)
                : null;

            if (dto.Id > 0 && existing == null)
                return NotFound(new { success = false, message = "That preset no longer exists." });

            // Fetched before the admin check so that editing a system preset
            // needs the same rights as creating one, however the request is
            // dressed.
            var wantsSystem = dto.IsSystem || (existing?.IsSystem ?? false);

            if (wantsSystem && !await CallerIsAdminAsync(dto.ClientId))
            {
                return StatusCode(403, new
                {
                    success = false,
                    message = "Only an admin can create or change a system preset."
                });
            }

            if (existing != null && !existing.IsSystem && existing.ClientId != dto.ClientId)
                return NotFound(new { success = false, message = "That preset no longer exists." });

            var clash = await _context.email_enrichment_presets
                .AnyAsync(p => (p.IsSystem || p.ClientId == dto.ClientId) &&
                               p.Name == name &&
                               p.Id != dto.Id);

            if (clash)
                return BadRequest(new { success = false, message = $"A preset called '{name}' already exists." });

            var description = dto.Description?.Trim();
            if (description?.Length > MaxDescriptionLength)
                description = description[..MaxDescriptionLength];

            EmailEnrichmentPreset preset;

            if (existing != null)
            {
                preset = existing;
                preset.Name = name;
                preset.Description = string.IsNullOrWhiteSpace(description) ? null : description;
                preset.Stages = stages;
                preset.Flow = dto.Flow;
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
                preset = new EmailEnrichmentPreset
                {
                    ClientId = wantsSystem ? null : dto.ClientId,
                    IsSystem = wantsSystem,
                    Name = name,
                    Description = string.IsNullOrWhiteSpace(description) ? null : description,
                    Stages = stages,
                    Flow = dto.Flow,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedBy = dto.UpdatedBy
                };

                _context.email_enrichment_presets.Add(preset);
            }

            if (dto.IsDefault)
                await ClearOtherDefaultsAsync(preset.ClientId, preset);

            preset.IsDefault = dto.IsDefault;

            await _context.SaveChangesAsync();

            return Ok(new { success = true, preset = ToDto(preset) });
        }

        [HttpPost("presets/set-default")]
        public async Task<IActionResult> SetDefaultPreset(
            [FromQuery] int clientId,
            [FromQuery] int presetId)
        {
            var preset = await _context.email_enrichment_presets
                .FirstOrDefaultAsync(p => p.Id == presetId && (p.ClientId == clientId || p.IsSystem));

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

            await ClearOtherDefaultsAsync(preset.ClientId, preset);

            preset.IsDefault = true;
            preset.UpdatedAt = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            return Ok(new { success = true, preset = ToDto(preset) });
        }

        [HttpPost("presets/delete/{id}")]
        public async Task<IActionResult> DeletePreset(int id, [FromQuery] int clientId)
        {
            var preset = await _context.email_enrichment_presets
                .FirstOrDefaultAsync(p => p.Id == id && (p.ClientId == clientId || p.IsSystem));

            if (preset == null)
                return NotFound(new { success = false, message = "That preset no longer exists." });

            if (preset.IsSystem && !await CallerIsAdminAsync(clientId))
            {
                return StatusCode(403, new
                {
                    success = false,
                    message = "Only an admin can delete a system preset."
                });
            }

            _context.email_enrichment_presets.Remove(preset);
            await _context.SaveChangesAsync();

            return Ok(new { success = true });
        }

        /// <summary>
        /// Leaves at most one default per owner. The filtered unique index
        /// enforces it too; this is what stops the save failing on it.
        /// </summary>
        private async Task ClearOtherDefaultsAsync(int? clientId, EmailEnrichmentPreset keep)
        {
            var others = await _context.email_enrichment_presets
                .Where(p => p.ClientId == clientId && p.IsDefault)
                .ToListAsync();

            foreach (var other in others)
            {
                if (!ReferenceEquals(other, keep))
                    other.IsDefault = false;
            }
        }
    }
}
