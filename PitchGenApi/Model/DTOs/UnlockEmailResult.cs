namespace PitchGenApi.Model.DTOs
{
    /// <summary>
    /// One stage of an email search and how it ended: "hit", "miss", "error"
    /// or "skipped". The small, safe half of a stage diagnostic.
    /// </summary>
    public sealed class UnlockStageOutcome
    {
        public string Name { get; set; } = "";
        public string Outcome { get; set; } = "";

        /// <summary>
        /// In a flow run, the id of the box this step ran in. The same stage
        /// can sit in several boxes (verification after each source), and the
        /// run's progress is counted per box so it matches the drawing.
        /// </summary>
        public string? Node { get; set; }

        /// <summary>
        /// Set when this step failed because of the supplier account rather
        /// than the contact. One of StageHealthIssues.
        /// </summary>
        public string? Health { get; set; }

        /// <summary>
        /// The supplier behind a health error. Kept in-process for the bulk run
        /// (which shows it to admins only) and never serialised, because this
        /// trail goes to every caller and suppliers are named to admins only.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string? Tool { get; set; }

        /// <summary>
        /// The verification step's reading: deliverable, risky, undeliverable,
        /// unknown or not_checked. In-process only, for the bulk run's tally.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string? Verdict { get; set; }

        /// <summary>
        /// What the step said about this contact. In-process only: the bulk run
        /// keeps the latest one per box for admins to read.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string? Detail { get; set; }
    }

    public class UnlockEmailResult
    {
        public string? ContactID { get; init; }
        public bool Success { get; init; }
        public string Email { get; init; } = string.Empty;
        public string Status { get; init; } = string.Empty;
        public string Source { get; init; } = string.Empty;

        /// <summary>
        /// A trace of the unlock, attached only when the caller is an admin.
        /// Null for everyone else - it carries the raw prompt and raw model
        /// output, so it must never reach a normal client.
        /// </summary>
        public UnlockDiagnostics? Diagnostics { get; set; }

        /// <summary>
        /// True when this answer came out of the 30-day cache, so the extension
        /// should offer the "look it up again from other sources" checkbox. False
        /// once Prospeo or the AI fallback has actually been asked.
        /// </summary>
        public bool CanRetryFromOtherSources { get; set; }

        /// <summary>
        /// Which stages ran and what each one did — "cache: miss", "prospeo:
        /// hit" — and nothing else.
        ///
        /// Separate from <see cref="Diagnostics"/>, and always filled in,
        /// because a bulk run needs to count what each stage achieved while
        /// having no business holding the raw prompt and model reply that the
        /// trace carries. Two names for the same events, one of which is safe
        /// to keep.
        /// </summary>
        public List<UnlockStageOutcome> StageTrail { get; set; } = new();

        /// <summary>
        /// One line per stage that could not run because of its supplier
        /// account: "Please check health of Email verification", with the
        /// supplier in brackets for an admin. Empty when every stage was fine,
        /// and separate from "no email found", which is about the contact.
        /// </summary>
        public List<string> HealthWarnings { get; set; } = new();

        /// <summary>
        /// The address the cache held before this unlock. Set only on a forced
        /// refresh, so the extension can show what the fresh lookup replaced.
        /// </summary>
        public string? PreviousEmail { get; set; }

        /// <summary>
        /// The employer the search turned up along the way, for the extension to
        /// fill into the contact form. Unlike <see cref="Diagnostics"/> this goes
        /// to every caller: it is contact data, not a trace.
        ///
        /// Null when no search ran - a cache hit or a Prospeo hit answers from a
        /// stored address and never researches the company.
        /// </summary>
        public UnlockCompanyDetails? Company { get; set; }

        /// <summary>
        /// What the AI stage of this unlock cost, in tokens and in dollars.
        ///
        /// Goes to every caller, unlike <see cref="Diagnostics"/>: it is a
        /// bill, not a trace, and it carries no prompt and no model output. A
        /// bulk run has to add it to the job it is running or the AI half of
        /// the chain is spent and never reported - the email check logged
        /// $0.0000 for runs that had each made a web search per contact.
        ///
        /// Null when no model was asked: a cache hit, or a Prospeo hit, answers
        /// before the AI stage is reached and costs nothing in tokens.
        ///
        /// Not serialised. In-process callers need it; an extension unlock over
        /// HTTP has no business being told what the lookup cost us, which is why
        /// the figure is admin-only everywhere it is shown.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public UnlockAiUsage? AiUsage { get; set; }

        /// <summary>
        /// How sure the search is of <see cref="Email"/>, 0-100, or null when the
        /// answer came from somewhere that does not score itself: a verified
        /// Prospeo lookup or the unlock cache.
        ///
        /// A low score no longer withholds the address - it is returned either
        /// way and this is what lets the caller say so.
        /// </summary>
        public int? Confidence { get; set; }

        /// <summary>
        /// The score at or above which <see cref="Confidence"/> needs no comment.
        /// Sent alongside it so the extension does not hardcode the same number.
        /// </summary>
        public int? ConfidenceThreshold { get; set; }

        /// <summary>
        /// What the verification stage made of the address, when the pipeline
        /// included it and had something to verify.
        ///
        /// Goes to every caller rather than riding in the admin trace: it is a
        /// statement about the contact's address, which is exactly what the
        /// caller asked for, and it carries no key and no prompt. Null when the
        /// preset left the stage out, when ZeroBounce is not configured, or
        /// when there was no address to put in front of it.
        ///
        /// It never suppresses <see cref="Email"/>. A verdict of undeliverable
        /// lowers the confidence and says why; the address the search paid to
        /// find is still returned, and what to do about it is the user's call.
        /// </summary>
        public UnlockVerificationDetails? Verification { get; set; }

        public static UnlockEmailResult Succeeded(
            string? contactId,
            string email,
            string status,
            string source = "prospeo") =>
            new()
            {
                ContactID = contactId,
                Success = true,
                Email = email,
                Status = status,
                Source = source
            };

        /// <summary>
        /// True when this unlock failed for want of credit rather than for want
        /// of an address.
        ///
        /// The two are the same shape otherwise, and a bulk run has to tell them
        /// apart: "we searched and found nothing" is a finished contact, while
        /// "you ran out of credit" is a contact that never got looked at and
        /// must not be recorded as checked.
        /// </summary>
        public bool CreditUnavailable { get; set; }

        public static UnlockEmailResult Failed(string? contactId, string status) =>
            new() { ContactID = contactId, Success = false, Status = status };

        /// <summary>A failure caused by the credit balance, not by the search.</summary>
        public static UnlockEmailResult NoCredit(string? contactId, string status) =>
            new() { ContactID = contactId, Success = false, Status = status, CreditUnavailable = true };
    }

    /// <summary>
    /// The verification stage's reading of the address: ZeroBounce's verdict,
    /// reduced to what a caller acts on, plus the verbatim status behind it.
    ///
    /// Deliberately not the whole <see cref="ZeroBounceLookupResult"/>: that
    /// one carries the raw response body and the request URL, which belong in
    /// the admin trace. This is the part that is safe to hand anybody.
    /// </summary>
    public sealed class UnlockVerificationDetails
    {
        /// <summary>The address that was verified, which may not be the one on the contact.</summary>
        public string? Address { get; set; }

        /// <summary>
        /// Where that address came from: a stage key from
        /// <see cref="Model.EmailEnrichmentStages"/> when a search found it, or
        /// "contact" when nothing did and the address already on the record was
        /// verified instead.
        ///
        /// The caller needs this to know what it has been told. "We found an
        /// address and it is undeliverable" and "we found nothing, and the one
        /// you already had is undeliverable" are both useful and are not the
        /// same thing.
        /// </summary>
        public string? AddressFrom { get; set; }

        /// <summary>Whether a verdict was actually reached.</summary>
        public bool Checked { get; set; }

        /// <summary>"deliverable", "risky", "undeliverable", "unknown" or "not_checked".</summary>
        public string Verdict { get; set; } = "not_checked";

        /// <summary>ZeroBounce's own status, verbatim.</summary>
        public string? Status { get; set; }

        /// <summary>ZeroBounce's own sub-status, verbatim. Often absent.</summary>
        public string? SubStatus { get; set; }

        /// <summary>The verdict on the 0-100 scale, or null when there is no verdict.</summary>
        public int? Confidence { get; set; }

        public bool? FreeEmail { get; set; }

        /// <summary>The domain accepts mail for any recipient, so a valid-looking address proves little.</summary>
        public bool? CatchAllDomain { get; set; }

        public bool? MxFound { get; set; }

        /// <summary>A suggested correction for a misspelt domain, when ZeroBounce has one.</summary>
        public string? DidYouMean { get; set; }

        public string? Domain { get; set; }

        public string? DomainAgeDays { get; set; }

        public string? SmtpProvider { get; set; }

        /// <summary>The verdict in a sentence, for a comment field or a run log.</summary>
        public string Summary { get; set; } = "";

        /// <summary>
        /// True when the address should not be sent to: ZeroBounce called it
        /// invalid or a spam trap. Acted on nowhere — it is reported so the
        /// user can act on it, which is the whole point of the stage.
        /// </summary>
        public bool IsUndeliverable => Verdict == "undeliverable";
    }

    /// <summary>
    /// The employer behind the address, as reported by the email search. A
    /// personal LinkedIn profile shows none of this, so the search is usually
    /// the only place the extension can get it. Each field is null when it could
    /// not be sourced.
    /// </summary>
    public sealed class UnlockCompanyDetails
    {
        /// <summary>The company's own homepage, never its LinkedIn page.</summary>
        public string? Website { get; set; }

        public string? Industry { get; set; }

        /// <summary>A headcount band, e.g. "11-50".</summary>
        public string? Size { get; set; }

        /// <summary>True when at least one of the three was found.</summary>
        public bool HasAny =>
            !string.IsNullOrWhiteSpace(Website) ||
            !string.IsNullOrWhiteSpace(Industry) ||
            !string.IsNullOrWhiteSpace(Size);
    }
}
