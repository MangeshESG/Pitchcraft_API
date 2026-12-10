namespace PitchGenApi.Interfaces
{
    /// <summary>Everything the stage may know about the person it is asked about.</summary>
    public sealed class EmailPatternLookup
    {
        public string? FirstName { get; set; }
        public string? LastName { get; set; }
        public string? FullName { get; set; }
        public string? CompanyName { get; set; }
        public string? CompanyLinkedInUrl { get; set; }

        /// <summary>A mail domain the caller already knows (the extension sends one).</summary>
        public string? Domain { get; set; }

        /// <summary>The company website: the contact's own, or what an earlier stage found.</summary>
        public string? CompanyUrl { get; set; }

        /// <summary>The website the AI search reported, when it ran first.</summary>
        public string? AiWebsite { get; set; }

        /// <summary>The address already on the contact. Its domain is the strongest hint there is.</summary>
        public string? ContactEmail { get; set; }

        /// <summary>Free-text location; read into a country.</summary>
        public string? Location { get; set; }

        /// <summary>An address a forced refresh said was wrong. Never offered.</summary>
        public string? RejectedEmail { get; set; }
    }

    public sealed class EmailPatternTemplateScore
    {
        public string Template { get; set; } = "";
        public double Score { get; set; }
        public double Share { get; set; }
        public int People { get; set; }
        public bool RecentlyDisproved { get; set; }
    }

    /// <summary>What the stage concluded, and why — the admin trace shows all of it.</summary>
    public sealed class EmailPatternResolution
    {
        /// <summary>known | likely | hint | none</summary>
        public string Tier { get; set; } = "none";

        public int? DomainId { get; set; }
        public string? Domain { get; set; }
        public string? DomainReason { get; set; }
        public string? Template { get; set; }
        public string? Email { get; set; }

        /// <summary>The confidence the address is offered at. Always below the settle threshold.</summary>
        public int Confidence { get; set; }

        public string? Country { get; set; }
        public bool? IsCatchAll { get; set; }
        public bool IsRegionSplit { get; set; }
        public bool Borrowed { get; set; }
        public string Reason { get; set; } = "";
        public List<string> DomainsTried { get; set; } = new();
        public List<EmailPatternTemplateScore> Scores { get; set; } = new();

        public bool HasAnswer => !string.IsNullOrWhiteSpace(Email);
    }

    /// <summary>One address whose fate we learned, with whatever we know of its owner.</summary>
    public sealed class EmailPatternEvidence
    {
        public string Email { get; set; } = "";
        public string? FirstName { get; set; }
        public string? LastName { get; set; }
        public string? FullName { get; set; }
        public string? Location { get; set; }
        public string? CompanyName { get; set; }
        public string? CompanyLinkedInUrl { get; set; }
        public string? Website { get; set; }

        /// <summary>A value from EmailPatternSources.</summary>
        public string Source { get; set; } = "";

        /// <summary>Overrides the source's own weight (Hunter brings a score).</summary>
        public byte? Weight { get; set; }

        /// <summary>False records a disproof and an exclusion.</summary>
        public bool Confirmed { get; set; } = true;

        public string? Reason { get; set; }
    }

    public sealed class EmailPatternJobReport
    {
        public int Examined { get; set; }
        public int Learned { get; set; }
        public int Resolved { get; set; }
        public Dictionary<string, int> BySource { get; set; } = new();
    }

    public interface IEmailPatternService
    {
        /// <summary>
        /// The best address the stored patterns can build for this person.
        /// Reads only; spends nothing. A tier of "none" means the stage has
        /// nothing to say.
        /// </summary>
        Task<EmailPatternResolution> ResolveAsync(EmailPatternLookup lookup, CancellationToken cancellationToken = default);

        /// <summary>
        /// Records one address as confirmed or disproved. Never throws: a
        /// failure to learn must never fail the unlock or the sync that called it.
        /// </summary>
        Task LearnAsync(EmailPatternEvidence evidence, CancellationToken cancellationToken = default);

        /// <summary>The AI's bare claim about a domain's format, stored at its low weight.</summary>
        Task LearnClaimAsync(string domain, string template, string? location, CancellationToken cancellationToken = default);

        /// <summary>What the verifier told us about a domain for free: catch-all, mail provider.</summary>
        Task NoteDomainFactsAsync(string email, bool? catchAll, string? smtpProvider, CancellationToken cancellationToken = default);

        /// <summary>An address handed out, to be judged later by what happens when it is mailed.</summary>
        Task AddPendingAsync(int clientId, string? contactId, string email, string foundBy, string? location, CancellationToken cancellationToken = default);

        /// <summary>A bounce the inbox sync saved. Only a 5.1.x hard bounce teaches anything.</summary>
        Task LearnFromBounceAsync(string? recipientEmail, string? statusCode, string? bounceType, int? contactId, string? recipientName, CancellationToken cancellationToken = default);

        /// <summary>The daily job: resolves pending addresses and learns from recent sends and replies.</summary>
        Task<EmailPatternJobReport> RunOutcomeJobAsync(CancellationToken cancellationToken = default);

        /// <summary>Looks up MX records for domains that have none yet, or stale ones.</summary>
        Task<int> RefreshMxAsync(int maxDomains, CancellationToken cancellationToken = default);

        /// <summary>One page of the one-off backfill from a named source. Returns the cursor to continue from, or null when done.</summary>
        Task<(EmailPatternJobReport Report, long? NextCursor)> BackfillAsync(string source, long afterId, int batchSize, CancellationToken cancellationToken = default);
    }
}
