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
