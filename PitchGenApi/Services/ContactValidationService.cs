namespace PitchGenApi.Services
{
    using System.Diagnostics;
    using System.Text;
    using System.Threading.Channels;
    using Microsoft.EntityFrameworkCore;
    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.Extensions.Options;
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using PitchGenApi.Database;
    using PitchGenApi.Interfaces;
    using PitchGenApi.Model;
    using PitchGenApi.Model.DTOs;
    using PitchGenApi.Models;

    /// <summary>
    /// Runs the four Audience Assurance checks over selected contacts.
    ///
    /// The economics drive most of the design here. Tokens are almost free —
    /// a hundred contacts is a fraction of a cent — while each web search
    /// costs roughly a cent, so everything is arranged to send one request per
    /// batch instead of one per contact, to reuse company research across
    /// contacts at the same employer, and to keep the checks that need no
    /// search from ever making one. Every run records what it actually spent.
    /// </summary>
    public class ContactValidationService : IContactValidationService
    {
        /// <summary>Contacts covered by one credit.</summary>
        private const int ContactsPerCredit = 10;

        /// <summary>
        /// How many columns one enhancement run may be pointed at.
        ///
        /// Not a storage limit - it is what the model can hold in its head at
        /// once. Every column asked for is researched for every contact in the
        /// batch, so the work, the output budget and the chance of the reply
        /// being truncated all grow with this number. Twenty-five is more
        /// columns than any contact grid shows at once.
        /// </summary>
        private const int MaxEnhancementFields = 25;

        /// <summary>
        /// <summary>
        /// How long one batch may wait on a provider before it is abandoned.
        ///
        /// The HttpClient timeout is ten minutes, which is a ceiling for a
        /// request, not a budget for a queue: a single wedged call at that
        /// length holds a runner slot long enough for every other client to
        /// notice. Three minutes is generous for fifty contacts even with web
        /// search, and it stays well inside <see cref="DefaultStaleAfter"/> so
        /// a slow batch is never mistaken for a dead one.
        /// </summary>
        /// <summary>
        /// Appended to a research prompt on the retry after a batch came back
        /// with no searches. Deliberately blunt, and deliberately says what to
        /// do when nothing is found: the failure mode it answers is a model
        /// that decided the contacts were not worth looking up, and telling it
        /// to score low without evidence is what stops it skipping the search
        /// to "help".
        /// </summary>
        private const string SearchRequiredReminder =
            "\n\nIMPORTANT: You did not search the web on the previous attempt. " +
            "You MUST use the web_search tool for every contact above before you " +
            "answer, even when you believe you already know the answer, and even " +
            "when the company or title looks unfamiliar or the record looks " +
            "incomplete. If a search returns nothing useful for a contact, say so " +
            "in that contact's comment and score it low — do not skip the search.";

        private static readonly TimeSpan DefaultModelCallTimeout = TimeSpan.FromMinutes(3);

        /// <summary>
        /// How quiet a running job must go before it is treated as abandoned.
        /// Must stay comfortably above <see cref="DefaultModelCallTimeout"/>,
        /// or a legitimately slow batch would be requeued underneath itself and
        /// run twice.
        /// </summary>
        private static readonly TimeSpan DefaultStaleAfter = TimeSpan.FromMinutes(10);

        /// <summary>
        /// Claims allowed before a job is failed for good. A run that reliably
        /// kills its process would otherwise be requeued forever, taking a
        /// runner slot with it every time.
        /// </summary>
        private const int DefaultMaxAttempts = 3;

        /// <summary>
        /// Provider calls allowed in flight at once, across every run in this
        /// process — not per job. Process-wide on purpose: the job runner no
        /// longer caps how many runs execute together, so a per-job limit would
        /// multiply by however many clients happened to press the button at the
        /// same moment and put the providers into rate limiting, which costs
        /// tokens without producing results.
        /// </summary>
        private const int DefaultMaxParallelBatches = 10;

        /// <summary>Hard ceiling on the configured value; see the note above.</summary>
        private const int MaxParallelBatchesCeiling = 64;

        /// <summary>
        /// Address lookups in flight at once, across every run in this process.
        ///
        /// Deliberately far below the model gate. A batch of contacts scored by
        /// a model is one slow call; an address lookup is one contact, and the
        /// stages in front of the AI search answer in a second or two. At ten
        /// in flight the cache and Prospeo stages alone would put roughly four
        /// hundred requests a minute through Prospeo, which rate limits at
        /// around a hundred and fifty. Four keeps it near a hundred and twenty.
        /// </summary>
        private const int DefaultMaxParallelLookups = 4;

        private const int MaxParallelLookupsCeiling = 32;

        /// <summary>
        /// How often a run touches its heartbeat while nothing has come back
        /// yet. A batch can now take its own timeout plus a retry before it
        /// reports, which is long enough for the reaper to decide the run was
        /// abandoned and requeue it underneath itself.
        /// </summary>
        private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);

        /// <summary>Pause before the single retry, and the longer one used when the provider said it was being throttled.</summary>
        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan ThrottledRetryDelay = TimeSpan.FromSeconds(10);

        /// <summary>
        /// How long a cached company classification is trusted. Companies get
        /// acquired and rebranded, so a stale row is re-researched rather than
        /// believed forever.
        /// </summary>
        private static readonly TimeSpan CompanyIntelligenceMaxAge = TimeSpan.FromDays(90);

        private readonly AppDbContext _context;
        private readonly ContactRepository _contactRepository;
        private readonly IAiModelSettingsService _aiModelSettings;
        private readonly IPromptSettingsService _promptSettings;
        private readonly IValidationSettingsService _validationSettings;

        /// <summary>
        /// Batches run their provider calls off this thread, and both pitch
        /// services hold the same scoped <see cref="AppDbContext"/> as this one
        /// — they read ModelRates on every call — so they cannot be shared
        /// across them. Each batch takes a scope of its own instead.
        /// </summary>
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly HttpClient _httpClient;
        private readonly IConfiguration _configuration;
        private readonly ValidationRunRegistry _runRegistry;

        /// <summary>
        /// This process's memory of what recent Insights batches searched
        /// for and were told. Nothing is written to the database.
        /// </summary>
        private readonly InsightsTraceBuffer _traces;
        private readonly ILogger<ContactValidationService> _logger;
        private readonly SupplierApiKeyService _supplierKeys;

        public ContactValidationService(
            AppDbContext context,
            ContactRepository contactRepository,
            IAiModelSettingsService aiModelSettings,
            IPromptSettingsService promptSettings,
            IValidationSettingsService validationSettings,
            IServiceScopeFactory scopeFactory,
            HttpClient httpClient,
            IConfiguration configuration,
            SupplierApiKeyService supplierKeys,
            ValidationRunRegistry runRegistry,
            InsightsTraceBuffer traces,
            ILogger<ContactValidationService> logger)
        {
            _context = context;
            _contactRepository = contactRepository;
            _aiModelSettings = aiModelSettings;
            _promptSettings = promptSettings;
            _validationSettings = validationSettings;
            _scopeFactory = scopeFactory;
            _httpClient = httpClient;
            _configuration = configuration;
            _runRegistry = runRegistry;
            _traces = traces;
            _logger = logger;
            _supplierKeys = supplierKeys;
        }

        /// <summary>
        /// Contacts per model request, as the admin page has it — read once
        /// per run rather than held, so moving the number takes effect on the
        /// next run without a redeploy or a restart.
        /// </summary>
        private Task<int> GetBatchSizeAsync(CancellationToken cancellationToken) =>
            _validationSettings.GetBatchSizeAsync(cancellationToken);

        /// <summary>
        /// What one server-side web search costs, in dollars. Not returned by
        /// the providers, so it has to be configured; without it a run's
        /// reported cost would only ever show the near-zero token half.
        /// </summary>

        private TimeSpan ModelCallTimeout
        {
            get
            {
                var seconds = _configuration.GetValue<int?>("Validation:ModelCallTimeoutSeconds");
                return seconds is > 0 ? TimeSpan.FromSeconds(seconds.Value) : DefaultModelCallTimeout;
            }
        }

        private TimeSpan StaleAfter
        {
            get
            {
                var minutes = _configuration.GetValue<int?>("Validation:StaleJobMinutes");
                return minutes is > 0 ? TimeSpan.FromMinutes(minutes.Value) : DefaultStaleAfter;
            }
        }

        private int MaxAttempts
        {
            get
            {
                var configured = _configuration.GetValue<int?>("Validation:MaxAttempts");
                return configured is > 0 ? configured.Value : DefaultMaxAttempts;
            }
        }

        private int MaxParallelBatches
        {
            get
            {
                var configured = _configuration.GetValue<int?>("Validation:MaxParallelBatches");

                return configured is > 0
                    ? Math.Min(configured.Value, MaxParallelBatchesCeiling)
                    : DefaultMaxParallelBatches;
            }
        }

        /// <summary>
        /// The process-wide limit on provider calls in flight.
        ///
        /// Created once and never resized. Handing out a second semaphore while
        /// the first still has permits out would let both run at full width at
        /// the same time, which is the one failure this is here to prevent — so
        /// a change to the setting takes effect on the next restart, exactly as
        /// the hard-coded limit it replaces did.
        /// </summary>
        private SemaphoreSlim ProviderGate
        {
            get
            {
                if (_providerGate != null)
                    return _providerGate;

                lock (ProviderGateLock)
                {
                    var width = MaxParallelBatches;
                    return _providerGate ??= new SemaphoreSlim(width, width);
                }
            }
        }

        private int MaxParallelLookups
        {
            get
            {
                var configured = _configuration.GetValue<int?>("Validation:MaxParallelLookups");

                return configured is > 0
                    ? Math.Min(configured.Value, MaxParallelLookupsCeiling)
                    : DefaultMaxParallelLookups;
            }
        }

        /// <summary>
        /// The process-wide limit on address lookups in flight. Separate from
        /// <see cref="ProviderGate"/> because the two are bound by different
        /// providers: one by model tokens, the other by Prospeo's request rate.
        /// Created once and never resized, for the reason given above.
        /// </summary>
        private SemaphoreSlim LookupGate
        {
            get
            {
                if (_lookupGate != null)
                    return _lookupGate;

                lock (LookupGateLock)
                {
                    var width = MaxParallelLookups;
                    return _lookupGate ??= new SemaphoreSlim(width, width);
                }
            }
        }

        private static readonly object ProviderGateLock = new();
        private static SemaphoreSlim? _providerGate;
        private static readonly object LookupGateLock = new();
        private static SemaphoreSlim? _lookupGate;

        // =================================================================
        // Queueing
        // =================================================================

        public async Task<ValidationJobDto> QueueAsync(RunValidationRequestDto request)
        {
            if (request == null || request.ClientId <= 0)
                throw new InvalidOperationException("A valid client is required.");

            if (!ValidationCheckTypes.IsKnown(request.CheckType))
                throw new InvalidOperationException($"'{request.CheckType}' is not a validation check.");

            var checkType = ValidationCheckTypes.Normalize(request.CheckType);

            // Only an email run follows a flow, and only one that would run:
            // a broken flow is refused here rather than failing every contact.
            var runFlow = checkType == ValidationCheckTypes.EmailVerification ? request.Flow : null;

            // The preset itself is the authority when the panel names it: its
            // saved flow (or its plain list) is what runs, whatever the panel
            // had cached. Only a system preset or one of this client's own.
            if (checkType == ValidationCheckTypes.EmailVerification && request.EmailPresetId is > 0)
            {
                var preset = await _context.email_enrichment_presets
                    .AsNoTracking()
                    .FirstOrDefaultAsync(p => p.Id == request.EmailPresetId &&
                                              (p.IsSystem || p.ClientId == request.ClientId));

                if (preset != null)
                {
                    runFlow = preset.Flow;
                    request.Stages = preset.Stages;
                }
            }

            if (runFlow != null)
            {
                var flowErrors = EmailEnrichmentFlows.Validate(runFlow);

                if (flowErrors.Count > 0)
                    throw new InvalidOperationException("This preset's flow cannot run, so nothing was charged: " + string.Join(" ", flowErrors));
            }

            var contactIds = (request.ContactIds ?? new List<int>())
                .Where(id => id > 0)
                .Distinct()
                .ToList();

            if (contactIds.Count == 0)
                throw new InvalidOperationException("Select at least one contact to validate.");

            // Only this client's contacts, whatever the caller sent.
            var ownedIds = await OwnedContactIdsAsync(request.ClientId, contactIds);

            if (ownedIds.Count == 0)
                throw new InvalidOperationException("None of the selected contacts belong to this client.");

            int? briefId = null;

            if (ValidationCheckTypes.RequiresBrief(checkType))
            {
                briefId = request.BriefId;

                if (briefId is null or <= 0)
                {
                    // Fall back to the client's default brief, so a run started
                    // from a context with no picker still has something to score
                    // against rather than failing at the model.
                    // The account's own default wins over the shared one,
                    // which stands in only for an account that has not chosen
                    // a default of its own.
                    briefId = await _context.contact_fit_briefs
                        .Where(b => b.ClientId == request.ClientId && b.IsDefault)
                        .Select(b => (int?)b.Id)
                        .FirstOrDefaultAsync()
                        ?? await _context.contact_fit_briefs
                            .Where(b => b.IsSystem && b.IsDefault)
                            .Select(b => (int?)b.Id)
                            .FirstOrDefaultAsync();
                }

                if (briefId is null)
                    throw new InvalidOperationException(
                        "Target Audience Match needs a targeting brief. Pick one under Manage briefs in the Validate panel, or save a default there.");

                var briefExists = await _context.contact_fit_briefs
                    .AnyAsync(b => b.Id == briefId &&
                                   (b.ClientId == request.ClientId || b.IsSystem));

                if (!briefExists)
                    throw new InvalidOperationException("That brief no longer exists.");
            }

            string? targetFieldsJson = null;
            string? instructions = null;

            if (ValidationCheckTypes.AcceptsFields(checkType))
            {
                // The integrity check narrows a subject it already has; the
                // enhancement check is given its subject here. The difference
                // shows up twice below: in what an empty pick means, and in
                // whether the account's own attributes are on offer at all.
                var narrowsTheRecord = checkType == ValidationCheckTypes.DataIntegrity;

                // Resolved here rather than at the model, for the same reason
                // the brief is: a run pointed at a column this client does not
                // have should be refused while someone is looking at the panel,
                // not discovered after it has spent their credits.
                //
                // Not loaded for the integrity check: it judges the standard
                // record, so a custom attribute is not something it can have
                // an opinion about, and a key naming one is dropped by Build
                // against this empty list.
                var customFields = narrowsTheRecord
                    ? new List<CrmCustomField>()
                    : await _context.crm_custom_fields
                        .AsNoTracking()
                        .Where(field => field.client_id == request.ClientId)
                        .ToListAsync();

                var fieldSet = EnhancementFieldSet.Build(request.Fields, customFields);

                if (fieldSet.IsEmpty && narrowsTheRecord)
                {
                    // Nothing ticked is not an empty question for this check -
                    // it is the whole record, which is exactly what the check
                    // looked at before it could be narrowed at all. Stored as
                    // the full list rather than as nothing, so the run says
                    // what it covered and a column added later cannot change
                    // the meaning of a run that has already happened.
                    fieldSet = EnhancementFieldSet.Build(
                        DataEnhancementFields.SystemFields.Select(field => field.Key),
                        null);
                }

                if (fieldSet.IsEmpty)
                {
                    throw new InvalidOperationException(
                        "Customisable Data Enhancement needs at least one column to work on. " +
                        "Pick the columns you want filled or checked.");
                }

                if (fieldSet.Count > MaxEnhancementFields)
                {
                    throw new InvalidOperationException(
                        $"That is {fieldSet.Count} columns. Run at most {MaxEnhancementFields} at a time - " +
                        "a longer list makes the model's answer less reliable for every column in it.");
                }

                targetFieldsJson = JsonConvert.SerializeObject(
                    fieldSet.Fields.Select(field => field.Key));

                // Not capped: the instruction is pasted into every batch's
                // prompt, so a long one costs more per run, but the user —
                // usually an admin editing a preset — decides how long it is.
                instructions = request.Instructions?.Trim();
            }

            string? modelName = null;

            if (ValidationCheckTypes.UsesModel(checkType))
            {
                // Fail here rather than at the model: an unconfigured prompt
                // would otherwise spend the client's credits producing nothing.
                var prompt = await _promptSettings.GetPromptAsync(checkType);

                if (string.IsNullOrWhiteSpace(prompt))
                {
                    var (label, _) = ValidationCheckTypes.Describe(checkType);
                    throw new InvalidOperationException(
                        $"The {label} instruction has not been configured yet. An admin can add it under Settings > Admin > Prompts.");
                }

                modelName = await _aiModelSettings.GetModelAsync(checkType);
            }

            // Email discovery is the one check that does not reserve anything
            // up front. It runs the extension's four-stage unlock, which
            // deducts one credit per contact itself and only once an address
            // has actually been produced - so reserving here as well would
            // charge for the same contact twice. All that is checked is that
            // there is credit to begin with, exactly as the unlock endpoint
            // does before it starts.
            var perContactCredit = checkType == ValidationCheckTypes.EmailVerification;

            var credits = perContactCredit ? 0 : CreditsFor(ownedIds.Count);

            if (perContactCredit)
            {
                if (!await _contactRepository.HasAvailableCreditAsync(request.ClientId))
                {
                    throw new InvalidOperationException(
                        "No credit is available. Email discovery costs one credit per contact.");
                }
            }
            else if (!await _contactRepository.CreditDeduction(request.ClientId, credits))
            {
                throw new InvalidOperationException(
                    $"This run needs {credits} credit{(credits == 1 ? "" : "s")} " +
                    $"for {ownedIds.Count} contact{(ownedIds.Count == 1 ? "" : "s")}, " +
                    "and the balance will not cover it.");
            }

            var job = new ContactValidationJob
            {
                ClientId = request.ClientId,
                CheckType = checkType,
                BriefId = briefId,
                TargetFieldsJson = targetFieldsJson,

                // Copied onto the run, not looked up from the preset later:
                // editing a preset must not change what a run already going is
                // doing, and the log has to say what a past run actually ran.
                // Left null for every other check, which has no stages.
                StagesJson = checkType == ValidationCheckTypes.EmailVerification
                    ? System.Text.Json.JsonSerializer.Serialize(
                        runFlow != null
                            ? EmailEnrichmentFlows.StageKeys(runFlow)
                            : EmailEnrichmentStages.Normalize(request.Stages))
                    : null,

                // A flow preset is copied whole, so the run follows the same
                // branches the editor drew even if the preset changes later.
                FlowJson = runFlow != null ? EmailEnrichmentFlows.Serialize(runFlow) : null,

                Instructions = instructions,
                // Only the enhancement check writes to columns the user picked,
                // so it is the only one with anything to preserve. Recorded as
                // true for the others so the column never reads as "this run
                // chose to discard originals" about a run that had none.
                PreserveOriginals =
                    !ValidationCheckTypes.RequiresFields(checkType) || request.PreserveOriginals,
                ModelName = modelName,
                Provider = ProviderFor(checkType, modelName),
                Status = ValidationJobStatuses.Queued,
                ContactCount = ownedIds.Count,
                CreditsCharged = credits,
                CreatedAt = DateTime.UtcNow,
                CreatedBy = request.RequestedBy
            };

            _context.contact_validation_jobs.Add(job);
            await _context.SaveChangesAsync();

            _context.contact_validation_job_items.AddRange(
                ownedIds.Select(id => new ContactValidationJobItem
                {
                    JobId = job.Id,
                    ContactId = id,
                    Status = ValidationItemStatuses.Pending
                }));

            await _context.SaveChangesAsync();

            return ToDto(job);
        }

        /// <summary>
        /// Prepares an Insights run: one topic researched for many contacts,
        /// saved into one custom attribute. It is a job like the checks, so it
        /// gets the same batching, progress, stop and refund.
        ///
        /// The job is inserted already claimed by this process, and the caller
        /// starts it. Left as "queued" it could be picked up by another server
        /// on the same database that runs a build without Insights, which
        /// would fail it. If this process dies the reaper requeues it as usual.
        /// </summary>
        public async Task<InsightsQueued> QueueInsightsAsync(
            InsightsRunRequest request,
            CancellationToken cancellationToken = default)
        {
            var contactIds = request.ContactIds.Where(id => id > 0).Distinct().ToList();

            if (contactIds.Count == 0)
                throw new InvalidOperationException("Select at least one contact.");

            if (string.IsNullOrWhiteSpace(request.UserInstructions))
                throw new InvalidOperationException("Add a research question.");

            var sinceDate = request.SinceDate?.Trim() ?? "";

            if (sinceDate.Length > 0)
            {
                if (InsightsResearchService.ParseSince(sinceDate) is not { } since)
                    throw new InvalidOperationException("Pick a valid date, month or year.");

                // A day's grace, because the user's today can be ahead of UTC's.
                if (since > DateTime.UtcNow.Date.AddDays(1))
                    throw new InvalidOperationException("The date cannot be in the future.");
            }

            if (!DataEnhancementFields.TryParseCustomKey(request.AnswerAttribute, out var fieldId))
                throw new InvalidOperationException("Choose the custom attribute to save the answer in.");

            var field = await _context.crm_custom_fields.AsNoTracking().FirstOrDefaultAsync(
                f => f.id == fieldId && f.client_id == request.ClientId, cancellationToken)
                ?? throw new InvalidOperationException("That answer attribute is not available in this account.");

            if (!InsightsResearchService.HoldsText(field.field_type))
                throw new InvalidOperationException(
                    $"'{field.field_name}' cannot hold a written answer. Choose a Text or Long Text attribute.");

            foreach (var key in new[] { PromptKeys.DeepSeekSearch, PromptKeys.Insight })
            {
                if (string.IsNullOrWhiteSpace(await _promptSettings.GetPromptAsync(key)))
                    throw new InvalidOperationException($"Save the {key} prompt in Admin > Prompts first.");
            }

            var ownedIds = await OwnedContactIdsAsync(request.ClientId, contactIds);

            if (ownedIds.Count == 0)
                throw new InvalidOperationException("None of the selected contacts belong to this client.");

            // Contacts that already have an answer are left out here, before
            // anything is charged or sent to a model.
            var toResearch = ownedIds;

            if (!request.UpdateExisting)
            {
                var answered = (await _context.contact_custom_field_values.AsNoTracking()
                        .Where(v => v.client_id == request.ClientId && v.field_id == fieldId &&
                                    v.value != null && v.value.Trim() != "" &&
                                    ownedIds.Contains(v.contact_id))
                        .Select(v => v.contact_id)
                        .ToListAsync(cancellationToken))
                    .ToHashSet();

                toResearch = ownedIds.Where(id => !answered.Contains(id)).ToList();
            }

            var skipped = ownedIds.Count - toResearch.Count;

            if (toResearch.Count == 0)
                return new InsightsQueued(null, skipped);

            var credits = CreditsFor(toResearch.Count);

            if (!await _contactRepository.CreditDeduction(request.ClientId, credits))
                throw new InvalidOperationException(
                    $"This run needs {credits} credit{(credits == 1 ? "" : "s")} " +
                    $"for {toResearch.Count} contact{(toResearch.Count == 1 ? "" : "s")}, " +
                    "and the balance will not cover it.");

            var now = DateTime.UtcNow;

            var job = new ContactValidationJob
            {
                ClientId = request.ClientId,
                CheckType = ValidationCheckTypes.Insights,
                TargetFieldsJson = JsonConvert.SerializeObject(new[] { DataEnhancementFields.CustomKey(fieldId) }),
                Instructions = request.UserInstructions.Trim(),
                StagesJson = InsightsStages(request.UpdateExisting, request.ResearchScope, sinceDate),

                // The search step is a search engine, not a model, so the only
                // model a run uses is the Qwen step that reads what it found.
                ModelName = InsightsAnalysisModel,
                Provider = "qwen",
                Status = ValidationJobStatuses.Running,
                StartedAt = now,
                HeartbeatAt = now,
                Owner = Truncate($"insights:{Environment.MachineName}", 100),
                Attempts = 1,
                ContactCount = toResearch.Count,
                CreditsCharged = credits,
                CreatedAt = now
            };

            _context.contact_validation_jobs.Add(job);
            await _context.SaveChangesAsync(CancellationToken.None);

            _context.contact_validation_job_items.AddRange(
                toResearch.Select(id => new ContactValidationJobItem
                {
                    JobId = job.Id,
                    ContactId = id,
                    Status = ValidationItemStatuses.Pending
                }));

            await _context.SaveChangesAsync(CancellationToken.None);

            return new InsightsQueued(ToDto(job), skipped);
        }

        /// <summary>
        /// In an Insights job's stages_json: replace answers that already
        /// exist. That column is otherwise only read for email runs.
        /// </summary>
        private const string InsightsUpdateExisting = "update_existing";

        /// <summary>
        /// In an Insights job's stages_json: research each contact separately
        /// rather than once per organisation. Absent means per organisation,
        /// which is the panel's default and the cheaper of the two.
        /// </summary>
        private const string InsightsPerContact = "scope:contact";

        /// <summary>
        /// In an Insights job's stages_json, followed by the date the user
        /// picked (<c>since:2026-03</c>): only use information from then on.
        /// </summary>
        private const string InsightsSincePrefix = "since:";

        /// <summary>
        /// The only model an Insights run uses: the step that reads what the
        /// search returned and writes the answer. Kept in step with
        /// InsightsResearchService's own analysis model, and stored on the job
        /// so the run log says what wrote the answers.
        /// </summary>
        private const string InsightsAnalysisModel = "qwen3.8-flash";

        /// <summary>
        /// The run's options as stages_json. Flags rather than a new column:
        /// the alternative is DDL on a live table for three small options.
        /// </summary>
        private static string? InsightsStages(bool updateExisting, string? researchScope, string sinceDate)
        {
            var stages = new List<string>();

            if (updateExisting) stages.Add(InsightsUpdateExisting);

            if (string.Equals(researchScope, "contact", StringComparison.OrdinalIgnoreCase))
                stages.Add(InsightsPerContact);

            if (sinceDate.Length > 0) stages.Add(InsightsSincePrefix + sinceDate);

            return stages.Count == 0 ? null : JsonConvert.SerializeObject(stages);
        }

        /// <summary>
        /// Reads one of those flags back. Tolerates the older
        /// <c>["update_existing"]</c> rows, which are the same shape.
        /// </summary>
        private static bool HasInsightsStage(string? stagesJson, string flag) =>
            ReadInsightsStages(stagesJson)
                .Any(stage => string.Equals(stage, flag, StringComparison.OrdinalIgnoreCase));

        /// <summary>The date the user picked for the run, or null when none was.</summary>
        private static DateTime? InsightsSince(string? stagesJson) =>
            InsightsResearchService.ParseSince(ReadInsightsStages(stagesJson)
                .FirstOrDefault(stage => stage?.StartsWith(InsightsSincePrefix, StringComparison.Ordinal) == true)?
                [InsightsSincePrefix.Length..]);

        private static string[] ReadInsightsStages(string? stagesJson)
        {
            if (string.IsNullOrWhiteSpace(stagesJson)) return Array.Empty<string>();

            try
            {
                return JsonConvert.DeserializeObject<string[]>(stagesJson) ?? Array.Empty<string>();
            }
            catch (JsonException)
            {
                return Array.Empty<string>();
            }
        }

        /// <summary>
        /// Most contacts in one Insights batch, whatever the configured batch
        /// size. Each one is open-ended research with a long written answer,
        /// so a batch of fifty would time out or have its reply cut off.
        /// </summary>
        private const int MaxInsightsBatchSize = 10;

        /// <summary>One credit per ten contacts, rounded up — ten or fewer still costs one.</summary>
        private static int CreditsFor(int contactCount) =>
            (int)Math.Ceiling(contactCount / (double)ContactsPerCredit);

        private static string ProviderFor(string checkType, string? modelName)
        {
            if (checkType == ValidationCheckTypes.EmailVerification)
                return "prospeo";

            if (LooksLikeDeepSeek(modelName)) return "deepseek";
            if (LooksLikeQwen(modelName)) return "qwen";

            return "openai";
        }

        private static bool LooksLikeDeepSeek(string? modelName) =>
            modelName?.StartsWith("deepseek", StringComparison.OrdinalIgnoreCase) == true;

        private static bool LooksLikeQwen(string? modelName) =>
            modelName?.StartsWith("qwen", StringComparison.OrdinalIgnoreCase) == true;

        private async Task<List<int>> OwnedContactIdsAsync(int clientId, List<int> contactIds)
        {
            var dataFileIds = await _context.data_files
                .AsNoTracking()
                .Where(df => df.client_id == clientId)
                .Select(df => df.id)
                .ToListAsync();

            if (dataFileIds.Count == 0)
                return new List<int>();

            return await _context.contacts
                .AsNoTracking()
                .Where(c => contactIds.Contains(c.id) &&
                            c.DataFileId.HasValue &&
                            dataFileIds.Contains(c.DataFileId.Value))
                .Select(c => c.id)
                .ToListAsync();
        }

        // =================================================================
        // Running
        // =================================================================

        /// <summary>
        /// The claim itself: one UPDATE, guarded by ROWLOCK/UPDLOCK so two
        /// runner instances racing this at once cannot both grab the same row,
        /// and READPAST so one racing the other simply skips what it can't
        /// lock instead of blocking on it. This is the statement that makes
        /// the job's status trustworthy — before this, "queued" in the
        /// database and "already being worked" in memory could both be true
        /// at once, which is what job 66 showed on the API response.
        /// </summary>
        public async Task<List<int>> ClaimQueuedJobsAsync(int maxJobs, string owner, CancellationToken cancellationToken = default)
        {
            if (maxJobs <= 0)
                return new List<int>();

            var now = DateTime.UtcNow;

            // UPDATE TOP (n) alone has no ORDER BY, so on its own it would
            // claim an arbitrary set rather than the oldest. The ordering and
            // the row locks both live in the inner subquery — READPAST there
            // means one runner instance racing another simply skips whatever
            // it cannot lock rather than blocking on it — and the outer UPDATE
            // joins onto exactly those ids to set the real columns.
            var claimed = await _context.Database.SqlQuery<int>($@"
                UPDATE t
                SET status = {ValidationJobStatuses.Running},
                    started_at = {now},
                    heartbeat_at = {now},
                    owner = {owner},
                    attempts = t.attempts + 1
                OUTPUT inserted.id
                FROM contact_validation_jobs AS t
                INNER JOIN (
                    SELECT TOP ({maxJobs}) id
                    FROM contact_validation_jobs WITH (READPAST, UPDLOCK, ROWLOCK)
                    WHERE status = {ValidationJobStatuses.Queued}
                    ORDER BY created_at
                ) AS next_jobs ON next_jobs.id = t.id
            ").ToListAsync(cancellationToken);

            return claimed;
        }

        /// <summary>
        /// Recovers runs whose process died without saying so. A job stays
        /// "running" but its heartbeat stops the moment the worker that owned
        /// it goes away — a deploy, an app-pool recycle, an unhandled crash —
        /// and nothing else ever notices, so the job sits there indefinitely,
        /// its reserved credits never refunded and its slot never freed.
        ///
        /// A job under <see cref="MaxAttempts"/> goes back to "queued" for
        /// another try. One at the limit is failed outright and refunded,
        /// rather than requeued forever.
        /// </summary>
        public async Task<int> ReapStaleJobsAsync(CancellationToken cancellationToken = default)
        {
            var cutoff = DateTime.UtcNow - StaleAfter;

            var stale = await _context.contact_validation_jobs
                .Where(j => (j.Status == ValidationJobStatuses.Running ||
                             j.Status == ValidationJobStatuses.Cancelling) &&
                            (j.HeartbeatAt ?? j.StartedAt ?? j.CreatedAt) < cutoff)
                .ToListAsync(cancellationToken);

            if (stale.Count == 0)
                return 0;

            foreach (var job in stale)
            {
                // A stop that the process died before honouring. Requeueing it
                // would restart a run somebody asked to end, so it is closed
                // instead — the stop stands, and the refund is the same one any
                // other ending gets.
                if (job.Status == ValidationJobStatuses.Cancelling)
                {
                    await FinishAsCancelledAsync(job, job.ElapsedMs);

                    _logger.LogWarning(
                        "Validation job {JobId} was stopped but went stale before it ended; closing it.",
                        job.Id);

                    continue;
                }

                if (job.Attempts >= MaxAttempts)
                {
                    job.Status = ValidationJobStatuses.Failed;
                    job.ErrorMessage =
                        $"Abandoned by the worker that was running it, and not recovered after {job.Attempts} attempt(s).";
                    job.CompletedAt = DateTime.UtcNow;

                    await RefundUnearnedCreditsAsync(job, cancellationToken);

                    _logger.LogWarning(
                        "Validation job {JobId} failed after {Attempts} stale attempts.",
                        job.Id, job.Attempts);
                }
                else
                {
                    // Back to the queue rather than resumed in place: the batch
                    // in flight when the process died is of unknown state, and
                    // ProcessJobAsync re-reads every item fresh on its next run
                    // rather than trusting what a dead worker left behind.
                    job.Status = ValidationJobStatuses.Queued;
                    job.StartedAt = null;
                    job.HeartbeatAt = null;
                    job.Owner = null;

                    _logger.LogWarning(
                        "Validation job {JobId} requeued after going stale (attempt {Attempts}).",
                        job.Id, job.Attempts);
                }
            }

            await _context.SaveChangesAsync(cancellationToken);
            return stale.Count;
        }

        public async Task ProcessJobAsync(int jobId, CancellationToken cancellationToken = default)
        {
            var job = await _context.contact_validation_jobs
                .FirstOrDefaultAsync(j => j.Id == jobId, cancellationToken);

            if (job == null)
                return;

            // A stop that arrived while this was still queued: never started,
            // so there is nothing to cancel and nothing to keep.
            if (job.Status == ValidationJobStatuses.Cancelling ||
                job.Status == ValidationJobStatuses.Cancelled)
            {
                await FinishAsCancelledAsync(job, 0);
                return;
            }

            var timer = Stopwatch.StartNew();

            // The run's own stop switch, linked to the host's so a shutdown
            // still stops it. Registered for the length of the run and removed
            // however it ends, so the stop endpoint can reach this run and
            // only this run.
            using var stopSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            using var registration = _runRegistry.Register(jobId, stopSource);

            cancellationToken = stopSource.Token;

            try
            {
                // Normally the runner has already flipped this to running as
                // part of claiming it; this only covers a direct call. Either
                // way the heartbeat starts here, and it is inside the try so a
                // failure to write it cannot strand the job the way it used to
                // — the reaper will find it and put it back.
                if (job.Status != ValidationJobStatuses.Running)
                {
                    job.Status = ValidationJobStatuses.Running;
                    job.StartedAt = DateTime.UtcNow;
                }

                job.HeartbeatAt = DateTime.UtcNow;
                await _context.SaveChangesAsync(cancellationToken);

                var items = await _context.contact_validation_job_items
                    .Where(i => i.JobId == jobId)
                    .ToListAsync(cancellationToken);

                var contactIds = items.Select(i => i.ContactId).ToList();

                var contacts = await _context.contacts
                    .AsNoTracking()
                    .Where(c => contactIds.Contains(c.id))
                    .ToListAsync(cancellationToken);

                if (job.CheckType == ValidationCheckTypes.EmailVerification)
                {
                    await RunEmailVerificationAsync(job, items, contacts, cancellationToken);
                }
                else if (job.CheckType == ValidationCheckTypes.Insights)
                {
                    await RunInsightsAsync(job, items, contacts, cancellationToken);
                }
                else
                {
                    await RunModelCheckAsync(job, items, contacts, cancellationToken);
                }

                job.FailedCount = items.Count(i => i.Status == ValidationItemStatuses.Failed);
                job.ProcessedCount = items.Count(i => i.Status == ValidationItemStatuses.Completed);

                job.Status = job.FailedCount == 0
                    ? ValidationJobStatuses.Completed
                    : job.ProcessedCount == 0
                        ? ValidationJobStatuses.Failed
                        : ValidationJobStatuses.Partial;

                // A run whose batches all failed threw nothing, so without this
                // the job carries no reason at all and the log can only say
                // "failed". The per-item errors hold the answer; lift the most
                // common one onto the job.
                if (job.FailedCount > 0 && string.IsNullOrWhiteSpace(job.ErrorMessage))
                {
                    job.ErrorMessage = MostCommonItemError(items);
                }
            }
            catch (Exception ex)
            {
                // A stop and a shutdown both arrive as a cancellation, and they
                // are not the same thing: one is a decision, the other is the
                // process going away under a run that should be picked up
                // again. The row says which — only a stop writes "cancelling"
                // to it — so it is read rather than guessed.
                var stopped = ex is OperationCanceledException &&
                              await StopWasRequestedAsync(jobId);

                if (stopped)
                {
                    job.ProcessedCount = await _context.contact_validation_job_items
                        .CountAsync(i => i.JobId == jobId &&
                                         i.Status == ValidationItemStatuses.Completed,
                                    CancellationToken.None);

                    job.Status = ValidationJobStatuses.Cancelled;
                    job.ErrorMessage = null;

                    _logger.LogInformation(
                        "Validation job {JobId} stopped after {Processed} contact(s).",
                        jobId, job.ProcessedCount);
                }
                else
                {
                    // A run that dies mid-way keeps whatever it wrote; the job
                    // records why the rest is missing rather than vanishing. The
                    // contacts it did get through still count, which is what the
                    // refund below is computed from.
                    job.Status = ValidationJobStatuses.Failed;
                    job.ErrorMessage = ex.Message;
                    _logger.LogError(ex, "Validation job {JobId} failed.", jobId);
                }
            }
            finally
            {
                timer.Stop();
                job.ElapsedMs = (int)timer.ElapsedMilliseconds;
                job.CompletedAt = DateTime.UtcNow;
                job.HeartbeatAt = DateTime.UtcNow;

                // In the finally so a crashed run refunds too. Charging for
                // fifty contacts after processing ten would be the worst
                // possible failure mode of a paid feature.
                await RefundUnearnedCreditsAsync(job, CancellationToken.None);

                try
                {
                    // Deliberately not the job's token. On shutdown that token
                    // is already cancelled, and passing it here is what left
                    // job 2 stuck at "running" for two days: the work had
                    // stopped but the row never said so.
                    await _context.SaveChangesAsync(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Could not save the final state of validation job {JobId}.", jobId);
                }
            }
        }

        /// <summary>
        /// Whether a stop has been asked for, read from the row rather than
        /// from the tracked copy: the stop endpoint writes it from a different
        /// context, so the instance this run holds still says "running".
        /// </summary>
        private async Task<bool> StopWasRequestedAsync(int jobId)
        {
            var status = await _context.contact_validation_jobs
                .AsNoTracking()
                .Where(j => j.Id == jobId)
                .Select(j => j.Status)
                .FirstOrDefaultAsync(CancellationToken.None);

            return status == ValidationJobStatuses.Cancelling ||
                   status == ValidationJobStatuses.Cancelled;
        }

        /// <summary>
        /// Closes a run that was stopped before it processed anything, and
        /// gives back everything reserved for it. Used for a stop that lands
        /// while the run is still queued, where there is no running pipeline to
        /// cancel and so no finally block to settle it.
        /// </summary>
        private async Task FinishAsCancelledAsync(ContactValidationJob job, int elapsedMs)
        {
            job.Status = ValidationJobStatuses.Cancelled;
            job.ErrorMessage = null;
            job.ElapsedMs = elapsedMs;
            job.CompletedAt = DateTime.UtcNow;
            job.HeartbeatAt = DateTime.UtcNow;

            await RefundUnearnedCreditsAsync(job, CancellationToken.None);
            await _context.SaveChangesAsync(CancellationToken.None);
        }

        /// <summary>
        /// Asks a run to stop, and settles it if it had not started.
        ///
        /// The row is marked first and the running pipeline cancelled second,
        /// so a run that is happening on another instance — or that this
        /// process is about to claim — still stops when it reads the row. What
        /// was scored before the stop is kept; the rest is refunded.
        /// </summary>
        public async Task<(bool Stopped, string Message)> RequestStopAsync(
            int jobId,
            int clientId,
            CancellationToken cancellationToken = default)
        {
            var job = await _context.contact_validation_jobs
                .FirstOrDefaultAsync(j => j.Id == jobId && j.ClientId == clientId, cancellationToken);

            if (job == null)
                return (false, "No such validation run.");

            if (job.Status == ValidationJobStatuses.Completed ||
                job.Status == ValidationJobStatuses.Partial ||
                job.Status == ValidationJobStatuses.Failed ||
                job.Status == ValidationJobStatuses.Cancelled)
            {
                return (false, "That run has already finished.");
            }

            // Already asked for. Cancelling again is harmless, but saying so
            // beats a second confirmation that looks like the first did nothing.
            if (job.Status == ValidationJobStatuses.Cancelling)
            {
                _runRegistry.TryCancel(jobId);
                return (true, "Already stopping.");
            }

            var neverStarted = job.Status == ValidationJobStatuses.Queued;

            if (neverStarted)
            {
                // Nothing has run, so there is nothing to wait for: close it
                // here rather than leaving a queued row for a worker to pick up
                // and immediately put down again.
                await FinishAsCancelledAsync(job, 0);
                _runRegistry.TryCancel(jobId);

                return (true, "The run was stopped before it started. Credits were refunded.");
            }

            job.Status = ValidationJobStatuses.Cancelling;
            await _context.SaveChangesAsync(cancellationToken);

            _runRegistry.TryCancel(jobId);

            return (true, "Stopping. Contacts already scored are kept.");
        }

        /// <summary>
        /// Returns whole credits the run did not earn. Charged per ten
        /// contacts, so a job that processed 48 of 50 still owes all five —
        /// only a shortfall that crosses a ten-contact boundary is refundable.
        /// </summary>
        private async Task RefundUnearnedCreditsAsync(
            ContactValidationJob job,
            CancellationToken cancellationToken)
        {
            // Nothing was reserved for the email check, so there is nothing to
            // give back: its credits are deducted one at a time as addresses
            // are found, and a contact that found none was never charged.
            if (job.CheckType == ValidationCheckTypes.EmailVerification)
                return;

            var earned = CreditsFor(job.ProcessedCount);

            if (earned >= job.CreditsCharged)
                return;

            var refund = job.CreditsCharged - earned;

            try
            {
                if (await _contactRepository.CreditRefund(job.ClientId, refund))
                {
                    job.CreditsCharged = earned;
                    return;
                }

                _logger.LogWarning(
                    "Validation job {JobId}: {Refund} credit(s) could not be refunded to client {ClientId}.",
                    job.Id, refund, job.ClientId);
            }
            catch (Exception ex)
            {
                // A refund that fails must not lose the job's results as well.
                _logger.LogError(
                    ex, "Validation job {JobId}: the credit refund failed.", job.Id);
            }
        }

        // -----------------------------------------------------------------
        // The three model-backed checks
        // -----------------------------------------------------------------

        private async Task RunModelCheckAsync(
            ContactValidationJob job,
            List<ContactValidationJobItem> items,
            List<Contact> contacts,
            CancellationToken cancellationToken)
        {
            var promptTemplate = await _promptSettings.GetPromptAsync(job.CheckType);

            if (string.IsNullOrWhiteSpace(promptTemplate))
            {
                job.ErrorMessage = "The instruction for this check is no longer configured.";
                items.ForEach(i =>
                {
                    i.Status = ValidationItemStatuses.Failed;
                    i.Error = job.ErrorMessage;
                });
                return;
            }

            var briefText = job.BriefId is int briefId
                ? await _context.contact_fit_briefs
                    .Where(b => b.Id == briefId)
                    .Select(b => b.BriefText)
                    .FirstOrDefaultAsync(cancellationToken) ?? ""
                : "";

            // Duplicates are found here rather than by the model: it is an exact
            // comparison over the whole selection, so it is both cheaper and more
            // reliable done in code, and the model gets told the answer.
            var duplicateFlags = job.CheckType == ValidationCheckTypes.DataIntegrity
                ? DescribeDuplicates(contacts)
                : "";

            // The columns this run was pointed at, the sentence the user added,
            // and what each contact already holds in those columns. Null for
            // the four checks whose subject is fixed.
            var enhancement = ValidationCheckTypes.AcceptsFields(job.CheckType)
                ? await LoadEnhancementContextAsync(job, contacts, cancellationToken)
                : null;

            if (enhancement != null && enhancement.Fields.IsEmpty)
            {
                // Every column the run named has been deleted since it was
                // queued. There is nothing left to ask for, and asking anyway
                // would spend the run's credits on an empty question.
                job.ErrorMessage =
                    "None of the columns this run was pointed at still exist, so there was nothing to fill.";

                items.ForEach(i =>
                {
                    i.Status = ValidationItemStatuses.Failed;
                    i.Error = job.ErrorMessage;
                });

                return;
            }

            var itemsByContact = items.ToDictionary(i => i.ContactId);

            var batchSize = await GetBatchSizeAsync(cancellationToken);

            // Whether an answer that did no searching at all has to be thrown
            // away. Narrower than UsesWebSearch, which only decides whether the
            // tool is offered at all: the enhancement check is given it and may
            // legitimately find it did not need it.
            var requiresSearchEvidence = ValidationCheckTypes.RequiresSearchEvidence(job.CheckType);

            // Loaded once for the whole run rather than once per batch. It has
            // to be: it is an EF read returning tracked entities, and the
            // batches no longer run on this thread. Loading it here is also
            // fewer queries and one shared row per employer, so two batches at
            // the same company can no longer each add one.
            var intelligence = job.CheckType == ValidationCheckTypes.ContactFit
                ? await LoadCompanyIntelligenceAsync(job.ClientId, contacts, cancellationToken)
                : new Dictionary<string, CompanyIntelligence>();

            // Every prompt is built here, before anything is dispatched, so the
            // parallel region below touches no tracked entity at all - only the
            // strings it is handed. The company notes are still narrowed to each
            // batch's own employers; describing all of them in every prompt
            // would grow the input with the size of the run.
            var work = contacts
                .Chunk(batchSize)
                .Select(batch => (
                    Batch: batch,
                    Prompt: BuildPrompt(
                        promptTemplate,
                        briefText,
                        duplicateFlags,
                        DescribeCompanyIntelligence(NarrowToBatch(intelligence, batch)),
                        enhancement == null
                            ? BuildContactsJson(batch)
                            : BuildEnhancementContactsJson(batch, enhancement),
                        enhancement)))
                .ToList();

            await RunBatchesAsync(
                job,
                items,
                work,
                (unit, token) => RunOneBatchAsync(
                    job, unit.Batch, unit.Prompt, requiresSearchEvidence, enhancement, token),
                outcome => ApplyBatchOutcomeAsync(
                    job, outcome, itemsByContact, intelligence, enhancement, cancellationToken),
                cancellationToken);
        }

        /// <summary>
        /// Runs a job's batches in parallel and applies their results one at a
        /// time. <paramref name="run"/> executes off the job's thread and must
        /// not touch its context; <paramref name="apply"/> executes on it.
        /// Shared by the model checks and Insights.
        /// </summary>
        private async Task RunBatchesAsync<TUnit, TOutcome>(
            ContactValidationJob job,
            List<ContactValidationJobItem> items,
            IReadOnlyList<TUnit> work,
            Func<TUnit, CancellationToken, Task<TOutcome>> run,
            Func<TOutcome, Task> apply,
            CancellationToken cancellationToken)
        {
            if (work.Count == 0)
                return;

            // Producer/consumer rather than a plain parallel loop over the
            // batches. Every database write in a run has to stay on this
            // thread: the job's DbContext is not thread-safe, and neither are
            // the job row and the item rows it is tracking. So the batches do
            // the provider work in parallel and hand back plain objects, and
            // the loop below is the only thing in the run that touches EF.
            var channel = Channel.CreateUnbounded<TOutcome>(
                new UnboundedChannelOptions { SingleReader = true });

            var producer = Task.Run(async () =>
            {
                try
                {
                    await Parallel.ForEachAsync(
                        work,
                        new ParallelOptions
                        {
                            // Bounded here as well as by the process-wide gate:
                            // without it a ten-thousand-contact run would queue
                            // a task per batch up front, all of them waiting on
                            // the same gate.
                            MaxDegreeOfParallelism = MaxParallelBatches,
                            CancellationToken = cancellationToken
                        },
                        async (unit, token) =>
                        {
                            await ProviderGate.WaitAsync(token);

                            try
                            {
                                var outcome = await run(unit, token);

                                // Never the batch's own token: a result that has
                                // already been paid for must reach the consumer
                                // even as the run is being cancelled.
                                await channel.Writer.WriteAsync(outcome, CancellationToken.None);
                            }
                            finally
                            {
                                ProviderGate.Release();
                            }
                        });
                }
                finally
                {
                    channel.Writer.Complete();
                }
            }, cancellationToken);

            var reader = channel.Reader;

            try
            {
                while (true)
                {
                    bool hasMore;

                    // The wait is bounded so a run whose batches are all still
                    // in flight keeps its heartbeat current. A batch can now
                    // take its own timeout and then a retry before it reports
                    // anything, and without this tick the reaper would call the
                    // run abandoned and requeue it underneath itself.
                    using (var idle = new CancellationTokenSource(HeartbeatInterval))
                    using (var linked = CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken, idle.Token))
                    {
                        try
                        {
                            hasMore = await reader.WaitToReadAsync(linked.Token);
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            job.HeartbeatAt = DateTime.UtcNow;
                            await _context.SaveChangesAsync(cancellationToken);
                            continue;
                        }
                    }

                    if (!hasMore)
                        break;

                    // Drained rather than taken one at a time: several batches
                    // finishing together become one save instead of several.
                    while (reader.TryRead(out var outcome))
                    {
                        await apply(outcome);
                    }

                    // Saved as results arrive, so a long run shows progress as
                    // it goes and a crash costs only what was still in flight.
                    job.ProcessedCount = items.Count(i => i.Status == ValidationItemStatuses.Completed);
                    job.HeartbeatAt = DateTime.UtcNow;
                    await _context.SaveChangesAsync(cancellationToken);
                }
            }
            catch
            {
                // The consumer left early, so the batches still in flight have
                // nobody reading for them. They are waited on before the
                // failure travels any further: ProcessJobAsync is about to
                // rewrite the job row those batches are still reading, and a
                // dropped producer task would take its own exception with it.
                await DrainAsync(producer);
                throw;
            }

            // Surfaces a cancellation, and anything RunOneBatchAsync could not
            // turn into an outcome, instead of leaving it on a dropped task.
            await producer;
        }

        /// <summary>
        /// Waits for a producer whose consumer has already failed. Its
        /// exception is deliberately dropped: the consumer's is the one that
        /// describes what went wrong, and this is only here so nothing is still
        /// running when the run is finalised.
        /// </summary>
        private static async Task DrainAsync(Task producer)
        {
            try
            {
                await producer;
            }
            catch
            {
                // Nothing to add; the caller is already rethrowing.
            }
        }

        /// <summary>
        /// The company notes belonging to one batch's employers.
        ///
        /// The cache is loaded for the whole run, but a prompt may only carry
        /// the companies its own contacts work for - otherwise every batch
        /// would restate every employer in the run and the input would grow
        /// with the square of the selection.
        /// </summary>
        private static Dictionary<string, CompanyIntelligence> NarrowToBatch(
            Dictionary<string, CompanyIntelligence> intelligence,
            IEnumerable<Contact> batch)
        {
            if (intelligence.Count == 0)
                return intelligence;

            var narrowed = new Dictionary<string, CompanyIntelligence>();

            foreach (var contact in batch)
            {
                var key = CompanyKeyFor(contact);

                if (key != null && intelligence.TryGetValue(key, out var row))
                    narrowed[key] = row;
            }

            return narrowed;
        }

        /// <summary>
        /// Folds one finished batch into the run. Called only from the run's
        /// own thread - everything it touches is tracked by the job's context.
        /// </summary>
        private async Task ApplyBatchOutcomeAsync(
            ContactValidationJob job,
            BatchOutcome outcome,
            IReadOnlyDictionary<int, ContactValidationJobItem> itemsByContact,
            Dictionary<string, CompanyIntelligence> intelligence,
            EnhancementContext? enhancement,
            CancellationToken cancellationToken)
        {
            // Counted before the branch: a batch that failed still spent what
            // it spent, and a retry is billed whether or not it helped.
            job.InputTokens += outcome.InputTokens;
            job.CachedTokens += outcome.CachedTokens;
            job.OutputTokens += outcome.OutputTokens;
            job.TotalTokens += outcome.InputTokens + outcome.OutputTokens;
            job.WebSearchCalls += outcome.WebSearchCalls;

            // Tokens only. Both providers bill server-side search as the extra
            // model tokens it consumes, and those tokens are already in the
            // usage figures above, so a per-call fee on top invents cost nobody
            // charged - a 53-search run reported $0.53 of fee against roughly
            // $0.34 of actual tokens, more than doubling the number every
            // pricing decision was being read from.
            job.CalculatedCost += outcome.TokenCost;

            if (outcome.SearchEvidence.Count > 0)
            {
                _logger.LogInformation(
                    "Validation job {JobId} batch searched: {Evidence}",
                    job.Id,
                    string.Join(" | ", outcome.SearchEvidence));
            }

            if (outcome.Error != null || outcome.Parsed == null)
            {
                MarkBatchFailed(
                    outcome.Contacts,
                    itemsByContact,
                    outcome.Error ?? "The model returned nothing.");

                return;
            }

            await ApplyResultsAsync(
                job, outcome.Contacts, itemsByContact, outcome.Parsed, intelligence,
                enhancement, cancellationToken);
        }

        /// <summary>
        /// One batch, end to end, with a single retry - and no access to the
        /// job's database context, because this does not run on the job's
        /// thread.
        ///
        /// Two provider calls is the ceiling, whatever went wrong. The old code
        /// could reach three on a search check by stacking its search retry on
        /// top of the call itself, and a run that keeps paying for the same
        /// unusable answer is worse than one that reports the failure. What is
        /// new is that an unreadable reply is retried at all: it used to kill
        /// its batch outright on the first attempt, which is how a run of
        /// thirty came back having done twenty-five.
        ///
        /// Nothing here throws except cancellation. A batch that cannot be
        /// rescued comes back as a failed outcome and the rest of the run
        /// carries on without it.
        /// </summary>
        private async Task<BatchOutcome> RunOneBatchAsync(
            ContactValidationJob job,
            Contact[] batch,
            string prompt,
            bool requiresSearchEvidence,
            EnhancementContext? enhancement,
            CancellationToken cancellationToken)
        {
            // Its own scope, and so its own DbContext: both pitch services read
            // ModelRates through the context they were constructed with, and
            // that is the run's own context for every batch unless this is here.
            using var scope = new ProviderScope(_scopeFactory);

            var usage = new UsageTotals();
            var attemptPrompt = prompt;
            AttemptResult result;

            for (var attempt = 1; ; attempt++)
            {
                result = await AttemptBatchAsync(
                    job, scope, batch, attemptPrompt, requiresSearchEvidence,
                    enhancement, usage, cancellationToken);

                if (result.Failure == null || attempt == 2)
                    break;

                _logger.LogWarning(
                    "Validation job {JobId}: a batch of {Count} contact(s) failed ({Reason}). Retrying once.",
                    job.Id, batch.Length, Truncate(result.Failure, 200));

                // A model that simply decided it already knew gets the
                // requirement spelled out on the way back in. Measured on
                // deepseek-v4-flash, an identical request searches on most runs
                // and occasionally does not, and a batch should not be lost to
                // that coin flip.
                attemptPrompt = result.RetryWithSearchReminder
                    ? prompt + SearchRequiredReminder
                    : prompt;

                await Task.Delay(result.RetryDelay, cancellationToken);
            }

            return new BatchOutcome
            {
                Contacts = batch,
                Parsed = result.Parsed,
                Error = result.Failure,
                SearchEvidence = result.Evidence,
                InputTokens = usage.InputTokens,
                CachedTokens = usage.CachedTokens,
                OutputTokens = usage.OutputTokens,
                WebSearchCalls = usage.WebSearchCalls,
                TokenCost = usage.TokenCost
            };
        }

        /// <summary>
        /// One provider call and everything that decides whether its answer is
        /// usable. Usage is added to <paramref name="usage"/> whether or not it
        /// was, because it was billed either way.
        /// </summary>
        private async Task<AttemptResult> AttemptBatchAsync(
            ContactValidationJob job,
            ProviderScope scope,
            Contact[] batch,
            string prompt,
            bool requiresSearchEvidence,
            EnhancementContext? enhancement,
            UsageTotals usage,
            CancellationToken cancellationToken)
        {
            ModelCallResult call;

            // Bounded independently of HttpClient's own (much longer) timeout: a
            // batch that hangs this long would otherwise hold a permit on the
            // provider gate and keep every other run's batches waiting behind it.
            using var batchTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            batchTimeout.CancelAfter(ModelCallTimeout);

            try
            {
                call = await CallModelAsync(job, scope, prompt, batch.Length, batchTimeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return AttemptResult.Failed(
                    $"The model call timed out after {ModelCallTimeout.TotalSeconds:0}s.");
            }
            catch (Exception ex)
            {
                return AttemptResult.Failed("The model call failed: " + ex.Message);
            }

            usage.Add(call);

            if (!call.IsSuccess)
                return AttemptResult.Failed(call.Error ?? "The model returned nothing.");

            // A research check that did not search answered from training data,
            // and it does so over HTTP 200 with well-formed JSON - there is
            // nothing further downstream that can tell the difference. Fail it
            // here instead of writing a verdict that looks identical to a
            // verified one.
            //
            // This is the guard that matters when a model alias changes under
            // us: DeepSeek's compatibility table lists web_search among built-in
            // tools it ignores, and deepseek-v4-pro is routed to V4.1-Flash
            // after 2026-09-14. Whichever way that lands, it surfaces here as a
            // failed batch rather than as silently invented verification.
            if (requiresSearchEvidence && call.WebSearchCalls == 0)
            {
                var returned = call.OutputItemTypes.Count > 0
                    ? string.Join(", ", call.OutputItemTypes)
                    : "nothing";

                // "asked to use it", not "with tool_choice forcing it": that was
                // only ever true of the OpenAI path. Qwen accepts tool_choice
                // and ignores it for built-in tools, so on that provider the old
                // wording sent the reader looking for a broken parameter when
                // the model had simply declined.
                return AttemptResult.Failed(
                    $"The model answered without searching the web, so the result is not " +
                    $"verified evidence. Model '{job.ModelName}' was sent the web_search tool " +
                    $"and asked to use it, and returned no search items. " +
                    $"The response contained: {returned}.",
                    retryWithSearchReminder: true);
            }

            var parsed = ParseResults(call.Content, job.CheckType, enhancement?.Fields);

            if (parsed.Count == 0)
            {
                // Logged with the reply itself: an unreadable answer is the one
                // failure whose cause is never in the message, and a truncated
                // array and a model that answered in prose look identical from
                // the outside.
                _logger.LogWarning(
                    "Validation job {JobId} ({CheckType}): a batch of {Count} contact(s) " +
                    "returned no readable JSON. Reply begins: {Sample}",
                    job.Id, job.CheckType, batch.Length, Truncate(call.Content, 1500));

                return AttemptResult.Failed("The model's reply could not be read as JSON results.");
            }

            // A batch that carries no corrections is indistinguishable
            // downstream from a batch with nothing to correct: both store null.
            // That makes the two failures that matter look identical - a model
            // that never emitted the key, and a parser that rejected every item
            // it did. Logging the reply on that path is what tells them apart,
            // and it costs one line on a batch that had nothing to say anyway.
            if (parsed.Values.All(r => (r.Suggestions?.Count ?? 0) == 0))
            {
                _logger.LogWarning(
                    "Validation job {JobId} ({CheckType}): a batch of {Count} contact(s) " +
                    "returned no usable corrections. Reply begins: {Sample}",
                    job.Id, job.CheckType, batch.Length, Truncate(call.Content, 1500));
            }

            return new AttemptResult { Parsed = parsed, Evidence = call.SearchEvidence };
        }

        /// <summary>
        /// The error that stopped the most contacts, so a job that failed the
        /// same way fifty times reports that reason once.
        /// </summary>
        private static string? MostCommonItemError(IEnumerable<ContactValidationJobItem> items)
        {
            var error = items
                .Where(i => i.Status == ValidationItemStatuses.Failed &&
                            !string.IsNullOrWhiteSpace(i.Error))
                .GroupBy(i => i.Error!)
                .OrderByDescending(g => g.Count())
                .Select(g => g.Key)
                .FirstOrDefault();

            return error == null ? null : Truncate(error, 500);
        }

        private static void MarkBatchFailed(
            IEnumerable<Contact> batch,
            IReadOnlyDictionary<int, ContactValidationJobItem> itemsByContact,
            string error)
        {
            foreach (var contact in batch)
            {
                if (!itemsByContact.TryGetValue(contact.id, out var item)) continue;

                item.Status = ValidationItemStatuses.Failed;
                item.Error = error;
            }
        }

        private static string BuildPrompt(
            string template,
            string brief,
            string duplicateFlags,
            string companyIntelligence,
            string contactsJson,
            EnhancementContext? enhancement = null) =>
            WithScopeSections(template, enhancement)
                .Replace("{brief}", string.IsNullOrWhiteSpace(brief) ? "(no brief supplied)" : brief)
                .Replace("{duplicate_flags}",
                    string.IsNullOrWhiteSpace(duplicateFlags)
                        ? "No duplicates were detected in this batch."
                        : duplicateFlags)
                .Replace("{company_intelligence}",
                    string.IsNullOrWhiteSpace(companyIntelligence)
                        ? "(nothing established yet — research as needed)"
                        : companyIntelligence)
                .Replace("{target_fields}", DescribeTargetFields(enhancement?.Fields))
                // The user's sentence goes in last and goes in verbatim. It is
                // the one part of the prompt they wrote, and the placeholder
                // sits inside whatever framing the saved instruction puts
                // around it - so it can add to the rules above it, but it is
                // never spliced in where those rules are being stated.
                .Replace("{user_instructions}",
                    string.IsNullOrWhiteSpace(enhancement?.Instructions)
                        ? "(no extra instruction - follow the rules above as they stand)"
                        : enhancement!.Instructions)
                .Replace("{contacts_json}", contactsJson);

        /// <summary>
        /// Makes sure a prompt about to be handed a column list and a user
        /// instruction has somewhere to put them.
        ///
        /// The enhancement prompt was written around both placeholders. The
        /// integrity prompt was not: it predates being pointed at columns at
        /// all, and it is an admin-edited row in the database rather than a
        /// string in this file, so it cannot be fixed from here. Appending the
        /// sections is the difference between a user's pick reaching the model
        /// and being dropped on the floor - and an admin who later writes
        /// {target_fields} into the prompt itself gets their placement instead
        /// of this one, because nothing is appended once it is there.
        /// </summary>
        private static string WithScopeSections(string template, EnhancementContext? enhancement)
        {
            if (enhancement == null) return template;

            var text = template ?? "";

            if (!text.Contains("{target_fields}", StringComparison.Ordinal))
            {
                text += "\n\nCOLUMNS TO CHECK\n" +
                        "Judge only the columns listed here, and return a suggestion for none but these. " +
                        "Read the rest of the record for context where it helps - a column that is not " +
                        "listed may be evidence, but it is never the subject.\n" +
                        "{target_fields}";
            }

            if (!text.Contains("{user_instructions}", StringComparison.Ordinal))
            {
                text += "\n\nEXTRA INSTRUCTION FROM THE USER\n{user_instructions}";
            }

            return text;
        }

        /// <summary>
        /// The columns this run was pointed at, one per line, as the prompt
        /// asks for them.
        ///
        /// The key is given alongside the label because the key is what has to
        /// come back: a suggestion is matched to a column by it, and a reply
        /// that names columns only by their on-screen labels is one rename away
        /// from matching nothing. A custom attribute carries its type and, for
        /// a dropdown, the values the column can actually hold - a model told
        /// to fill "Tier" with its best guess will happily answer "Mid-market"
        /// into a column whose only options are A, B and C.
        /// </summary>
        private static string DescribeTargetFields(EnhancementFieldSet? fields)
        {
            if (fields == null || fields.IsEmpty)
                return "(no columns were requested)";

            var lines = fields.Fields.Select(field =>
            {
                var line = $"- {field.Key} ({field.Label})";

                if (!string.IsNullOrWhiteSpace(field.Description))
                    line += $": {field.Description}";

                if (field.IsCustom)
                {
                    line += field.Options.Count > 0
                        ? $" [custom attribute; answer with one of: {string.Join(", ", field.Options)}]"
                        : $" [custom attribute; type: {field.FieldType ?? "text"}]";
                }

                return line;
            });

            return string.Join("\n", lines);
        }

        /// <summary>
        /// The contact fields the checks judge, and nothing else.
        ///
        /// Deliberately compact: short keys, no nulls, and no field the model
        /// is not being asked about. The output is asked to carry only the ID,
        /// a score and comments for the same reason — we already hold the names
        /// and addresses, so paying tokens to have them read back is waste.
        /// </summary>
        private static string BuildContactsJson(IEnumerable<Contact> contacts) =>
            JsonConvert.SerializeObject(
                contacts.Select(ContactContextRow), Formatting.None);

        /// <summary>
        /// Who this contact is, as every check is told it. Empty fields are
        /// left out rather than sent as nulls: the checks reading this are
        /// judging what is here, and a row of nulls costs tokens to say
        /// nothing.
        /// </summary>
        private static Dictionary<string, object?> ContactContextRow(Contact c)
        {
            var row = new Dictionary<string, object?>
            {
                ["id"] = c.id.ToString()
            };

            void Add(string key, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value))
                    row[key] = value.Trim();
            }

            Add("name", c.full_name ?? $"{c.first_name} {c.last_name}".Trim());
            Add("title", c.job_title);
            Add("company", c.company_name);
            Add("website", c.website);
            Add("email", c.email);
            Add("linkedin", c.linkedin_url);
            Add("location", c.country_or_address);

            return row;
        }

        // -----------------------------------------------------------------
        // Customisable data enhancement
        // -----------------------------------------------------------------

        /// <summary>
        /// Everything an enhancement run needs that the other checks do not:
        /// which columns it was pointed at, what the user asked for in their
        /// own words, and what those columns already hold.
        ///
        /// Built once per run and then read from several threads at once, so
        /// nothing in it is mutable and nothing in it is a tracked entity. The
        /// custom attribute values in particular have to be lifted out of EF
        /// here - reading them inside a batch would put the run's DbContext on
        /// a parallel thread, which is the one thing this service's whole
        /// producer/consumer shape exists to prevent.
        /// </summary>
        private sealed class EnhancementContext
        {
            public EnhancementFieldSet Fields { get; init; } =
                EnhancementFieldSet.Build(null, null);

            public string Instructions { get; init; } = "";

            /// <summary>contact id -> custom attribute key -> current value.</summary>
            public IReadOnlyDictionary<int, Dictionary<string, string?>> CustomValues { get; init; } =
                new Dictionary<int, Dictionary<string, string?>>();

            /// <summary>
            /// What this contact holds in one of the run's columns today,
            /// wherever that column actually lives.
            /// </summary>
            public string? Current(Contact contact, string key)
            {
                if (DataEnhancementFields.TryParseCustomKey(key, out _))
                {
                    return CustomValues.TryGetValue(contact.id, out var values) &&
                           values.TryGetValue(key, out var value)
                        ? value
                        : null;
                }

                return DataEnhancementFields.ReadSystem(contact, key);
            }
        }

        /// <summary>
        /// The columns a run was pointed at, off the job row. A malformed blob
        /// yields none, which the caller reports as "nothing left to fill"
        /// rather than running an unbounded question.
        /// </summary>
        private static List<string> ReadTargetFields(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new List<string>();

            try
            {
                return JsonConvert.DeserializeObject<List<string>>(json) ?? new List<string>();
            }
            catch (JsonException)
            {
                return new List<string>();
            }
        }

        private async Task RunInsightsAsync(
            ContactValidationJob job,
            List<ContactValidationJobItem> items,
            List<Contact> contacts,
            CancellationToken cancellationToken)
        {
            var customFieldIds = await _context.crm_custom_fields.AsNoTracking()
                .Where(field => field.client_id == job.ClientId)
                .OrderBy(field => field.sort_order)
                .Select(field => field.id)
                .ToListAsync(cancellationToken);

            // Every column the client has, rather than a selection: the more
            // the model knows about who this is, the less it has to guess
            // which company or person a search result is about.
            var context = await LoadEnhancementContextAsync(new ContactValidationJob
            {
                ClientId = job.ClientId,
                TargetFieldsJson = JsonConvert.SerializeObject(
                    DataEnhancementFields.SystemFields.Select(field => field.Key)
                        .Concat(customFieldIds.Select(DataEnhancementFields.CustomKey)))
            }, contacts, cancellationToken);

            var answerKey = ReadTargetFields(job.TargetFieldsJson).FirstOrDefault() ?? "";
            var answerField = context.Fields.Get(answerKey);

            if (answerField is null)
            {
                items.ForEach(item =>
                {
                    item.Status = ValidationItemStatuses.Failed;
                    item.Error = "The answer attribute was deleted before the run started.";
                });
                return;
            }

            var updateExisting = HasInsightsStage(job.StagesJson, InsightsUpdateExisting);
            var perContact = HasInsightsStage(job.StagesJson, InsightsPerContact);
            var since = InsightsSince(job.StagesJson);
            var itemsByContact = items.ToDictionary(item => item.ContactId);
            var batchSize = Math.Min(MaxInsightsBatchSize, await GetBatchSizeAsync(cancellationToken));

            // A run picked up again after a restart carries on with what is
            // left: the finished contacts are saved and paid for.
            // Ordered by company so colleagues share a batch, and with it the
            // research into their employer.
            var work = contacts
                .Where(contact => itemsByContact[contact.id].Status != ValidationItemStatuses.Completed)
                .OrderBy(contact => contact.company_name, StringComparer.OrdinalIgnoreCase)
                .Chunk(batchSize)
                .Select(batch => (
                    Batch: batch,
                    ContactsJson: BuildInsightsContactsJson(batch, context, answerKey),
                    Subjects: BuildInsightSubjects(batch, perContact)))
                .ToList();

            // Numbers the trace rows. Only ever touched from the results
            // handler, which RunBatchesAsync runs one at a time, so it does
            // not need to be interlocked.
            var traceIndex = 0;

            await RunBatchesAsync(
                job,
                items,
                work,
                async (unit, token) =>
                {
                    InsightsResearchService.BatchResult result;

                    try
                    {
                        using var scope = _scopeFactory.CreateScope();
                        var research = scope.ServiceProvider.GetRequiredService<InsightsResearchService>();

                        result = await research.ResearchAsync(
                            answerField,
                            unit.ContactsJson,
                            unit.Subjects,
                            job.Instructions,
                            since,
                            token);
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        // One batch's bad luck must not end the whole run.
                        result = new InsightsResearchService.BatchResult { Error = ex.Message };
                    }

                    return (unit.Batch, Result: result);
                },
                async outcome =>
                {
                    var (batch, result) = outcome;

                    // Counted even for a failed batch: it was billed.
                    job.InputTokens += result.InputTokens;
                    job.CachedTokens += result.CachedTokens;
                    job.OutputTokens += result.OutputTokens;
                    job.TotalTokens += result.InputTokens + result.OutputTokens;
                    job.WebSearchCalls += result.WebSearchCalls;
                    job.CalculatedCost += result.Cost;

                    // What this batch searched for and what came back, before
                    // anything is decided about it. Written for a failed batch
                    // too, since that is the one somebody will come looking
                    // for.
                    _traces.Add(job.Id, job.ClientId, new InsightsTraceBuffer.Batch
                    {
                        BatchIndex = ++traceIndex,
                        CreatedAt = DateTime.UtcNow,
                        ContactIds = batch.Select(c => c.id).ToList(),
                        SearchesJson = result.SearchesJson,
                        AnalysisText = result.AnalysisText,

                        // Null on a batch that went well, which is most of
                        // them, and Truncate does not take a null.
                        Error = (result.Error ?? result.Warning) is { } note
                            ? Truncate(note, 1000)
                            : null
                    });

                    if (result.Error != null)
                    {
                        _logger.LogWarning("Insights job {JobId}: a batch of {Count} contact(s) failed ({Reason}).",
                            job.Id, batch.Length, Truncate(result.Error, 300));
                        MarkBatchFailed(batch, itemsByContact, result.Error);
                        return;
                    }

                    // One subject's search failed while others worked. The batch
                    // goes on with less evidence than it should have, so the
                    // reason belongs in the log even though nothing failed.
                    if (result.Warning != null)
                    {
                        _logger.LogWarning("Insights job {JobId}: a search did not run ({Reason}).",
                            job.Id, Truncate(result.Warning, 300));
                    }

                    foreach (var contact in batch)
                    {
                        var item = itemsByContact[contact.id];
                        var answered = result.Answers.ContainsKey(contact.id);

                        item.Status = answered ? ValidationItemStatuses.Completed : ValidationItemStatuses.Failed;
                        item.Error = answered ? null : "The AI left this contact out of its reply.";
                    }

                    // Not the run's token: this research is already paid for,
                    // so a stop arriving now must not throw it away.
                    await InsightsResearchService.SaveAnswersAsync(
                        _context, job.ClientId, answerField, result.Answers, updateExisting);
                },
                cancellationToken);
        }

        /// <summary>
        /// What this batch will actually search for.
        ///
        /// Per organisation (the default) the batch is grouped by company, so
        /// ten colleagues cost one search between them rather than ten. Per
        /// contact, each person is searched for by name. Contacts with no
        /// company fall back to being their own subject either way — grouping
        /// them all under "no company" would search for one of them and hand
        /// the findings to strangers.
        /// </summary>
        private static List<InsightsResearchService.InsightSubject> BuildInsightSubjects(
            IReadOnlyList<Contact> batch, bool perContact)
        {
            static InsightsResearchService.InsightSubject ForContact(Contact c) =>
                new(
                    ContactIds: new[] { c.id },
                    Company: Clean(c.company_name),
                    Website: Clean(c.website),
                    Name: Clean(c.full_name) ?? Clean($"{c.first_name} {c.last_name}"),
                    Title: Clean(c.job_title),
                    Location: Clean(c.country_or_address),
                    Linkedin: Clean(c.linkedin_url));

            if (perContact)
                return batch.Select(ForContact).ToList();

            var subjects = new List<InsightsResearchService.InsightSubject>();

            foreach (var group in batch
                .Where(c => Clean(c.company_name) is not null)
                .GroupBy(c => Clean(c.company_name)!, StringComparer.OrdinalIgnoreCase))
            {
                // The website comes from whichever colleague has one: it is the
                // company's, so any of them will do, and site: is worth having.
                var withSite = group.FirstOrDefault(c => Clean(c.website) is not null);

                subjects.Add(new InsightsResearchService.InsightSubject(
                    ContactIds: group.Select(c => c.id).ToList(),
                    Company: group.Key,
                    Website: withSite is null ? null : Clean(withSite.website),
                    Name: null,
                    Title: null,
                    Location: Clean(group.FirstOrDefault(c => Clean(c.country_or_address) is not null)?.country_or_address),
                    Linkedin: null));
            }

            subjects.AddRange(batch
                .Where(c => Clean(c.company_name) is null)
                .Select(ForContact));

            return subjects;
        }

        private static string? Clean(string? value) =>
            string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        /// <summary>
        /// The contacts as an Insights run sees them: who each one is, what the
        /// answer attribute holds now ("current"), and every other filled-in
        /// column by its on-screen name ("record"). Empty columns are left out
        /// of the record, since they tell the model nothing.
        /// </summary>
        private static string BuildInsightsContactsJson(
            IEnumerable<Contact> contacts,
            EnhancementContext context,
            string answerKey)
        {
            var rows = contacts.Select(contact =>
            {
                var row = ContactContextRow(contact);
                var record = new Dictionary<string, string>();

                void Add(string label, string? value)
                {
                    if (!string.IsNullOrWhiteSpace(value))
                        record[label] = value.Trim();
                }

                foreach (var field in context.Fields.Fields)
                {
                    if (field.Key != answerKey)
                        Add(field.Label, context.Current(contact, field.Key));
                }

                Add("LinkedIn information", contact.linkedIninformation);
                Add("Earlier web research", contact.web_search_data);

                var current = context.Current(contact, answerKey)?.Trim();

                row["current"] = new Dictionary<string, string?>
                {
                    [answerKey] = string.IsNullOrWhiteSpace(current) ? null : current
                };
                row["record"] = record;

                return row;
            });

            return JsonConvert.SerializeObject(rows, Formatting.None);
        }

        private async Task<EnhancementContext> LoadEnhancementContextAsync(
            ContactValidationJob job,
            List<Contact> contacts,
            CancellationToken cancellationToken)
        {
            var keys = ReadTargetFields(job.TargetFieldsJson);

            var customFieldIds = new List<int>();

            foreach (var key in keys)
            {
                if (DataEnhancementFields.TryParseCustomKey(key, out var id))
                    customFieldIds.Add(id);
            }

            // Scoped to the client: a job row naming attribute 17 must not be
            // able to reach another client's attribute 17, however it got
            // there.
            var customFields = customFieldIds.Count == 0
                ? new List<CrmCustomField>()
                : await _context.crm_custom_fields
                    .AsNoTracking()
                    .Where(field => field.client_id == job.ClientId &&
                                    customFieldIds.Contains(field.id))
                    .ToListAsync(cancellationToken);

            var values = new Dictionary<int, Dictionary<string, string?>>();

            if (customFields.Count > 0)
            {
                var contactIds = contacts.Select(contact => contact.id).ToList();
                var liveIds = customFields.Select(field => field.id).ToList();

                var rows = await _context.contact_custom_field_values
                    .AsNoTracking()
                    .Where(value => value.client_id == job.ClientId &&
                                    contactIds.Contains(value.contact_id) &&
                                    liveIds.Contains(value.field_id))
                    .Select(value => new { value.contact_id, value.field_id, value.value })
                    .ToListAsync(cancellationToken);

                foreach (var row in rows)
                {
                    if (!values.TryGetValue(row.contact_id, out var map))
                    {
                        map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                        values[row.contact_id] = map;
                    }

                    map[DataEnhancementFields.CustomKey(row.field_id)] = row.value;
                }
            }

            return new EnhancementContext
            {
                Fields = EnhancementFieldSet.Build(keys, customFields),
                Instructions = job.Instructions?.Trim() ?? "",
                CustomValues = values
            };
        }

        /// <summary>
        /// The batch as the enhancement check sees it: who each contact is,
        /// then what it currently holds in each requested column.
        ///
        /// The requested columns are listed separately from the identity even
        /// where the two overlap, and a column with nothing in it is sent as an
        /// explicit null rather than being left out. Both are deliberate. The
        /// identity block is what the model researches *from*; the "current"
        /// block is what it is being asked *about*, and the difference between
        /// "this column is empty" and "this column was not mentioned" is the
        /// whole distinction between filling a gap and inventing a correction.
        /// </summary>
        private static string BuildEnhancementContactsJson(
            IEnumerable<Contact> contacts,
            EnhancementContext enhancement)
        {
            var keys = enhancement.Fields.Fields.Select(field => field.Key).ToList();

            var rows = contacts.Select(contact =>
            {
                var row = ContactContextRow(contact);

                var current = new Dictionary<string, string?>();

                foreach (var key in keys)
                {
                    var value = enhancement.Current(contact, key)?.Trim();
                    current[key] = string.IsNullOrWhiteSpace(value) ? null : value;
                }

                row["current"] = current;

                return row;
            });

            return JsonConvert.SerializeObject(rows, Formatting.None);
        }

        // -----------------------------------------------------------------
        // Duplicates
        // -----------------------------------------------------------------

        /// <summary>
        /// Finds duplicates across the whole selection and describes them for
        /// the prompt.
        ///
        /// Three signals, in the order the spec lists them: the same address,
        /// the same LinkedIn profile, and the same person at the same company
        /// under a slightly different name. All are exact comparisons over
        /// normalised values, which is something code does better and cheaper
        /// than a model — and unlike a model, it sees the entire selection
        /// rather than one batch.
        /// </summary>
        private static string DescribeDuplicates(List<Contact> contacts)
        {
            var lines = new List<string>();

            void Report(string signal, IEnumerable<IGrouping<string, Contact>> groups)
            {
                foreach (var group in groups.Where(g => g.Count() > 1))
                {
                    var ids = string.Join(", ", group.Select(c => c.id).OrderBy(id => id));
                    lines.Add($"- IDs {ids} share the same {signal} ({group.Key}).");
                }
            }

            Report("email address", contacts
                .Where(c => !string.IsNullOrWhiteSpace(c.email))
                .GroupBy(c => c.email!.Trim().ToLowerInvariant()));

            Report("LinkedIn URL", contacts
                .Where(c => !string.IsNullOrWhiteSpace(c.linkedin_url))
                .GroupBy(c => NormaliseLinkedInUrl(c.linkedin_url!)));

            Report("name at the same company", contacts
                .Where(c => !string.IsNullOrWhiteSpace(c.full_name) &&
                            !string.IsNullOrWhiteSpace(c.company_name))
                .GroupBy(c => NormaliseText(c.full_name!) + " @ " + NormaliseText(c.company_name!)));

            return lines.Count == 0
                ? ""
                : "The following duplicates were detected in this selection:\n" +
                  string.Join("\n", lines.Distinct());
        }

        /// <summary>
        /// Reduces a LinkedIn URL to the profile slug, so the same person is
        /// one value whether the row stored a country subdomain, a trailing
        /// slash or a tracking query string.
        /// </summary>
        private static string NormaliseLinkedInUrl(string url)
        {
            var text = url.Trim().ToLowerInvariant();

            var scheme = text.IndexOf("//", StringComparison.Ordinal);
            if (scheme >= 0) text = text[(scheme + 2)..];

            var query = text.IndexOf('?');
            if (query >= 0) text = text[..query];

            var slug = text.LastIndexOf("/in/", StringComparison.Ordinal);
            if (slug >= 0) text = text[(slug + 4)..];

            return text.Trim('/');
        }

        private static string NormaliseText(string value) =>
            new string(value.Trim().ToLowerInvariant()
                .Where(ch => char.IsLetterOrDigit(ch) || char.IsWhiteSpace(ch))
                .ToArray())
            .Replace("  ", " ")
            .Trim();

        // -----------------------------------------------------------------
        // Company intelligence
        // -----------------------------------------------------------------

        /// <summary>
        /// Rows already held for the companies in this batch, keyed by the
        /// same value <see cref="CompanyKeyFor"/> produces so a lookup and a
        /// write always agree.
        ///
        /// Loads stale rows as well as fresh ones, and loads them tracked.
        /// A stale row still occupies its (client, domain) slot, so an upsert
        /// has to find it and refresh it in place — adding a second row for
        /// the same company would violate the unique index.
        /// </summary>
        private async Task<Dictionary<string, CompanyIntelligence>> LoadCompanyIntelligenceAsync(
            int clientId,
            IEnumerable<Contact> batch,
            CancellationToken cancellationToken)
        {
            var keys = batch
                .Select(CompanyKeyFor)
                .Where(key => key != null)
                .Select(key => key!)
                .Distinct()
                .ToList();

            if (keys.Count == 0)
                return new Dictionary<string, CompanyIntelligence>();

            var rows = await _context.company_intelligence
                .Where(ci => ci.ClientId == clientId &&
                             keys.Contains(ci.Domain ?? ci.CompanyNameNormalised))
                .ToListAsync(cancellationToken);

            return rows
                .GroupBy(row => row.Domain ?? row.CompanyNameNormalised)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.ResearchedAt).First());
        }

        /// <summary>Whether a cached classification is still worth trusting.</summary>
        private static bool IsFresh(CompanyIntelligence row) =>
            row.ResearchedAt >= DateTime.UtcNow - CompanyIntelligenceMaxAge;

        /// <summary>
        /// The key a company is cached under: its domain where there is one,
        /// its normalised name otherwise. Domain first because two contacts at
        /// the same employer routinely spell the company differently, while
        /// the website rarely varies.
        /// </summary>
        private static string? CompanyKeyFor(Contact contact)
        {
            var domain = ExtractDomain(contact.website) ?? ExtractDomain(contact.email);

            if (domain != null)
                return domain;

            var name = NormaliseText(contact.company_name ?? "");
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }

        /// <summary>
        /// The classifications worth putting in front of the model. Stale rows
        /// are left out so the model researches those companies again — an
        /// acquisition or a rebrand is exactly what an old classification
        /// would get wrong.
        /// </summary>
        private static string DescribeCompanyIntelligence(
            Dictionary<string, CompanyIntelligence> intelligence)
        {
            var usable = intelligence
                .Where(pair => !string.IsNullOrWhiteSpace(pair.Value.Classification) &&
                               IsFresh(pair.Value))
                .ToList();

            if (usable.Count == 0)
                return "";

            var sb = new StringBuilder();

            foreach (var (key, row) in usable)
            {
                sb.AppendLine($"- {key}: {row.Classification!.Trim()}");
            }

            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// Bare registrable domain out of a URL or an email address, or null
        /// when the value points at something that is never an employer.
        /// </summary>
        private static string? ExtractDomain(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            var text = value.Trim().ToLowerInvariant();

            var at = text.LastIndexOf('@');
            if (at >= 0) text = text[(at + 1)..];

            var scheme = text.IndexOf("//", StringComparison.Ordinal);
            if (scheme >= 0) text = text[(scheme + 2)..];

            foreach (var separator in new[] { '/', '?', '#', ':' })
            {
                var index = text.IndexOf(separator);
                if (index >= 0) text = text[..index];
            }

            text = text.Trim().Trim('.');

            if (text.StartsWith("www.", StringComparison.Ordinal))
                text = text[4..];

            var lastDot = text.LastIndexOf('.');

            if (text.Length == 0 || text.Any(char.IsWhiteSpace) ||
                lastDot <= 0 || lastDot >= text.Length - 1)
            {
                return null;
            }

            // A mailbox provider or a social network says nothing about an
            // employer, and caching "gmail.com" as a company would poison every
            // later lookup that shares it.
            return NonCompanyDomains.Any(blocked =>
                text == blocked || text.EndsWith("." + blocked, StringComparison.Ordinal))
                ? null
                : text;
        }

        private static readonly string[] NonCompanyDomains =
        {
            "gmail.com", "googlemail.com", "yahoo.com", "yahoo.co.uk", "hotmail.com",
            "hotmail.co.uk", "outlook.com", "live.com", "msn.com", "aol.com",
            "icloud.com", "me.com", "mac.com", "protonmail.com", "proton.me",
            "gmx.com", "mail.com", "yandex.com", "qq.com", "163.com",
            "linkedin.com", "lnkd.in", "facebook.com", "twitter.com", "x.com",
            "instagram.com", "youtube.com"
        };

        // -----------------------------------------------------------------
        // Model dispatch
        // -----------------------------------------------------------------

        /// <summary>
        /// A scope of its own for one batch's provider calls.
        ///
        /// Both pitch services take the scoped <see cref="AppDbContext"/> and
        /// query ModelRates on every call, and <see cref="CallOpenAiAsync"/>
        /// does the same. Sharing the run's context across batches running at
        /// once is what EF means by "a second operation was started on this
        /// context instance", so each batch resolves its own.
        /// </summary>
        private sealed class ProviderScope : IDisposable
        {
            private readonly IServiceScope _scope;

            public ProviderScope(IServiceScopeFactory factory)
            {
                _scope = factory.CreateScope();

                Context = _scope.ServiceProvider.GetRequiredService<AppDbContext>();
                DeepSeek = _scope.ServiceProvider.GetRequiredService<DeepSeekPitchService>();
                Qwen = _scope.ServiceProvider.GetRequiredService<QwenPitchService>();
            }

            public AppDbContext Context { get; }
            public DeepSeekPitchService DeepSeek { get; }
            public QwenPitchService Qwen { get; }

            public void Dispose() => _scope.Dispose();
        }

        /// <summary>
        /// What one batch spent. Mutable and unsynchronised on purpose: it
        /// belongs to a single batch task and is read only once that task has
        /// finished, so the job's own totals are never touched off-thread.
        /// </summary>
        private sealed class UsageTotals
        {
            public int InputTokens;
            public int CachedTokens;
            public int OutputTokens;
            public int WebSearchCalls;
            public decimal TokenCost;

            public void Add(ModelCallResult call)
            {
                InputTokens += call.InputTokens;
                CachedTokens += call.CachedTokens;
                OutputTokens += call.OutputTokens;
                WebSearchCalls += call.WebSearchCalls;
                TokenCost += call.TokenCost;
            }
        }

        /// <summary>One provider call, judged. <see cref="Failure"/> null means usable.</summary>
        private sealed class AttemptResult
        {
            public string? Failure { get; init; }
            public Dictionary<string, ValidationResultItemDto>? Parsed { get; init; }
            public IReadOnlyList<string> Evidence { get; init; } = Array.Empty<string>();

            /// <summary>Whether the retry should spell out that searching is required.</summary>
            public bool RetryWithSearchReminder { get; init; }

            public TimeSpan RetryDelay { get; init; } = ContactValidationService.RetryDelay;

            public static AttemptResult Failed(string failure, bool retryWithSearchReminder = false) =>
                new()
                {
                    Failure = failure,
                    RetryWithSearchReminder = retryWithSearchReminder,

                    // A provider that said it was throttling gets longer than
                    // one that simply answered badly. Retrying a rate limit two
                    // seconds later just spends the batch's second chance on
                    // the same refusal.
                    RetryDelay = LooksThrottled(failure) ? ThrottledRetryDelay : ContactValidationService.RetryDelay
                };

            private static bool LooksThrottled(string failure) =>
                failure.Contains("429", StringComparison.Ordinal) ||
                failure.Contains("rate limit", StringComparison.OrdinalIgnoreCase) ||
                failure.Contains("too many requests", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// One finished batch on its way back to the run's thread. Everything
        /// here is a plain value or a contact the run loaded read-only, so
        /// nothing tracked by the job's context crosses a thread boundary.
        /// </summary>
        private sealed class BatchOutcome
        {
            public Contact[] Contacts { get; init; } = Array.Empty<Contact>();
            public Dictionary<string, ValidationResultItemDto>? Parsed { get; init; }

            /// <summary>Null when the batch succeeded; otherwise why it failed after its retry.</summary>
            public string? Error { get; init; }

            public IReadOnlyList<string> SearchEvidence { get; init; } = Array.Empty<string>();
            public int InputTokens { get; init; }
            public int CachedTokens { get; init; }
            public int OutputTokens { get; init; }
            public int WebSearchCalls { get; init; }
            public decimal TokenCost { get; init; }
        }

        private sealed class ModelCallResult
        {
            public bool IsSuccess { get; init; }
            public string Content { get; init; } = "";
            public string? Error { get; init; }
            public int InputTokens { get; init; }
            public int CachedTokens { get; init; }
            public int OutputTokens { get; init; }
            public int WebSearchCalls { get; init; }
            public IReadOnlyList<string> SearchEvidence { get; init; } = Array.Empty<string>();
            public IReadOnlyList<string> OutputItemTypes { get; init; } = Array.Empty<string>();
            public decimal TokenCost { get; init; }
        }

        /// <summary>
        /// Sends one batch to whichever backend the configured model belongs to.
        ///
        /// Data integrity goes down the plain chat path with no tools attached,
        /// which is what keeps it nearly free; the two research checks go to a
        /// Responses endpoint with web search enabled.
        /// </summary>
        private async Task<ModelCallResult> CallModelAsync(
            ContactValidationJob job,
            ProviderScope scope,
            string prompt,
            int batchCount,
            CancellationToken cancellationToken)
        {
            var model = job.ModelName ?? AiModelDefaults.ForPurpose(job.CheckType);
            var needsSearch = ValidationCheckTypes.UsesWebSearch(job.CheckType);

            // DeepSeek and Qwen share this branch because they share a service
            // shape — the same two methods returning the same PitchResult — so
            // only the dispatch below differs between them. OpenAI does not:
            // its check is assembled request-by-request in CallOpenAiAsync.
            if (LooksLikeDeepSeek(model) || LooksLikeQwen(model))
            {
                var providerRate = await scope.Context.ModelRates.FirstOrDefaultAsync(
                    m => m.ModelName == model, cancellationToken);

                // Math.Max, not a plain assignment: EnquiryRequest.MaxTokens wins
                // outright inside the pitch service, so assigning the computed
                // budget here would silently discard a larger configured
                // ModelRates.MaxTokens. The OpenAI path below takes the larger of
                // the two; this one has to agree with it.
                var request = new EnquiryRequest
                {
                    Prompt = prompt,
                    ModelName = model,
                    MaxTokens = Math.Max(
                        providerRate?.MaxTokens ?? 0,
                        OutputBudgetFor(batchCount, needsSearch))
                };

                // clientId 0: this run already reserved its credits up front, and
                // the pitch service would otherwise deduct one more per batch.
                var result = LooksLikeQwen(model)
                    ? (needsSearch
                        ? await scope.Qwen.GenerateWebSearchAsync(request, 0)
                        : await scope.Qwen.GeneratePitchAsync(request))
                    : (needsSearch
                        ? await scope.DeepSeek.GenerateWebSearchAsync(request, 0)
                        : await scope.DeepSeek.GeneratePitchAsync(request));

                return new ModelCallResult
                {
                    IsSuccess = result.IsSuccess,
                    Content = result.Content ?? "",
                    Error = result.IsSuccess ? null : result.Content,
                    InputTokens = result.PromptTokens,
                    CachedTokens = result.CachedTokens,
                    OutputTokens = result.CompletionTokens,
                    WebSearchCalls = result.WebSearchCalls,
                    SearchEvidence = result.SearchEvidence,
                    OutputItemTypes = result.OutputItemTypes,
                    TokenCost = result.CurrentCost
                };
            }

            return await CallOpenAiAsync(scope, model, prompt, needsSearch, batchCount, cancellationToken);
        }

        /// <summary>
        /// Output budget for one batch.
        ///
        /// ModelRates.MaxTokens is sized for writing a single email, so it is
        /// nowhere near enough for a reply carrying one object per contact —
        /// and going over does not error, it truncates the JSON mid-array and
        /// loses the whole batch. Roughly 220 tokens per contact covers an ID,
        /// a score, a sentence or two of comments and a couple of suggested
        /// corrections, with a fixed allowance on top for the wrapper and any
        /// preamble.
        ///
        /// It was 120 before data integrity began returning corrections. A
        /// correction carries the old value, the new one and the evidence for
        /// it, which is comparable in size to the comments themselves — so a
        /// budget sized for a score and a comment leaves a full batch one
        /// wordy record away from being truncated and thrown out.
        ///
        /// A web search check needs far more than the answer costs. On the
        /// Responses endpoint the model's own reasoning and its running search
        /// commentary are billed against this same ceiling, and they dwarf the
        /// results: a ten contact batch can burn four thousand reasoning tokens
        /// over a dozen search rounds before writing a single result. When the
        /// ceiling runs out mid-research the reply comes back with no results
        /// object at all, which is indistinguishable downstream from a model
        /// that answered in the wrong format.
        /// </summary>
        private static int OutputBudgetFor(int batchCount, bool usesWebSearch) =>
            usesWebSearch
                ? Math.Clamp(batchCount * 800 + 4000, 16000, 64000)
                : Math.Clamp(batchCount * 220 + 1000, 4000, 32000);

        private async Task<ModelCallResult> CallOpenAiAsync(
            ProviderScope scope,
            string model,
            string prompt,
            bool needsSearch,
            int batchCount,
            CancellationToken cancellationToken)
        {
            var rate = await scope.Context.ModelRates.FirstOrDefaultAsync(
                m => m.ModelName == model, cancellationToken);

            var maxTokens = Math.Max(rate?.MaxTokens ?? 0, OutputBudgetFor(batchCount, needsSearch));

            var body = new Dictionary<string, object>
            {
                ["model"] = model,
                ["input"] = prompt,
                ["max_output_tokens"] = maxTokens
            };

            if (needsSearch)
            {
                body["tools"] = new object[] { new { type = "web_search", external_web_access = true } };
                // "required" rather than "auto": a research check that answers
                // from memory is worthless here, and auto lets the model decide
                // it already knows. The zero-search guard in the batch loop is
                // the backstop for a model that ignores this.
                body["tool_choice"] = "required";
                body["include"] = new[] { "web_search_call.action.sources" };
            }

            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                "https://api.openai.com/v1/responses");

            request.Headers.Add("Authorization", $"Bearer {await _supplierKeys.GetRequiredKeyAsync("openai", cancellationToken)}");
            request.Headers.Add("Accept", "application/json");
            request.Content = new StringContent(
                JsonConvert.SerializeObject(body), Encoding.UTF8, "application/json");

            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var json = await response.Content.ReadAsStringAsync(cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                return new ModelCallResult
                {
                    IsSuccess = false,
                    Error = $"The model replied {(int)response.StatusCode}: {Truncate(json, 500)}"
                };
            }

            var parsed = JsonConvert.DeserializeObject<JObject>(json)!;

            var content = parsed["output_text"]?.ToString() ?? "";
            if (string.IsNullOrWhiteSpace(content))
                content = ExtractResponsesText(parsed);

            var inputTokens = parsed["usage"]?["input_tokens"]?.Value<int>() ?? 0;
            var outputTokens = parsed["usage"]?["output_tokens"]?.Value<int>() ?? 0;
            var cachedTokens =
                parsed["usage"]?["input_tokens_details"]?["cached_tokens"]?.Value<int>() ?? 0;

            var tokenCost =
                (inputTokens * (rate?.InputPrice ?? 0m) / 1_000_000m) +
                (outputTokens * (rate?.OutputPrice ?? 0m) / 1_000_000m);

            // A 200 can still be a truncated generation, and a reasoning model
            // spends the output budget before writing any text. Report that as
            // a failure rather than silently losing a batch of results.
            var incompleteReason = OpenAiResponseGuard.GetIncompleteReason(parsed);

            var searches = CountWebSearchCalls(parsed);
            var evidence = ExtractSearchEvidence(parsed);
            var itemTypes = ExtractOutputItemTypes(parsed);

            if (incompleteReason != null || string.IsNullOrWhiteSpace(content))
            {
                return new ModelCallResult
                {
                    IsSuccess = false,
                    Error = OpenAiResponseGuard.DescribeEmptyOutput(incompleteReason, maxTokens),
                    InputTokens = inputTokens,
                    CachedTokens = cachedTokens,
                    OutputTokens = outputTokens,
                    WebSearchCalls = searches,
                    SearchEvidence = evidence,
                    OutputItemTypes = itemTypes,
                    TokenCost = tokenCost
                };
            }

            return new ModelCallResult
            {
                IsSuccess = true,
                Content = content,
                InputTokens = inputTokens,
                CachedTokens = cachedTokens,
                OutputTokens = outputTokens,
                WebSearchCalls = searches,
                SearchEvidence = evidence,
                OutputItemTypes = itemTypes,
                TokenCost = tokenCost
            };
        }

        private static int CountWebSearchCalls(JObject parsed)
        {
            if (parsed["output"] is not JArray outputs) return 0;

            return outputs.Count(item =>
                item["type"]?.ToString()?.Contains("web_search", StringComparison.OrdinalIgnoreCase) == true);
        }

        /// <summary>
        /// What was searched for and which pages were opened, one entry per
        /// search action, so a stored score can be traced back to its evidence.
        /// Mirrors the DeepSeek-side extractor; both endpoints put an "action"
        /// on the search item.
        /// </summary>
        /// <summary>Distinct output item types, for telling a skipped search apart from an unrecognised one.</summary>
        private static List<string> ExtractOutputItemTypes(JObject parsed)
        {
            if (parsed["output"] is not JArray outputs) return new List<string>();

            return outputs
                .Select(item => item["type"]?.ToString())
                .Where(type => !string.IsNullOrWhiteSpace(type))
                .Select(type => type!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private static List<string> ExtractSearchEvidence(JObject parsed)
        {
            var evidence = new List<string>();

            if (parsed["output"] is not JArray outputs) return evidence;

            foreach (var item in outputs)
            {
                if (item["type"]?.ToString()?.Contains("web_search", StringComparison.OrdinalIgnoreCase) != true)
                    continue;

                var action = item["action"];
                if (action == null) continue;

                var kind = action["type"]?.ToString();
                if (string.IsNullOrWhiteSpace(kind)) kind = "search";

                var query = action["query"]?.ToString();
                var url = action["url"]?.ToString();

                if (!string.IsNullOrWhiteSpace(query))
                    evidence.Add($"{kind}: {query}");
                else if (!string.IsNullOrWhiteSpace(url))
                    evidence.Add($"{kind}: {url}");
                else
                    evidence.Add(kind);
            }

            return evidence;
        }

        private static string ExtractResponsesText(JObject parsed)
        {
            if (parsed["output"] is not JArray outputs) return "";

            var sb = new StringBuilder();

            foreach (var item in outputs)
            {
                if (item["content"] is not JArray contentArray) continue;

                foreach (var content in contentArray)
                {
                    var text = content["text"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(text))
                        sb.AppendLine(text.Trim());
                }
            }

            return sb.ToString().Trim();
        }

        /// <summary>
        /// Shortens a string for a log line or an error column.
        ///
        /// Takes a null and returns an empty string rather than throwing.
        /// Almost every caller is logging why something else went wrong, and a
        /// helper that throws there replaces a diagnosable failure with a
        /// NullReferenceException inside the diagnosis — which is how a run
        /// ends up failing with no trace of the thing it was reporting. A
        /// caller that needs null to stay null still has to say so.
        /// </summary>
        private static string Truncate(string? value, int max) =>
            value is null ? "" :
            value.Length <= max ? value : value[..max] + "…";

        // -----------------------------------------------------------------
        // Parsing and persistence
        // -----------------------------------------------------------------

        /// <summary>
        /// Reads the JSON array out of a model reply, tolerating a ```json
        /// fence or a sentence of prose either side of it, and keys the results
        /// by contact ID.
        ///
        /// Field names are read leniently — "Contact Fit confidence",
        /// "contact_fit_confidence" and "ContactFitConfidence" all land on the
        /// same property — because a model that returns the right numbers under
        /// a slightly different spelling has done the work, and throwing that
        /// away would mean paying to run it again.
        /// </summary>
        private static Dictionary<string, ValidationResultItemDto> ParseResults(
            string content,
            string checkType,
            EnhancementFieldSet? enhancementFields = null)
        {
            var results = new Dictionary<string, ValidationResultItemDto>(StringComparer.OrdinalIgnoreCase);

            var array = ExtractJsonArray(content);
            if (array == null) return results;

            foreach (var element in array.OfType<JObject>())
            {
                var id = ReadString(element, "ID", "id", "contact_id", "contactId");
                if (string.IsNullOrWhiteSpace(id)) continue;

                results[id.Trim()] = new ValidationResultItemDto
                {
                    ID = id.Trim(),
                    ContactFitConfidence = ReadInt(element,
                        "Contact Fit confidence", "contact_fit_confidence", "ContactFitConfidence"),
                    ContactFitComments = ReadString(element,
                        "Contact Fit comments", "contact_fit_comments", "ContactFitComments"),
                    DataIntegrityConfidence = ReadInt(element,
                        "Data Integrity confidence", "data_integrity_confidence", "DataIntegrityConfidence"),
                    DataIntegrityComments = ReadString(element,
                        "Data Integrity comments", "data_integrity_comments", "DataIntegrityComments"),
                    LiveContactValidityConfidence = ReadInt(element,
                        "Live Contact Validity confidence", "live_contact_validity_confidence",
                        "LiveContactValidityConfidence", "Live Contact confidence"),
                    LiveContactValidityComments = ReadString(element,
                        "Live Contact Validity comments", "live_contact_validity_comments",
                        "LiveContactValidityComments", "Live Contact comments"),
                    DataEnhancementConfidence = ReadInt(element,
                        "Data Enhancement confidence", "data_enhancement_confidence",
                        "DataEnhancementConfidence"),
                    DataEnhancementComments = ReadString(element,
                        "Data Enhancement comments", "data_enhancement_comments",
                        "DataEnhancementComments"),
                    CompanyClassification = ReadString(element,
                        "Company classification", "company_classification", "CompanyClassification"),
                    // Both research prompts have always returned these, under
                    // their own names: Employment Match calls them "Company
                    // Match" and "Job Title Match", Target Audience Match
                    // calls them "Company Fit" and "Role Fit". Each prompt
                    // spends a long section defining them — five legal
                    // combinations in one, six in the other — and the answers
                    // were being read, repeated into the first comment line,
                    // and then dropped on the floor. These are those fields,
                    // not new ones, which is why no prompt had to change and
                    // why the names a prompt already uses are tried first.
                    CompanyVerdict = ValidationVerdicts.Normalize(ReadString(element,
                        "Company Match", "company_match",
                        "Company Fit", "company_fit",
                        "Company verdict", "company_verdict", "CompanyVerdict")),
                    RoleVerdict = ValidationVerdicts.Normalize(ReadString(element,
                        "Job Title Match", "job_title_match", "JobTitleMatch",
                        "Role Fit", "role_fit", "RoleFit",
                        "Role verdict", "role_verdict", "RoleVerdict",
                        "Job title verdict", "job_title_verdict", "JobTitleVerdict",
                        "Title verdict", "title_verdict")),
                    Suggestions = ReadSuggestions(element, checkType, enhancementFields),
                    Sources = ReadSources(element)
                };
            }

            return results;
        }

        private static JArray? ExtractJsonArray(string content)
        {
            if (string.IsNullOrWhiteSpace(content)) return null;

            var text = content.Trim();

            // Strip a leading ```json / ``` fence and its closing fence.
            if (text.StartsWith("```", StringComparison.Ordinal))
            {
                var firstLineBreak = text.IndexOf('\n');
                if (firstLineBreak >= 0) text = text[(firstLineBreak + 1)..];

                var closingFence = text.LastIndexOf("```", StringComparison.Ordinal);
                if (closingFence >= 0) text = text[..closingFence];

                text = text.Trim();
            }

            // Fall back to the outermost [ ... ] when prose surrounds the JSON.
            if (!text.StartsWith("[", StringComparison.Ordinal))
            {
                var start = text.IndexOf('[');
                var end = text.LastIndexOf(']');
                if (start < 0 || end <= start) return null;

                text = text[start..(end + 1)];
            }

            try
            {
                return JsonConvert.DeserializeObject<JArray>(text);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        private static string? ReadString(JObject element, params string[] names)
        {
            foreach (var name in names)
            {
                var token = element.GetValue(name, StringComparison.OrdinalIgnoreCase);
                if (token != null && token.Type != JTokenType.Null)
                    return token.ToString();
            }

            return null;
        }

        private static int? ReadInt(JObject element, params string[] names)
        {
            foreach (var name in names)
            {
                var token = element.GetValue(name, StringComparison.OrdinalIgnoreCase);
                if (token == null || token.Type == JTokenType.Null) continue;

                if (token.Type is JTokenType.Integer or JTokenType.Float)
                    return Clamp(token.Value<int>());

                if (int.TryParse(token.ToString().Trim().TrimEnd('%'), out var parsed))
                    return Clamp(parsed);
            }

            return null;

            // The scale is defined as 0-100; anything outside it is a model
            // slip, and clamping keeps the badge and its colour band sane.
            static int Clamp(int value) => Math.Clamp(value, 0, 100);
        }

        /// <summary>
        /// Reads the field corrections out of one result object.
        ///
        /// Three things are thrown away rather than shown: a field the Accept
        /// endpoint is not allowed to write, a suggestion with no replacement
        /// value, and one whose replacement equals what the record already
        /// says. The last is the common case — a model listing a field it
        /// checked and left alone — and an Accept button that writes back the
        /// value already there is worse than no button, because the user
        /// cannot tell it did nothing.
        ///
        /// The reason is required. A one-click write to a customer's data has
        /// to be reviewable, and "trust me" is not reviewable; the prompt asks
        /// for the evidence, and a suggestion that arrives without it is a
        /// suggestion we cannot show a user enough about to let them accept.
        /// </summary>
        /// <summary>
        /// The keys a check's corrections can arrive under. The plain
        /// "suggestions" fallback is last so a model that drops the prefix
        /// still gets read.
        /// </summary>
        private static string[] SuggestionKeysFor(string checkType) =>
            ValidationCheckTypes.Normalize(checkType) switch
            {
                ValidationCheckTypes.ContactFit => new[]
                {
                    "Contact Fit suggestions", "contact_fit_suggestions", "suggestions"
                },
                ValidationCheckTypes.LiveContact => new[]
                {
                    "Live Contact suggestions", "live_contact_suggestions",
                    "Live Contact Validity suggestions", "suggestions"
                },
                ValidationCheckTypes.DataEnhancement => new[]
                {
                    "Data Enhancement suggestions", "data_enhancement_suggestions",
                    "values", "fields", "suggestions"
                },
                _ => new[]
                {
                    "Data Integrity suggestions", "data_integrity_suggestions", "suggestions"
                }
            };

        private static List<ValidationSuggestionDto> ReadSuggestions(
            JObject element,
            string checkType,
            EnhancementFieldSet? enhancementFields = null)
        {
            var suggestions = new List<ValidationSuggestionDto>();

            var array = SuggestionKeysFor(checkType)
                .Select(key => element.GetValue(key, StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault(token => token != null);

            if (array is not JArray items) return suggestions;

            var index = 0;

            foreach (var item in items.OfType<JObject>())
            {
                var raw = ReadString(item, "field", "field_name", "fieldName");

                string field;
                string? label = null;

                if (enhancementFields != null)
                {
                    // The enhancement check has no compiled-in field list: the
                    // columns the user picked for this run are the whitelist,
                    // and they are the only thing a suggestion may name. A
                    // model that answers about a column nobody asked for is
                    // dropped exactly like one naming a column that does not
                    // exist - it was not reviewed when the run was started, so
                    // there is no basis for offering to write it.
                    var resolved = enhancementFields.Resolve(raw);

                    if (resolved == null) continue;

                    field = resolved;

                    // Stored with the suggestion so the grid can name a custom
                    // attribute without loading the client's field definitions
                    // to render one cell.
                    label = enhancementFields.LabelFor(resolved);
                }
                else
                {
                    // Two gates, not one: the field has to be writable at all,
                    // and it has to be writable *by this check*. A live contact
                    // prompt naming the email address is the case that matters
                    // - the field is real, and it still must not be rewritten
                    // from here.
                    if (!ValidationSuggestionFields.IsWritableBy(checkType, raw)) continue;

                    field = ValidationSuggestionFields.Normalize(raw)!;
                }

                var suggested = ReadString(item, "suggested", "suggested_value",
                                                 "suggestedValue", "corrected", "correction")?.Trim();

                if (string.IsNullOrWhiteSpace(suggested)) continue;

                var current = ReadString(item, "current", "current_value",
                                               "currentValue", "original")?.Trim();

                if (string.Equals(current, suggested, StringComparison.Ordinal)) continue;

                var reason = ReadString(item, "reason", "evidence", "explanation")?.Trim();

                if (string.IsNullOrWhiteSpace(reason)) continue;

                suggestions.Add(new ValidationSuggestionDto
                {
                    // Position within this result, which is what makes it
                    // stable: the list is replaced wholesale by the next run,
                    // never appended to, so index 2 means the same suggestion
                    // for as long as this result exists.
                    Id = $"s{index++}",
                    Field = field,
                    Label = label,
                    Current = current,
                    Suggested = suggested,
                    Reason = reason,
                    Status = ValidationSuggestionStatuses.Pending
                });
            }

            return suggestions;
        }

        private static List<ValidationSourceDto> ReadSources(JObject element)
        {
            var sources = new List<ValidationSourceDto>();

            if (element.GetValue("Sources", StringComparison.OrdinalIgnoreCase) is not JArray array)
                return sources;

            foreach (var item in array.OfType<JObject>())
            {
                var url = ReadString(item, "url", "URL", "link");
                if (string.IsNullOrWhiteSpace(url)) continue;

                // Anything that is not a real link is a hallucinated citation;
                // showing it as clickable evidence would be worse than showing
                // nothing.
                if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var parsed) ||
                    (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
                {
                    continue;
                }

                sources.Add(new ValidationSourceDto
                {
                    Label = ReadString(item, "label", "title", "name")?.Trim() ?? parsed.Host,
                    Url = parsed.ToString()
                });
            }

            return sources;
        }

        private async Task ApplyResultsAsync(
            ContactValidationJob job,
            IEnumerable<Contact> batch,
            IReadOnlyDictionary<int, ContactValidationJobItem> itemsByContact,
            Dictionary<string, ValidationResultItemDto> parsed,
            Dictionary<string, CompanyIntelligence> intelligence,
            EnhancementContext? enhancement,
            CancellationToken cancellationToken)
        {
            var batchList = batch.ToList();
            var contactIds = batchList.Select(c => c.id).ToList();

            var existing = await _context.contact_validations
                .Where(v => v.ClientId == job.ClientId && contactIds.Contains(v.ContactId))
                .ToListAsync(cancellationToken);

            var byContact = existing.ToDictionary(v => v.ContactId);
            var now = DateTime.UtcNow;

            foreach (var contact in batchList)
            {
                if (!itemsByContact.TryGetValue(contact.id, out var item)) continue;

                if (!parsed.TryGetValue(contact.id.ToString(), out var result))
                {
                    // The spec forbids omitting contacts, so a missing one is a
                    // real failure, not a pass. It is recorded and refunded
                    // rather than left looking like an unrun check.
                    item.Status = ValidationItemStatuses.Failed;
                    item.Error = "The model returned no result for this contact.";
                    continue;
                }

                if (!byContact.TryGetValue(contact.id, out var row))
                {
                    row = new ContactValidation
                    {
                        ClientId = job.ClientId,
                        ContactId = contact.id,
                        CreatedAt = now
                    };

                    _context.contact_validations.Add(row);
                    byContact[contact.id] = row;
                }

                // Only the columns belonging to the check that ran are touched.
                switch (job.CheckType)
                {
                    case ValidationCheckTypes.ContactFit:
                        row.ContactFitConfidence = result.ContactFitConfidence;
                        row.ContactFitComments = result.ContactFitComments;
                        row.ContactFitBriefId = job.BriefId;
                        row.ContactFitCheckedAt = now;
                        // Written even when null: this run is the current
                        // answer, and a verdict left over from an older run
                        // against a different brief would be read as this
                        // one's.
                        row.ContactFitCompanyVerdict = result.CompanyVerdict;
                        row.ContactFitRoleVerdict = result.RoleVerdict;
                        break;

                    case ValidationCheckTypes.DataIntegrity:
                        row.DataIntegrityConfidence = result.DataIntegrityConfidence;
                        // The empty string is meaningful here: it is how a clean
                        // record is reported, and it must not become null.
                        row.DataIntegrityComments = result.DataIntegrityComments ?? "";
                        row.DataIntegrityCheckedAt = now;
                        break;

                    case ValidationCheckTypes.LiveContact:
                        row.LiveContactConfidence = result.LiveContactValidityConfidence;
                        row.LiveContactComments = result.LiveContactValidityComments;
                        row.LiveContactCheckedAt = now;
                        row.LiveContactCompanyVerdict = result.CompanyVerdict;
                        row.LiveContactTitleVerdict = result.RoleVerdict;
                        break;

                    case ValidationCheckTypes.DataEnhancement:
                        row.DataEnhancementConfidence = result.DataEnhancementConfidence;
                        // The empty string is meaningful here, as it is for
                        // data integrity: it is how "nothing was missing that I
                        // could not fill" is reported, and it must not become
                        // null.
                        row.DataEnhancementComments = result.DataEnhancementComments ?? "";
                        row.DataEnhancementCheckedAt = now;
                        // Stamped with the suggestions it governs. A re-run
                        // replaces both together, so the flag can never end up
                        // describing a different run's corrections than the
                        // ones sitting in the column beside it.
                        row.DataEnhancementPreserveOriginals = job.PreserveOriginals;
                        break;
                }

                // Written for whichever check ran, and only that one. A re-run
                // replaces its own corrections wholesale, including any already
                // accepted: it has just judged the corrected record and has
                // nothing left to say about it.
                row.SetSuggestionsJson(
                    job.CheckType,
                    SerialiseSuggestions(
                        result.Suggestions,
                        contact,
                        // The enhancement check reads half its columns from
                        // somewhere other than the contact row, so it supplies
                        // its own reader; the other four only ever write the
                        // seven columns the default reader knows.
                        enhancement == null
                            ? null
                            : field => enhancement.Current(contact, field)));

                // The check has just scored this contact itself, so any note
                // that its last 100 was typed in by hand no longer describes
                // the number in the column.
                row.ManualScoresJson = ManualScoreMarks.Clear(row.ManualScoresJson, job.CheckType);

                row.SourcesJson = MergeSources(row.SourcesJson, result.Sources);
                row.UpdatedAt = now;

                item.Status = ValidationItemStatuses.Completed;
                item.Error = null;

                // Remember what was learned about the employer so the next run
                // does not pay to research it again.
                if (job.CheckType == ValidationCheckTypes.ContactFit &&
                    !string.IsNullOrWhiteSpace(result.CompanyClassification))
                {
                    UpsertCompanyIntelligence(job.ClientId, contact, result, intelligence, now);
                }
            }
        }

        private void UpsertCompanyIntelligence(
            int clientId,
            Contact contact,
            ValidationResultItemDto result,
            Dictionary<string, CompanyIntelligence> intelligence,
            DateTime now)
        {
            var key = CompanyKeyFor(contact);
            if (key == null) return;

            var sourcesJson = JsonConvert.SerializeObject(
                result.Sources ?? new List<ValidationSourceDto>());

            // The dictionary holds every row for these companies, fresh or
            // stale, tracked by the context — so refreshing one is an update in
            // place rather than a second row colliding on the unique index.
            if (intelligence.TryGetValue(key, out var existing))
            {
                if (IsFresh(existing) && !string.IsNullOrWhiteSpace(existing.Classification))
                    return;

                existing.Classification = result.CompanyClassification;
                existing.SourcesJson = sourcesJson;
                existing.ResearchedAt = now;
                return;
            }

            var row = new CompanyIntelligence
            {
                ClientId = clientId,
                Domain = ExtractDomain(contact.website) ?? ExtractDomain(contact.email),
                CompanyNameNormalised = NormaliseText(contact.company_name ?? ""),
                Classification = result.CompanyClassification,
                SourcesJson = sourcesJson,
                ResearchedAt = now
            };

            _context.company_intelligence.Add(row);

            // Added to the dictionary as well, so a second contact at the same
            // company later in this batch updates this row instead of adding
            // another one beside it.
            intelligence[key] = row;
        }

        /// <summary>
        /// Adds new evidence to what a contact already has, keyed on URL so
        /// re-running a check does not stack the same citation up again.
        /// </summary>
        /// <summary>
        /// Stores this run's suggestions, dropping any whose replacement the
        /// contact already holds.
        /// </summary>
        /// <remarks>
        /// The model is told what the record said when the batch was built, but
        /// it is the contact row as it stands now that Accept would write to,
        /// and the two can differ: another user can edit a contact while a
        /// hundred-contact run is still working through its batches. Comparing
        /// against the live row is what keeps a stale suggestion from offering
        /// to undo an edit made two minutes ago.
        ///
        /// Null rather than "[]" when there is nothing to offer, so a clean
        /// record costs no row width and the UI has one emptiness to test for.
        /// </remarks>
        private static string? SerialiseSuggestions(
            List<ValidationSuggestionDto>? suggestions,
            Contact contact,
            Func<string, string?>? readCurrent = null)
        {
            var usable = new List<ValidationSuggestionDto>();

            foreach (var suggestion in suggestions ?? new List<ValidationSuggestionDto>())
            {
                var current = (readCurrent ?? (field => ValidationSuggestionFields.Read(contact, field)))
                    (suggestion.Field)?.Trim();

                // Case-sensitive, because a change of case IS the correction.
                // "Aamir sheikh" to "Aamir Sheikh" is one of the fixes these
                // checks exist to offer, and an OrdinalIgnoreCase comparison
                // here reads it as a suggestion the contact already holds and
                // silently drops it.
                if (string.Equals(current, suggestion.Suggested.Trim(), StringComparison.Ordinal))
                    continue;

                if (readCurrent != null)
                {
                    // What the record actually says, not what the model
                    // reported it as saying. The enhancement check is the one
                    // that needs this: its "current" side is what the Accept
                    // button shows as being replaced, and a model that
                    // misreported an empty column as holding something would
                    // otherwise have the user agreeing to overwrite a value
                    // that was never there.
                    suggestion.Current = current;
                }

                usable.Add(suggestion);
            }

            return usable.Count == 0 ? null : ValidationSuggestionJson.Serialize(usable);
        }

        private static string? MergeSources(string? existingJson, List<ValidationSourceDto>? incoming)
        {
            if (incoming == null || incoming.Count == 0)
                return existingJson;

            var merged = new List<ValidationSourceDto>();

            if (!string.IsNullOrWhiteSpace(existingJson))
            {
                try
                {
                    merged = JsonConvert.DeserializeObject<List<ValidationSourceDto>>(existingJson)
                             ?? new List<ValidationSourceDto>();
                }
                catch (JsonException)
                {
                    merged = new List<ValidationSourceDto>();
                }
            }

            foreach (var source in incoming)
            {
                if (merged.Any(m => string.Equals(m.Url, source.Url, StringComparison.OrdinalIgnoreCase)))
                    continue;

                merged.Add(source);
            }

            return JsonConvert.SerializeObject(merged);
        }

        // -----------------------------------------------------------------
        // Email discovery and verification
        // -----------------------------------------------------------------

        /// <summary>
        /// Confirms each address through Prospeo, falling back to Hunter.
        ///
        /// Per contact rather than per batch, because both providers answer
        /// about one person at a time. Prospeo and Hunter bill their own
        /// per-lookup charge directly and nothing here can see it — but the
        /// stage between them is an AI web search, and what that costs in
        /// tokens is added to the run like any other model call.
        /// </summary>
        private async Task RunEmailVerificationAsync(
            ContactValidationJob job,
            List<ContactValidationJobItem> items,
            List<Contact> contacts,
            CancellationToken cancellationToken)
        {
            var itemsByContact = items.ToDictionary(i => i.ContactId);
            var contactIds = contacts.Select(c => c.id).ToList();

            // Which stage each in-flight contact is sitting in, keyed by
            // contact. Written by the lookup threads as stages begin and read
            // by the consumer when it saves, which is why it is concurrent:
            // the two never touch the job row at the same time, but they do
            // touch this.
            var atStage = new System.Collections.Concurrent.ConcurrentDictionary<int, string>();

            // Loaded once: a discovered address is only written back if no other
            // contact of this client already holds it, and that check needs the
            // client's own contacts rather than every contact in the table.
            var clientFileIds = await _context.data_files
                .AsNoTracking()
                .Where(df => df.client_id == job.ClientId)
                .Select(df => df.id)
                .ToListAsync(cancellationToken);

            var existing = await _context.contact_validations
                .Where(v => v.ClientId == job.ClientId && contactIds.Contains(v.ContactId))
                .ToListAsync(cancellationToken);

            var byContact = existing.ToDictionary(v => v.ContactId);

            if (contacts.Count == 0)
                return;

            // The same shape as the model checks: the lookups run in parallel
            // under a process-wide gate and every database write stays on this
            // thread. Its own gate, though, and a much narrower one - see
            // MaxParallelLookups.
            var channel = Channel.CreateUnbounded<EmailOutcome>(
                new UnboundedChannelOptions { SingleReader = true });

            var producer = Task.Run(async () =>
            {
                try
                {
                    await Parallel.ForEachAsync(
                        contacts,
                        new ParallelOptions
                        {
                            MaxDegreeOfParallelism = MaxParallelLookups,
                            CancellationToken = cancellationToken
                        },
                        async (contact, token) =>
                        {
                            await LookupGate.WaitAsync(token);

                            try
                            {
                                var outcome = await LookUpOneAddressAsync(
                                    job, contact, atStage, token);

                                await channel.Writer.WriteAsync(outcome, CancellationToken.None);
                            }
                            finally
                            {
                                // Off the board whatever happened. A contact
                                // left behind here would show as forever in
                                // progress on a run that had finished.
                                atStage.TryRemove(contact.id, out _);
                                LookupGate.Release();
                            }
                        });
                }
                finally
                {
                    channel.Writer.Complete();
                }
            }, cancellationToken);

            var reader = channel.Reader;

            try
            {
                while (true)
                {
                    bool hasMore;

                    using (var idle = new CancellationTokenSource(HeartbeatInterval))
                    using (var linked = CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken, idle.Token))
                    {
                        try
                        {
                            hasMore = await reader.WaitToReadAsync(linked.Token);
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                            job.HeartbeatAt = DateTime.UtcNow;
                            await _context.SaveChangesAsync(cancellationToken);
                            continue;
                        }
                    }

                    if (!hasMore)
                        break;

                    // Drained and saved together. This used to save once per
                    // contact, which on a list of four hundred was four hundred
                    // round trips to store results the run had already paid for.
                    while (reader.TryRead(out var outcome))
                    {
                        await ApplyEmailOutcomeAsync(
                            job, outcome, itemsByContact, byContact, clientFileIds, cancellationToken);
                    }

                    job.ProcessedCount = items.Count(i => i.Status == ValidationItemStatuses.Completed);
                    job.HeartbeatAt = DateTime.UtcNow;
                    RecordInFlight(job, atStage);
                    await _context.SaveChangesAsync(cancellationToken);
                }
            }
            catch
            {
                await DrainAsync(producer);
                throw;
            }

            await producer;

            // The run is over, so nothing is in progress. Without this the
            // last figures written would stand as a permanent "3 in progress"
            // on a finished run.
            atStage.Clear();
            RecordInFlight(job, atStage);
        }

        /// <summary>
        /// Copies the live picture of where contacts are onto the job, so the
        /// panel — which reads the row, not this process's memory — can show a
        /// busy run as busy.
        /// </summary>
        private static void RecordInFlight(
            ContactValidationJob job,
            System.Collections.Concurrent.ConcurrentDictionary<int, string> atStage)
        {
            var progress = ReadEmailProgress(job);

            // A snapshot: the lookup threads keep writing while this is read,
            // and a figure that is one contact stale is fine for a panel that
            // refreshes every couple of seconds.
            var byStage = atStage.ToArray()
                .GroupBy(entry => entry.Value)
                .ToDictionary(group => group.Key, group => group.Count());

            progress.InProgress = byStage.Values.Sum();

            // Every stage is reset, not only the ones currently occupied —
            // otherwise a stage that emptied would keep its last count. Read
            // off the job rather than off the registry, because a preset
            // decides which stages this run has and in what order.
            var flow = job.Flow;

            if (flow != null)
            {
                // A flow run reports where contacts are by box.
                foreach (var node in flow.Nodes.Where(n => n.Type == EmailFlowNodeTypes.Stage))
                {
                    if (byStage.ContainsKey(node.Id) || progress.Stages.Any(s => s.Node == node.Id))
                        progress.ForNode(node.Id, node.Stage ?? "").InProgress =
                            byStage.TryGetValue(node.Id, out var n) ? n : 0;
                }
            }
            else
            {
                foreach (var stage in job.Stages)
                {
                    if (byStage.ContainsKey(stage) || progress.Stages.Any(s => s.Stage == stage && s.Node == null))
                        progress.For(stage).InProgress = byStage.TryGetValue(stage, out var n) ? n : 0;
                }
            }

            WriteEmailProgress(job, progress);
        }

        /// <summary>
        /// One contact through the unlock pipeline, with a single retry.
        ///
        /// This is the extension's own chain run over a list instead of over
        /// one profile: it is the same service the extension calls, so the two
        /// can no longer drift apart. Which stages it runs, and in what order,
        /// comes off the job - the preset the run was started with.
        ///
        /// "No address found" is an answer, not a failure, and is never
        /// retried: every stage has already been asked and the second pass
        /// would spend another AI search to be told the same thing. Only a
        /// lookup that threw or ran out of time gets a second attempt.
        /// </summary>
        private async Task<EmailOutcome> LookUpOneAddressAsync(
            ContactValidationJob job,
            Contact contact,
            System.Collections.Concurrent.ConcurrentDictionary<int, string> atStage,
            CancellationToken cancellationToken)
        {
            // Its own scope, for the same reason the model batches take one:
            // the unlock chain reaches the unlock ledger and the credit rows
            // through a DbContext, and the run's own context belongs to the
            // thread applying results.
            using var scope = _scopeFactory.CreateScope();

            var unlockService = scope.ServiceProvider.GetRequiredService<IEmailUnlockService>();

            var request = new ProspeoUnlockRequestDto
            {
                ClientID = job.ClientId,
                ContactID = contact.id.ToString(),
                LinkedInUrl = contact.linkedin_url ?? "",
                Name = contact.full_name ?? $"{contact.first_name} {contact.last_name}".Trim(),
                JobTitle = contact.job_title,
                CompanyName = contact.company_name,
                Location = contact.country_or_address,
                CompanyUrl = contact.website,

                // For the known email pattern stage, which needs to know which
                // word is the surname and which company this is.
                FirstName = contact.first_name,
                LastName = contact.last_name,
                CompanyLinkedInUrl = contact.CompanyLinkedInURL,

                // Only the verification stage reads this, and only when no
                // stage in front of it found anything: with the pipeline
                // reorderable a preset can put verification first, and then the
                // address on the record is the only one there is to check.
                Email = contact.email,

                // What the preset chose, in the order it chose. A run queued
                // before presets existed has none saved and gets every stage in
                // its default order, which is what it ran.
                Stages = job.Stages,

                // A flow preset's branches. Null for a list preset, which then
                // runs the stage list above exactly as before.
                Flow = job.Flow
            };

            string? failure = null;

            for (var attempt = 1; attempt <= 2; attempt++)
            {
                using var lookupTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                lookupTimeout.CancelAfter(ModelCallTimeout);

                try
                {
                    // isAdmin false: the trace carries the raw prompt and the
                    // raw model reply, and a bulk run has nobody to show it to.
                    var unlock = await unlockService.UnlockAsync(
                        request, isAdmin: false, lookupTimeout.Token,
                        // Each stage says when it starts, so the panel can show
                        // where the contacts currently are rather than only how
                        // many have finished.
                        onStageStart: stage => atStage[contact.id] = stage);

                    return new EmailOutcome { Contact = contact, Unlock = unlock };
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    failure = $"The address lookup timed out after {ModelCallTimeout.TotalSeconds:0}s.";
                }
                catch (Exception ex)
                {
                    failure = "The address lookup failed: " + ex.Message;
                }

                if (attempt == 2)
                    break;

                _logger.LogWarning(
                    "Validation job {JobId}: the lookup for contact {ContactId} failed ({Reason}). Retrying once.",
                    job.Id, contact.id, Truncate(failure, 200));

                await Task.Delay(RetryDelay, cancellationToken);
            }

            return new EmailOutcome { Contact = contact, Error = failure };
        }

        /// <summary>
        /// Folds one finished lookup into the run. Called only from the run's
        /// own thread - everything it touches is tracked by the job's context.
        /// </summary>
        private async Task ApplyEmailOutcomeAsync(
            ContactValidationJob job,
            EmailOutcome result,
            IReadOnlyDictionary<int, ContactValidationJobItem> itemsByContact,
            Dictionary<int, ContactValidation> byContact,
            List<int> clientFileIds,
            CancellationToken cancellationToken)
        {
            var contact = result.Contact;

            if (!itemsByContact.TryGetValue(contact.id, out var item))
                return;

            // A lookup that never produced an answer is a failure and is
            // recorded as one. This check could not fail an item at all before,
            // so a provider outage was reported as complete.
            if (result.Unlock == null)
            {
                item.Status = ValidationItemStatuses.Failed;
                item.Error = result.Error ?? "The address lookup returned nothing.";
                return;
            }

            var unlock = result.Unlock;

            // Before the branches below, all of which return: the AI stage of
            // the chain is a billed model call, and it is billed whether it
            // found an address, found nothing, or was overruled by Hunter.
            // Counted here, the email check reports its model spend in the run
            // log next to the checks that always use one. Null whenever the
            // cache or Prospeo answered first, which is the cheap path and has
            // no tokens to report.
            //
            // A lookup that threw or timed out is handled above and has no
            // usage to read: the result never came back, so anything the search
            // had already spent is lost to the run's figures.
            if (unlock.AiUsage is { } aiUsage)
            {
                job.InputTokens += aiUsage.PromptTokens;
                job.CachedTokens += aiUsage.CachedTokens;
                job.OutputTokens += aiUsage.CompletionTokens;
                job.TotalTokens += aiUsage.PromptTokens + aiUsage.CompletionTokens;
                job.WebSearchCalls += aiUsage.WebSearchCalls;
                job.CalculatedCost += aiUsage.CurrentCost;
            }

            // Running out of credit part-way is a failure, not a verdict. The
            // contact was never looked at, so recording it as checked-and-found-
            // nothing would be a lie the customer pays for twice: once in the
            // credit that ran out, and again when a re-run skips it as done.
            if (unlock.CreditUnavailable)
            {
                item.Status = ValidationItemStatuses.Failed;
                item.Error = unlock.Status;
                return;
            }

            var found = unlock.Success && !string.IsNullOrWhiteSpace(unlock.Email);
            var now = DateTime.UtcNow;

            // One credit was deducted by the chain, and only if it produced an
            // address. Counted here so the run reports what it actually spent
            // rather than what it guessed up front.
            if (found)
                job.CreditsCharged += 1;

            if (!byContact.TryGetValue(contact.id, out var row))
            {
                row = new ContactValidation
                {
                    ClientId = job.ClientId,
                    ContactId = contact.id,
                    CreatedAt = now
                };

                _context.contact_validations.Add(row);
                byContact[contact.id] = row;
            }

            var comments = unlock.Status;

            // ZeroBounce suggests a correction for a misspelt domain, and it is
            // the most actionable thing this check ever produces. Appended to
            // the comment rather than written to the contact: a suggestion is
            // the user's to accept, and nothing here writes a guess over an
            // address they gave us.
            //
            // Only for an address this run is actually reporting — the one it
            // found, or the one on file when it found none. A verdict about a
            // candidate some later stage beat is in the admin trace and has no
            // business in the contact's comments.
            if (unlock.Verification is { Checked: true, DidYouMean: { Length: > 0 } didYouMean } &&
                (SameAddressAsSuggested(unlock.Verification.Address, unlock.Email) ||
                 SameAddressAsSuggested(unlock.Verification.Address, contact.email)))
            {
                comments += " Did you mean " + didYouMean + "?";
            }

            // A contact with no address on file gets the discovered one written
            // back. Finding an address and leaving it in a comment where nothing
            // can send to it would waste the lookup, which is the expensive part
            // of this check.
            if (found &&
                string.IsNullOrWhiteSpace(contact.email))
            {
                var (filled, reason) = await FillMissingEmailAsync(
                    contact.id, clientFileIds, unlock.Email, cancellationToken);

                comments = filled
                    ? comments + " It has been saved to this contact."
                    : comments + " " + reason;
            }

            // What the verification stage made of the address, when the
            // preset ran it and it reached a verdict.
            var verdict = unlock.Verification is { Checked: true } reached
                ? reached
                : null;

            // A verification that ran on the address already on the record,
            // because no stage in this preset found a new one. There is nothing
            // to write back and no credit was spent, but the run did learn
            // something about the contact and recording it as a flat
            // "not_found" at 10% would throw that away.
            var verifiedOnFile = verdict is { AddressFrom: "contact" };

            // The cache and Prospeo do not score themselves - they either
            // verified the address or they did not - so a null confidence from
            // those stages means verified, not unknown. A verdict from the
            // verification stage has already been folded into the confidence
            // the unlock reports, so this needs no special case for the found
            // path; the on-file path has no unlock confidence of its own and
            // takes the verdict's.
            row.EmailValidityConfidence =
                found ? unlock.Confidence ?? 98
                : verifiedOnFile ? verdict!.Confidence ?? 10
                : 10;

            row.EmailValidityStatus =
                found ? "found"
                : verifiedOnFile ? "verified_on_file"
                : "not_found";

            row.EmailValiditySource =
                !string.IsNullOrWhiteSpace(unlock.Source) ? unlock.Source
                : verifiedOnFile ? "zerobounce"
                : "none";

            row.EmailValidityComments = comments;
            row.SetSuggestionsJson(
                ValidationCheckTypes.EmailVerification,
                BuildEmailSuggestion(contact, unlock));
            row.EmailCheckedAt = now;
            row.ManualScoresJson = ManualScoreMarks.Clear(
                row.ManualScoresJson, ValidationCheckTypes.EmailVerification);
            row.UpdatedAt = now;

            RecordEmailProgress(job, contact, unlock, found);

            item.Status = ValidationItemStatuses.Completed;
            item.Error = null;
        }

        /// <summary>
        /// Folds one finished lookup into the run's stage pipeline and its four
        /// outcome counts.
        ///
        /// Read from the stage trail the lookup carries rather than inferred
        /// from the answer: "Prospeo was asked and had nothing" and "Prospeo
        /// was never asked" produce the same address and mean opposite things
        /// about where the run is spending its money.
        /// </summary>
        private static void RecordEmailProgress(
            ContactValidationJob job,
            Contact contact,
            UnlockEmailResult unlock,
            bool found)
        {
            var progress = ReadEmailProgress(job);

            foreach (var step in unlock.StageTrail)
            {
                // "credit" is not a source, it is the run running out of
                // money, and "confidence" is a remark about the winner. Neither
                // is a stage, so neither matches and neither is counted.
                var key = EmailEnrichmentStages.FindByTraceName(step.Name)?.Key;

                if (key == null)
                    continue;

                // A list run skips a stage quietly. A flow box that skipped
                // (no LinkedIn URL for Prospeo, say) still sent the contact
                // down its "not found" arrow, and the results graph needs it
                // counted or the arrows out of it would not add up.
                if (step.Outcome == "skipped")
                {
                    if (step.Node != null)
                    {
                        var skippedAt = progress.ForNode(step.Node, key);
                        skippedAt.Checked += 1;
                        skippedAt.Skipped += 1;
                    }

                    continue;
                }

                // A flow run counts per box: verification after the pattern
                // and verification after the paid source are different boxes
                // with different contacts going through them.
                var stage = step.Node != null ? progress.ForNode(step.Node, key) : progress.For(key);
                stage.Checked += 1;

                if (!string.IsNullOrWhiteSpace(step.Detail))
                    stage.LastDetail = step.Detail.Length > 400 ? step.Detail[..400] + "…" : step.Detail;

                switch (step.Verdict)
                {
                    case "risky": stage.Risky += 1; break;
                    case "unknown": stage.Unknown += 1; break;
                    case "undeliverable": stage.Undeliverable += 1; break;
                }

                // The supplier account failed, not the search: it is neither a
                // find nor a hand-off, and the panel says "check health".
                if (step.Health != null)
                {
                    stage.HealthErrors += 1;
                    stage.HealthIssue = step.Health;
                    stage.Tool = step.Tool ?? stage.Tool;
                    continue;
                }

                // For a finder, "hit" is an address found and anything else is
                // a contact handed to the stage behind it. For the verifier the
                // same two columns read as "deliverable" and "not
                // deliverable" — it was asked about a contact either way, and
                // it never hands anybody on. The panel labels them from the
                // stage's kind; here they are just the two counters.
                if (step.Outcome == "hit")
                    stage.Found += 1;
                else
                    stage.PassedOn += 1;
            }

            if (!found)
            {
                progress.NotFound += 1;
            }
            else if (string.IsNullOrWhiteSpace(contact.email))
            {
                progress.NewEmails += 1;
            }
            else if (string.Equals(contact.email.Trim(), unlock.Email.Trim(),
                                   StringComparison.OrdinalIgnoreCase))
            {
                progress.ConfirmedEmails += 1;
            }
            else
            {
                progress.UpdatedEmails += 1;
            }

            WriteEmailProgress(job, progress);
        }

        /// <summary>
        /// The run's progress so far. A row that cannot be read starts again
        /// from nothing rather than stopping the run: these are figures on a
        /// panel, and losing them is not worth failing a paid run over.
        /// </summary>
        private static EmailRunProgress ReadEmailProgress(ContactValidationJob job)
        {
            if (string.IsNullOrWhiteSpace(job.StageProgressJson))
                return new EmailRunProgress();

            try
            {
                return System.Text.Json.JsonSerializer
                    .Deserialize<EmailRunProgress>(job.StageProgressJson) ?? new EmailRunProgress();
            }
            catch (System.Text.Json.JsonException)
            {
                return new EmailRunProgress();
            }
        }

        private static void WriteEmailProgress(ContactValidationJob job, EmailRunProgress progress)
        {
            // In this run's order, so the panel can lay the pipeline out
            // without knowing which stage comes after which. The run's order,
            // not the registry's: a preset that puts Hunter first means the
            // pipeline should be drawn with Hunter first.
            var order = job.Stages;

            progress.Stages = progress.Stages
                .OrderBy(s => EmailEnrichmentStages.NumberIn(order, s.Stage) is var n && n > 0
                    ? n
                    : int.MaxValue)
                .ToList();

            job.StageProgressJson = System.Text.Json.JsonSerializer.Serialize(progress);
        }

        /// <summary>One finished unlock on its way back to the run's thread.</summary>
        private sealed class EmailOutcome
        {
            public Contact Contact { get; init; } = null!;

            /// <summary>Null when the lookup threw or timed out, even after its retry.</summary>
            public UnlockEmailResult? Unlock { get; init; }

            public string? Error { get; init; }
        }

        /// <summary>
        /// Offers the discovered address when it differs from the one on file.
        /// </summary>
        /// <remarks>
        /// Offered rather than written. A contact with no address gets the
        /// discovered one saved automatically, because there is nothing to lose
        /// - but replacing an address someone may have been mailing for a year
        /// is a decision, and a confident search is not the same as a right one.
        ///
        /// Nothing is offered when the addresses match, when the search found
        /// nothing, or when the field was empty and has just been filled in.
        /// </remarks>
        /// <summary>
        /// Whether a verdict was actually about the address being suggested.
        /// With the stages reorderable, verification can have run on a
        /// candidate an even later stage then beat, and quoting that verdict
        /// against the winning address would be a lie.
        /// </summary>
        private static bool SameAddressAsSuggested(string? verified, string? suggested) =>
            !string.IsNullOrWhiteSpace(verified) &&
            !string.IsNullOrWhiteSpace(suggested) &&
            string.Equals(verified.Trim(), suggested.Trim(), StringComparison.OrdinalIgnoreCase);

        private static string? BuildEmailSuggestion(Contact contact, UnlockEmailResult unlock)
        {
            var stored = contact.email?.Trim();
            var found = unlock.Email?.Trim();

            if (string.IsNullOrWhiteSpace(stored) || string.IsNullOrWhiteSpace(found))
                return null;

            if (string.Equals(stored, found, StringComparison.OrdinalIgnoreCase))
                return null;

            // Which stage actually answered. Worth naming: an address found
            // in primary sources and one proposed by an online search this
            // minute deserve different amounts of trust from whoever is
            // deciding whether to accept the correction.
            //
            // Named by the stage, not by the supplier standing behind it. The
            // person reading this is deciding whether to overwrite an address
            // in their own database, and "Hunter" is not a fact about their
            // data.
            var foundBy = EmailEnrichmentStages.FindByTraceName(unlock.Source);

            var source = foundBy == null
                ? "The email search"
                : "The " + foundBy.SentenceName + " stage";

            var confidence = unlock.Confidence is int score
                ? $" It is {score}% confident."
                : "";

            // The verification stage's verdict on the address being offered.
            // The single most useful sentence on a suggestion: "accept this
            // correction" and "accept this correction, and it is deliverable"
            // are not the same offer.
            var verified = unlock.Verification is { Checked: true } verdict &&
                           SameAddressAsSuggested(verdict.Address, found)
                ? " " + verdict.Summary
                : "";

            return ValidationSuggestionJson.Serialize(new[]
            {
                new ValidationSuggestionDto
                {
                    Id = "s0",
                    Field = ValidationSuggestionFields.Email,
                    Current = stored,
                    Suggested = found,
                    Reason = $"{source} returned this address for this person " +
                             $"instead of the one on file.{confidence}{verified}",
                    Status = ValidationSuggestionStatuses.Pending
                }
            });
        }

        /// <summary>
        /// Writes a discovered address onto a contact that had none.
        ///
        /// Refuses if another of the client's contacts already holds it: the
        /// whole product keys on address uniqueness per client, and a lookup
        /// that quietly created a duplicate would be worse than one that found
        /// nothing. The contact is re-read tracked because the run loads its
        /// contacts read-only.
        /// </summary>
        private async Task<(bool Filled, string Reason)> FillMissingEmailAsync(
            int contactId,
            List<int> clientFileIds,
            string discovered,
            CancellationToken cancellationToken)
        {
            var email = discovered.Trim();

            var duplicate = await _context.contacts
                .AsNoTracking()
                .AnyAsync(c => c.id != contactId &&
                               c.email != null &&
                               c.email.ToLower() == email.ToLower() &&
                               c.DataFileId.HasValue &&
                               clientFileIds.Contains(c.DataFileId.Value),
                    cancellationToken);

            if (duplicate)
                return (false, "It was not saved: another contact already holds this address.");

            var tracked = await _context.contacts
                .FirstOrDefaultAsync(c => c.id == contactId, cancellationToken);

            if (tracked == null)
                return (false, "It could not be saved: the contact no longer exists.");

            // Re-checked on the tracked row in case something else filled the
            // field while the lookup was in flight.
            if (!string.IsNullOrWhiteSpace(tracked.email))
                return (false, "It was not saved: an address was added to this contact meanwhile.");

            tracked.email = email;
            tracked.updated_at = DateTime.UtcNow;

            return (true, "");
        }

        // =================================================================
        // Mapping
        // =================================================================

        /// <summary>
        /// The job as the panel reads it. Suppliers are named in health
        /// messages for an admin only.
        /// </summary>
        public static ValidationJobDto ToDto(ContactValidationJob job, bool isAdmin)
        {
            var dto = ToDto(job);

            foreach (var stage in dto.StageProgress.Where(s => s.HealthErrors > 0))
                stage.HealthMessage = StageHealthIssues.Message(stage.Stage, ToolFor(job, stage), isAdmin);

            // What the stage last said about a contact: the quickest way for an
            // admin to see why a box keeps answering "no". Admins only, because
            // it can name a supplier.
            if (isAdmin)
            {
                foreach (var stage in dto.StageProgress)
                    stage.LastDetail = RowFor(job, stage)?.LastDetail;
            }

            dto.HealthWarnings = ReadEmailProgress(job).Stages
                .Where(s => s.HealthErrors > 0)
                .GroupBy(s => s.Stage)
                .Select(group => new StageHealthWarningDto
                {
                    Stage = group.Key,
                    Count = group.Sum(s => s.HealthErrors),
                    Issue = group.Last().HealthIssue,
                    Message = StageHealthIssues.Message(
                        group.Key, group.Select(s => s.Tool).LastOrDefault(t => t != null), isAdmin),
                    Detail = isAdmin ? StageHealthIssues.Describe(group.Last().HealthIssue) : null
                })
                .ToList();

            return dto;
        }

        private static string? ToolFor(ContactValidationJob job, EmailStageProgressDto stage) =>
            RowFor(job, stage)?.Tool;

        private static EmailStageProgress? RowFor(ContactValidationJob job, EmailStageProgressDto stage) =>
            ReadEmailProgress(job).Stages
                .FirstOrDefault(s => stage.Node != null ? s.Node == stage.Node : s.Stage == stage.Stage && s.Node == null);

        public static ValidationJobDto ToDto(ContactValidationJob job) => new()
        {
            TargetFields = ReadTargetFields(job.TargetFieldsJson),
            Instructions = job.Instructions,
            Id = job.Id,
            CheckType = job.CheckType,
            Status = job.Status,
            BriefId = job.BriefId,
            ModelName = job.ModelName,
            Provider = job.Provider,
            ContactCount = job.ContactCount,
            ProcessedCount = job.ProcessedCount,
            FailedCount = job.FailedCount,
            InputTokens = job.InputTokens,
            CachedTokens = job.CachedTokens,
            OutputTokens = job.OutputTokens,
            TotalTokens = job.TotalTokens,
            WebSearchCalls = job.WebSearchCalls,
            CalculatedCost = job.CalculatedCost,
            CreditsCharged = job.CreditsCharged,
            ElapsedMs = job.ElapsedMs,
            ErrorMessage = job.ErrorMessage,
            CreatedAt = job.CreatedAt,
            StartedAt = job.StartedAt,
            CompletedAt = job.CompletedAt,

            // Only an email run has these. Reading them for the others would
            // report all four stages on a check that has none, because an
            // absent stage list means "all" everywhere else.
            Stages = job.CheckType == ValidationCheckTypes.EmailVerification
                ? job.Stages
                : new List<string>(),

            StageProgress = EmailProgressDtos(job),

            UsesFlow = job.CheckType == ValidationCheckTypes.EmailVerification &&
                       !string.IsNullOrWhiteSpace(job.FlowJson),

            // The flow the run followed, so the panel can draw the results on
            // it: boxes, arrows and endings exactly as they were at run time,
            // even if the preset has been edited since.
            Flow = job.CheckType == ValidationCheckTypes.EmailVerification ? job.Flow : null,

            NewEmailCount = ReadEmailProgress(job).NewEmails,
            UpdatedEmailCount = ReadEmailProgress(job).UpdatedEmails,
            ConfirmedEmailCount = ReadEmailProgress(job).ConfirmedEmails,
            NotFoundCount = ReadEmailProgress(job).NotFound,

            // A run that has ended has nobody in flight, whatever the last
            // save managed to write before the process went away.
            InProgressCount = RunHasEnded(job) ? 0 : ReadEmailProgress(job).InProgress
        };

        /// <summary>
        /// Whether the run is over. Read from the status rather than from the
        /// DTO's own IsFinished, which does not exist yet at the point the
        /// DTO is being built.
        /// </summary>
        private static bool RunHasEnded(ContactValidationJob job) =>
            job.Status == ValidationJobStatuses.Completed ||
            job.Status == ValidationJobStatuses.Partial ||
            job.Status == ValidationJobStatuses.Failed ||
            job.Status == ValidationJobStatuses.Cancelled;

        /// <summary>The run's stage pipeline, in run order, for the panel.</summary>
        private static List<EmailStageProgressDto> FlowProgressDtos(
            ContactValidationJob job,
            EmailEnrichmentFlow flow,
            EmailRunProgress progress)
        {
            var byId = flow.Nodes
                .Where(n => !string.IsNullOrEmpty(n.Id))
                .GroupBy(n => n.Id)
                .ToDictionary(g => g.Key, g => g.First());

            // Breadth-first from Start, as the editor numbers its boxes.
            var order = new List<EmailFlowNode>();
            var seen = new HashSet<string>();
            var queue = new Queue<string>();
            if (!string.IsNullOrEmpty(flow.Start)) queue.Enqueue(flow.Start);

            while (queue.Count > 0)
            {
                var id = queue.Dequeue();
                if (!seen.Add(id) || !byId.TryGetValue(id, out var node)) continue;
                if (node.Type == EmailFlowNodeTypes.Stage) order.Add(node);
                if (!string.IsNullOrEmpty(node.OnYes)) queue.Enqueue(node.OnYes);
                if (!string.IsNullOrEmpty(node.OnNo)) queue.Enqueue(node.OnNo);
            }

            var number = order
                .Select((node, index) => (node.Id, Number: index + 1))
                .ToDictionary(x => x.Id, x => x.Number);

            string ExitName(EmailFlowNode node, bool yes) =>
                EmailEnrichmentStages.IsVerifier(node.Stage)
                    ? (yes ? "valid" : "not valid")
                    : (yes ? "found" : "not found");

            return order
                .Select(node =>
                {
                    var row = progress.Stages.FirstOrDefault(s => s.Node == node.Id);

                    // The boxes that lead here, by number: "after 1 · Known
                    // email pattern (found)".
                    var from = order
                        .Where(p => p.OnYes == node.Id || p.OnNo == node.Id)
                        .Select(p => number[p.Id] + " · " + EmailEnrichmentStages.LabelOf(p.Stage) +
                                     " (" + ExitName(p, p.OnYes == node.Id) + ")")
                        .ToList();

                    return new EmailStageProgressDto
                    {
                        Stage = node.Stage ?? "",
                        Node = node.Id,
                        Number = number[node.Id],
                        After = flow.Start == node.Id
                            ? "Start"
                            : from.Count > 0 ? string.Join(", ", from) : null,
                        Kind = EmailEnrichmentStages.IsVerifier(node.Stage) ? "verifier" : "finder",
                        Checked = row?.Checked ?? 0,
                        Found = row?.Found ?? 0,
                        PassedOn = row?.PassedOn ?? 0,
                        HealthErrors = row?.HealthErrors ?? 0,
                        Skipped = row?.Skipped ?? 0,
                        Risky = row?.Risky ?? 0,
                        Unknown = row?.Unknown ?? 0,
                        Undeliverable = row?.Undeliverable ?? 0,
                        HealthIssue = row?.HealthIssue,
                        InProgress = RunHasEnded(job) ? 0 : row?.InProgress ?? 0
                    };
                })
                .ToList();
        }

        private static List<EmailStageProgressDto> EmailProgressDtos(ContactValidationJob job)
        {
            if (job.CheckType != ValidationCheckTypes.EmailVerification)
                return new List<EmailStageProgressDto>();

            var progress = ReadEmailProgress(job);

            // A flow run: one row per box, numbered the way the editor numbers
            // them (following the arrows from Start), each saying which box
            // and exit leads into it.
            if (job.Flow is { } flow)
                return FlowProgressDtos(job, flow, progress);

            // Every stage the run is using, not only the ones reached so far,
            // so the pipeline is laid out from the first save rather than
            // appearing a box at a time.
            return job.Stages
                .Select(stage =>
                {
                    var row = progress.Stages.FirstOrDefault(s => s.Stage == stage);

                    return new EmailStageProgressDto
                    {
                        Stage = stage,

                        // Its position in this run, which is what the panel
                        // shows. A reordered preset makes the registry's own
                        // numbering the wrong answer.
                        Number = EmailEnrichmentStages.NumberIn(job.Stages, stage),

                        // So the panel can label the two counters: a finder
                        // passes contacts on, a verifier does not.
                        Kind = EmailEnrichmentStages.IsVerifier(stage) ? "verifier" : "finder",
                        Checked = row?.Checked ?? 0,
                        Found = row?.Found ?? 0,
                        PassedOn = row?.PassedOn ?? 0,
                        HealthErrors = row?.HealthErrors ?? 0,
                        Skipped = row?.Skipped ?? 0,
                        Risky = row?.Risky ?? 0,
                        Unknown = row?.Unknown ?? 0,
                        Undeliverable = row?.Undeliverable ?? 0,
                        HealthIssue = row?.HealthIssue,
                        InProgress = RunHasEnded(job) ? 0 : row?.InProgress ?? 0
                    };
                })
                .ToList();
        }
    }
}
