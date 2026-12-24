namespace PitchGenApi.Model.DTOs
{
    // ------------------------------------------------------------ briefs

    public sealed class ContactFitBriefDto
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";

        /// <summary>What the brief is for, shown to the user beside it.</summary>
        public string? Description { get; set; }

        /// <summary>Shared with every account; only an admin may change it.</summary>
        public bool IsSystem { get; set; }

        public string BriefText { get; set; } = "";
        public bool IsDefault { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }

    public sealed class SaveContactFitBriefDto
    {
        /// <summary>Omitted or 0 creates a new brief.</summary>
        public int Id { get; set; }
        public int ClientId { get; set; }
        public string Name { get; set; } = "";
        public string? Description { get; set; }

        /// <summary>
        /// A request, not the decision: the controller refuses it for anyone
        /// but an admin.
        /// </summary>
        public bool IsSystem { get; set; }

        public string BriefText { get; set; } = "";
        public bool IsDefault { get; set; }
        public string? UpdatedBy { get; set; }
    }

    // ------------------------------------------------------------ presets

    /// <summary>
    /// A saved set of enhancement columns and an instruction, as the enrich
    /// panel lists them. The keys come back as an array rather than the stored
    /// JSON string, so the panel never has to parse anything.
    /// </summary>
    public sealed class EnrichmentPresetDto
    {
        public int Id { get; set; }

        /// <summary>
        /// The check this preset configures: data_enhancement or
        /// data_integrity. Sent so a panel holding both lists can tell them
        /// apart without having asked for one of them.
        /// </summary>
        public string CheckType { get; set; } = ValidationCheckTypes.DataEnhancement;

        /// <summary>
        /// What the preset holds: enrichment, a column selection, or insights,
        /// a research question. A different axis to <see cref="CheckType"/>,
        /// which says which run reads it.
        /// </summary>
        public string PresetType { get; set; } = "enrichment";

        /// <summary>
        /// Insights only: whether the question is about the contact or about
        /// their organisation.
        /// </summary>
        public string? ResearchScope { get; set; }

        /// <summary>Insights only: where the answer is written.</summary>
        public string? DestinationAttribute { get; set; }

        public string Name { get; set; } = "";

        /// <summary>What the preset does, shown to the user beside it.</summary>
        public string? Description { get; set; }

        /// <summary>Maintained by an admin and shared by every account.</summary>
        public bool IsSystem { get; set; }

        public List<string> Fields { get; set; } = new();
        public string? Instructions { get; set; }

        /// <summary>Whether runs from this preset keep the values they replace.</summary>
        public bool KeepOriginal { get; set; } = true;

        public bool IsDefault { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }

    public sealed class SaveEnrichmentPresetDto
    {
        /// <summary>Omitted or 0 creates a new preset.</summary>
        public int Id { get; set; }

        /// <summary>
        /// Which check the new preset is for. Omitted means enrichment, which
        /// is what every preset was before the integrity check had any. Read
        /// only when creating: an existing preset keeps the check it was
        /// written for, so a save can never move one between dropdowns.
        /// </summary>
        public string? CheckType { get; set; }

        /// <summary>
        /// What the new preset holds: <c>enrichment</c> or <c>insights</c>.
        /// Omitted means enrichment, which is what every preset was before
        /// insights had any. Read only when creating, for the same reason
        /// <see cref="CheckType"/> is: an existing preset keeps the kind it
        /// was written for, so a save can never turn one into the other.
        /// </summary>
        public string? PresetType { get; set; }

        /// <summary>
        /// Insights only: <c>contact</c> or <c>organisation</c>. Anything else
        /// is stored as organisation.
        /// </summary>
        public string? ResearchScope { get; set; }

        /// <summary>
        /// Insights only, and required there: the attribute the answer is
        /// written to.
        /// </summary>
        public string? DestinationAttribute { get; set; }

        /// <summary>
        /// The account saving the preset. A system preset is stored without
        /// one, but this is still required: it is the account the server
        /// checks for admin rights.
        /// </summary>
        public int ClientId { get; set; }

        public string Name { get; set; } = "";
        public string? Description { get; set; }

        /// <summary>
        /// Save it as a system preset, for every account. Refused unless the
        /// client making the call is an admin.
        /// </summary>
        public bool IsSystem { get; set; }

        public List<string> Fields { get; set; } = new();
        public string? Instructions { get; set; }
        public bool KeepOriginal { get; set; } = true;
        public bool IsDefault { get; set; }
        public string? UpdatedBy { get; set; }
    }

    // ------------------------------------------------------------ running

    public sealed class RunValidationRequestDto
    {
        public int ClientId { get; set; }

        /// <summary>One of <see cref="ValidationCheckTypes"/>.</summary>
        public string CheckType { get; set; } = "";

        public List<int> ContactIds { get; set; } = new();

        /// <summary>Required for contact fit, ignored otherwise.</summary>
        public int? BriefId { get; set; }

        /// <summary>
        /// The columns the run should work on: contact column keys such as
        /// <c>job_title</c>, and <c>custom:17</c> for a custom attribute.
        ///
        /// Required by Customisable Data Enhancement, which has no subject
        /// without them. Optional for the Data Integrity check, where they
        /// narrow what it inspects and may correct - sending none means the
        /// whole record. Custom attributes are dropped for that check: it
        /// judges the standard record, not the account's own columns. The
        /// other three checks ignore the list.
        /// </summary>
        public List<string> Fields { get; set; } = new();

        /// <summary>
        /// Which email search stages to run, from the preset the Enrich panel
        /// was started with. Only read by the email check; empty means all
        /// four, which is what every email run did before presets existed.
        /// </summary>
        public List<string> Stages { get; set; } = new();

        /// <summary>
        /// The preset's branching flow, when it has one. Only read by the
        /// email check. When sent, the run follows it and <see cref="Stages"/>
        /// is worked out from it.
        /// </summary>
        public PitchGenApi.Model.EmailEnrichmentFlow? Flow { get; set; }

        /// <summary>
        /// The email preset the run was started with. When sent, the server
        /// reads the preset's own flow and stages rather than trusting what
        /// the panel happened to have loaded, so a flow preset always runs as
        /// its saved flow.
        /// </summary>
        public int? EmailPresetId { get; set; }

        /// <summary>
        /// What the user wants done, in their own words. Optional - the saved
        /// prompt already says how to behave; this says what to look for.
        /// </summary>
        public string? Instructions { get; set; }

        /// <summary>
        /// Keep a copy of every value this run's suggestions replace, under an
        /// "Original ..." column. Only meaningful for the enhancement check,
        /// which is the one that overwrites columns the user chose.
        ///
        /// Defaults to true so an older client, or a caller that omits the
        /// field, preserves originals: losing a value because a flag was not
        /// sent is not a failure the user could have seen coming.
        /// </summary>
        public bool PreserveOriginals { get; set; } = true;

        public string? RequestedBy { get; set; }
    }

    /// <summary>
    /// One column the enhancement picker can offer, as the run panel lists
    /// them. The custom attributes are the client's own, so this is built per
    /// client rather than being a constant the browser could hold.
    /// </summary>
    public sealed class EnhancementFieldDto
    {
        public string Key { get; set; } = "";
        public string Label { get; set; } = "";
        public string Description { get; set; } = "";
        public bool IsCustom { get; set; }
        public int? CustomFieldId { get; set; }
        public string? FieldType { get; set; }
        public List<string> Options { get; set; } = new();
    }

    /// <summary>
    /// What the run panel and the progress bar read. The cost fields are
    /// filled in as the job runs, so the same shape serves both the initial
    /// "queued" reply and every poll after it.
    /// </summary>
    public sealed class ValidationJobDto
    {
        public int Id { get; set; }
        public string CheckType { get; set; } = "";
        public string Status { get; set; } = "";
        public int? BriefId { get; set; }
        public string? ModelName { get; set; }
        public string? Provider { get; set; }

        /// <summary>
        /// The columns a Customisable Data Enhancement run was pointed at, and
        /// the sentence the user added. Empty for every other check. The run
        /// log reads them, so a past run can say what it was asked to do rather
        /// than only what it cost.
        /// </summary>
        public List<string> TargetFields { get; set; } = new();
        public string? Instructions { get; set; }

        public int ContactCount { get; set; }
        public int ProcessedCount { get; set; }
        public int FailedCount { get; set; }

        public int InputTokens { get; set; }
        public int CachedTokens { get; set; }
        public int OutputTokens { get; set; }
        public int TotalTokens { get; set; }
        public int WebSearchCalls { get; set; }

        public decimal CalculatedCost { get; set; }
        public int CreditsCharged { get; set; }
        public int ElapsedMs { get; set; }

        /// <summary>
        /// How this run's scores are spread, for the panel's progress tiles:
        /// at or above the passing mark, below it, and finished but carrying no
        /// score at all. Filled only by the single-job endpoint the panel polls
        /// — the run log lists fifty at a time and does not pay for the count.
        /// </summary>
        public int HighScoreCount { get; set; }
        public int LowScoreCount { get; set; }
        public int InconclusiveCount { get; set; }

        /// <summary>
        /// The same run counted the way an enrichment run is read: how many
        /// contacts came back with something to change, and how many had what
        /// was already on the record confirmed. A validate run scores; an
        /// enrich run proposes, so "70 and above" is not the question being
        /// asked of it.
        /// </summary>
        public int ProposedUpdateCount { get; set; }
        public int ConfirmedCount { get; set; }

        /// <summary>
        /// An email run only: which stages it is running, and what each has
        /// done so far. Empty for every other check, and for an email run
        /// queued before stages were recorded.
        /// </summary>
        public List<string> Stages { get; set; } = new();
        public List<EmailStageProgressDto> StageProgress { get; set; } = new();

        /// <summary>True when this email run follows a preset's branching flow rather than its stage list.</summary>
        public bool UsesFlow { get; set; }

        /// <summary>
        /// Stages that hit a supplier account problem during the run, one entry
        /// per stage. Kept apart from "no email found", which is about contacts.
        /// </summary>
        public List<StageHealthWarningDto> HealthWarnings { get; set; } = new();

        /// <summary>
        /// The branching flow this run followed, as it was when the run was
        /// queued. Null for a list run. The panel draws the results on it.
        /// </summary>
        public PitchGenApi.Model.EmailEnrichmentFlow? Flow { get; set; }

        /// <summary>
        /// The four outcomes an email run is read by: an address for someone
        /// who had none, a different address for someone who had one, the
        /// address on file found again, and nobody found at all.
        /// </summary>
        public int NewEmailCount { get; set; }
        public int UpdatedEmailCount { get; set; }
        public int ConfirmedEmailCount { get; set; }
        public int NotFoundCount { get; set; }

        /// <summary>
        /// Contacts dispatched to the search and not yet back. Zero on a run
        /// that has ended, whether it finished or was stopped.
        /// </summary>
        public int InProgressCount { get; set; }

        public string? ErrorMessage { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? StartedAt { get; set; }
        public DateTime? CompletedAt { get; set; }

        public bool IsFinished =>
            Status == ValidationJobStatuses.Completed ||
            Status == ValidationJobStatuses.Partial ||
            Status == ValidationJobStatuses.Failed ||
            // Stopped on purpose. "Cancelling" is deliberately absent: the run
            // is still going until it notices, and the panel must keep polling
            // or it would stop watching a run that is still writing scores.
            Status == ValidationJobStatuses.Cancelled;
    }

    /// <summary>One stage of an email run, as the panel's pipeline reads it.</summary>
    public sealed class EmailStageProgressDto
    {
        public string Stage { get; set; } = "";

        /// <summary>In a flow run, the box this row counts. Null for a list run.</summary>
        public string? Node { get; set; }

        /// <summary>
        /// In a flow run, what leads into this box: "Start", or the numbered
        /// boxes and exits whose arrows point here.
        /// </summary>
        public string? After { get; set; }

        /// <summary>
        /// Its 1-based position in <em>this run</em>. Presets reorder the
        /// pipeline, so the same stage is number 3 in one run and number 1 in
        /// the next.
        /// </summary>
        public int Number { get; set; }

        /// <summary>
        /// "finder" or "verifier". The panel needs it to label the counters
        /// below: a finder hands on the contacts it could not place, and a
        /// verifier has nobody to hand them to — it simply says the address is
        /// no good.
        /// </summary>
        public string Kind { get; set; } = "finder";

        public int Checked { get; set; }

        /// <summary>Addresses found, or — for a verifier — found deliverable.</summary>
        public int Found { get; set; }

        /// <summary>Contacts handed to the stage behind it, or found not deliverable.</summary>
        public int PassedOn { get; set; }

        /// <summary>Contacts sitting in this stage right now.</summary>
        public int InProgress { get; set; }

        /// <summary>Contacts the stage could not check because of its supplier account.</summary>
        public int HealthErrors { get; set; }

        /// <summary>Flow boxes: contacts the box could not ask about (no LinkedIn URL, no key). They took the "not found" arrow.</summary>
        public int Skipped { get; set; }

        /// <summary>out_of_credits, invalid_key, key_or_credits, rate_limited, no_access or unavailable.</summary>
        public string? HealthIssue { get; set; }

        /// <summary>
        /// "Please check health of Email verification", with the supplier in
        /// brackets for an admin. Null when the stage had no account problem.
        /// </summary>
        public string? HealthMessage { get; set; }

        /// <summary>Verification only: not-deliverable split into risky (catch-all), unknown and undeliverable.</summary>
        public int Risky { get; set; }

        public int Unknown { get; set; }

        public int Undeliverable { get; set; }

        /// <summary>What the latest contact through this stage got told. Admins only.</summary>
        public string? LastDetail { get; set; }
    }

    /// <summary>One stage of a run that hit a supplier account problem.</summary>
    public sealed class StageHealthWarningDto
    {
        public string Stage { get; set; } = "";

        /// <summary>How many contacts it could not check.</summary>
        public int Count { get; set; }

        public string? Issue { get; set; }

        /// <summary>"Please check health of …", supplier in brackets for an admin.</summary>
        public string Message { get; set; } = "";

        /// <summary>What went wrong with the account. Admins only; null for others.</summary>
        public string? Detail { get; set; }
    }

    // ------------------------------------------------------------ results

    /// <summary>
    /// One contact's validation state, in the shape the grid columns and the
    /// contact profile panel both read.
    /// </summary>
    public sealed class ContactValidationDto
    {
        public int ContactId { get; set; }

        public int? ContactFitConfidence { get; set; }
        public string? ContactFitComments { get; set; }
        public int? ContactFitBriefId { get; set; }
        public DateTime? ContactFitCheckedAt { get; set; }

        public int? DataIntegrityConfidence { get; set; }
        public string? DataIntegrityComments { get; set; }
        public DateTime? DataIntegrityCheckedAt { get; set; }

        public int? LiveContactConfidence { get; set; }
        public string? LiveContactComments { get; set; }
        public DateTime? LiveContactCheckedAt { get; set; }

        public int? EmailValidityConfidence { get; set; }
        public string? EmailValidityStatus { get; set; }
        public string? EmailValiditySource { get; set; }
        public string? EmailValidityComments { get; set; }
        public DateTime? EmailCheckedAt { get; set; }

        public int? DataEnhancementConfidence { get; set; }
        public string? DataEnhancementComments { get; set; }
        public DateTime? DataEnhancementCheckedAt { get; set; }

        public List<ValidationSourceDto> Sources { get; set; } = new();

        /// <summary>
        /// The corrections each check offered for this contact, with where each
        /// one has got to.
        ///
        /// Kept per check rather than merged, because accepting one has to name
        /// the check it came from — the ids are only unique within a list — and
        /// because the grid shows each check's corrections beside its own score.
        /// </summary>
        public List<ValidationSuggestionDto> ContactFitSuggestions { get; set; } = new();
        public List<ValidationSuggestionDto> DataIntegritySuggestions { get; set; } = new();
        public List<ValidationSuggestionDto> LiveContactSuggestions { get; set; } = new();
        public List<ValidationSuggestionDto> EmailValiditySuggestions { get; set; } = new();
        public List<ValidationSuggestionDto> DataEnhancementSuggestions { get; set; } = new();

        public bool IsVerified { get; set; }
        public DateTime? VerifiedAt { get; set; }
        public string? VerifiedBy { get; set; }

        /// <summary>
        /// Which of the four scores above were set by hand rather than earned,
        /// keyed by check type. A score with no entry here came from a run.
        /// </summary>
        public Dictionary<string, ManualScoreMark> ManualScores { get; set; } = new();
    }

    public sealed class ValidationSourceDto
    {
        public string Label { get; set; } = "";
        public string Url { get; set; } = "";
    }

    /// <summary>
    /// One correction the Data Integrity check offered: what the record says
    /// now, what it should say, and why.
    ///
    /// Stored as JSON on the validation row rather than as its own table
    /// because a suggestion has no life of its own — it belongs to one check
    /// result, it is replaced wholesale the next time that check runs, and the
    /// grid always reads it beside the score it came from.
    /// </summary>
    public sealed class ValidationSuggestionDto
    {
        /// <summary>
        /// Stable within one check result. Accept posts this back, so the
        /// server applies the suggestion the user actually clicked rather than
        /// the one that happens to sit at that index now.
        /// </summary>
        public string Id { get; set; } = "";

        /// <summary>
        /// A key from <see cref="ValidationSuggestionFields"/> - or, for the
        /// enhancement check, any column that run was pointed at, including
        /// <c>custom:17</c> for a custom attribute.
        /// </summary>
        public string Field { get; set; } = "";

        /// <summary>
        /// What that column is called on screen, stored with the suggestion
        /// rather than looked up when it is shown.
        ///
        /// Only the enhancement check sets it, and only because its fields can
        /// be the client's own attributes: <c>custom:17</c> means nothing to a
        /// grid cell, and making every cell load the client's field definitions
        /// to render a label would be a request per grid for a string the run
        /// already knew. Null everywhere else, where the label is compiled in.
        /// </summary>
        public string? Label { get; set; }

        /// <summary>The value as the check saw it — shown as the "from" side of the diff.</summary>
        public string? Current { get; set; }

        public string Suggested { get; set; } = "";

        /// <summary>The evidence line. The prompt requires one; a suggestion without it is dropped.</summary>
        public string? Reason { get; set; }

        /// <summary>pending | accepted | dismissed</summary>
        public string Status { get; set; } = ValidationSuggestionStatuses.Pending;

        public DateTime? ResolvedAt { get; set; }
        public string? ResolvedBy { get; set; }
    }

    /// <summary>
    /// Sets one check's score to 100 by hand.
    ///
    /// Separate from <see cref="MarkVerifiedRequestDto"/>, which is a statement
    /// about the whole contact and raises every check that has run. This is the
    /// narrower one: the user disagrees with a single verdict and is overruling
    /// just that, leaving the other three checks saying what they found.
    /// </summary>
    public sealed class VerifyScoreRequestDto
    {
        public int ClientId { get; set; }
        public int ContactId { get; set; }
        /// <summary>A key from <see cref="ValidationCheckTypes"/>.</summary>
        public string CheckType { get; set; } = "";
        public string? VerifiedBy { get; set; }
    }

    /// <summary>
    /// One check, many contacts — the bulk update panel's override. The
    /// mirror image of <see cref="MarkVerifiedRequestDto"/>, which is many
    /// checks on one contact at a time.
    /// </summary>
    public sealed class VerifyScoresRequestDto
    {
        public int ClientId { get; set; }
        public List<int> ContactIds { get; set; } = new();
        /// <summary>A key from <see cref="ValidationCheckTypes"/>.</summary>
        public string CheckType { get; set; } = "";
        public string? VerifiedBy { get; set; }
    }

    public sealed class ResolveSuggestionRequestDto
    {
        public int ClientId { get; set; }
        public int ContactId { get; set; }
        /// <summary>
        /// Which check's corrections this belongs to. Suggestion ids are only
        /// unique within one check's list, so without it "s0" is ambiguous
        /// across the four.
        /// </summary>
        public string CheckType { get; set; } = ValidationCheckTypes.DataIntegrity;
        public string SuggestionId { get; set; } = "";
        public string? ResolvedBy { get; set; }
    }

    /// <summary>
    /// Accept every pending correction one check holds, across many contacts.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="ResolveSuggestionRequestDto"/> because the
    /// axis is different: that one names a single contact and, usually, a
    /// single suggestion, while this one names a selection and no suggestion
    /// at all. A user who has read one run's proposals down a column is making
    /// one decision about the whole selection, and sending it as one request
    /// is what keeps it one decision rather than a few hundred round trips.
    /// </remarks>
    public sealed class AcceptAllSuggestionsBulkRequestDto
    {
        public int ClientId { get; set; }
        public List<int> ContactIds { get; set; } = new();
        public string CheckType { get; set; } = ValidationCheckTypes.DataEnhancement;
        public string? ResolvedBy { get; set; }
    }

    public sealed class MarkVerifiedRequestDto
    {
        public int ClientId { get; set; }
        public List<int> ContactIds { get; set; } = new();
        public bool IsVerified { get; set; } = true;
        public string? VerifiedBy { get; set; }
    }

    // ------------------------------------------- model wire format (parsing)

    /// <summary>
    /// One object out of the JSON array a check returns.
    ///
    /// Every score field of every check is declared here and all are optional,
    /// because the three checks return different keys and a model occasionally
    /// answers with the wrong one. Parsing them all and picking the field the
    /// running check asked for is more forgiving than three near-identical
    /// classes, and a stray extra key costs nothing.
    /// </summary>
    public sealed class ValidationResultItemDto
    {
        public string? ID { get; set; }

        public int? ContactFitConfidence { get; set; }
        public string? ContactFitComments { get; set; }

        public int? DataIntegrityConfidence { get; set; }
        public string? DataIntegrityComments { get; set; }

        public int? LiveContactValidityConfidence { get; set; }
        public string? LiveContactValidityComments { get; set; }

        public int? DataEnhancementConfidence { get; set; }
        public string? DataEnhancementComments { get; set; }

        public List<ValidationSourceDto>? Sources { get; set; }

        /// <summary>
        /// Field corrections the running check offered. Already filtered to the
        /// fields that check may write, so anything still here names a column
        /// the Accept endpoint is allowed to change.
        /// </summary>
        public List<ValidationSuggestionDto>? Suggestions { get; set; }

        /// <summary>
        /// The company classification the model established while judging this
        /// contact, cached so the next run at the same employer need not search
        /// again. Only contact fit asks for it.
        /// </summary>
        public string? CompanyClassification { get; set; }
    }
}
