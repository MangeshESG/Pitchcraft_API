using System.Text.Json.Serialization;

namespace PitchGenApi.Model.DTOs
{
    public sealed class ProspeoUnlockRequestDto
    {
        public string? Name { get; set; }
        public string? JobTitle { get; set; }
        public string? CompanyName { get; set; }
        public string? Location { get; set; }
        public string? Domain { get; set; }
        public string? CompanyUrl { get; set; }
        public string? ContactID { get; set; }
        public int ClientID { get; set; }
        public string LinkedInUrl { get; set; } = string.Empty;

        /// <summary>
        /// The person's first and last name as typed on the contact record.
        ///
        /// Only the known email pattern stage reads these. Every other stage
        /// is happy with <see cref="Name"/>, but building an address from a
        /// format needs to know which word is the surname, and splitting a
        /// display name is a guess the record already answered. Null from the
        /// extension, which then falls back to splitting Name.
        /// </summary>
        [JsonPropertyName("firstName")]
        public string? FirstName { get; set; }

        [JsonPropertyName("lastName")]
        public string? LastName { get; set; }

        /// <summary>
        /// The company's LinkedIn page. The pattern stage identifies a company
        /// by it before falling back to the name, which many employers share.
        /// </summary>
        [JsonPropertyName("companyLinkedInUrl")]
        public string? CompanyLinkedInUrl { get; set; }

        /// <summary>
        /// The address already on the contact, when it has one.
        ///
        /// Nothing read it until the verification stage existed: every other
        /// stage is looking for an address and does not care what is on file.
        /// The verifier does — placed in front of every finder it has nothing
        /// else to judge, which is the case a preset creates by putting email
        /// verification first.
        ///
        /// Null from the extension, which unlocks addresses for contacts that
        /// by definition have none yet.
        /// </summary>
        [JsonPropertyName("email")]
        public string? Email { get; set; }

        /// <summary>
        /// Set by the extension's "look it up again from other sources" checkbox.
        /// The 30-day cache sometimes holds a wrong address, so this skips the
        /// cache read and goes straight to Prospeo and then the AI fallback. The
        /// address that comes back replaces the cached one.
        /// </summary>
        [JsonPropertyName("forceRefresh")]
        public bool ForceRefresh { get; set; }

        /// <summary>
        /// Which stages to run, <em>in the order to run them</em>, from the
        /// preset the Enrich panel was started with. Null or empty means every
        /// stage in its default order — which is what every caller did before
        /// presets existed, and is deliberately what the extension still gets
        /// by never sending this.
        ///
        /// This is a sequence, not a set: a preset may put Hunter in front of
        /// the AI search, or verification first, and the run honours it. Keys
        /// come from <see cref="Model.EmailEnrichmentStages"/>. Unknown ones
        /// are dropped rather than refused: a preset saved against a stage that
        /// has since been removed should run the rest, not fail.
        /// </summary>
        [JsonPropertyName("stages")]
        public List<string>? Stages { get; set; }

        /// <summary>
        /// A branching flow to follow instead of <see cref="Stages"/>. Each
        /// stage's found / not found outcome picks the next one. Null (what the
        /// extension sends) means run the stage list.
        /// </summary>
        [JsonPropertyName("flow")]
        public Model.EmailEnrichmentFlow? Flow { get; set; }
    }

    /// <summary>
    /// One Prospeo lookup, in the shape both the unlock flow and the Audience
    /// Assurance email check read. Carries the raw exchange so a failed lookup
    /// can be diagnosed from the admin trace without re-running it — and a
    /// re-run costs a Prospeo credit.
    /// </summary>
    public sealed class ProspeoLookupResult
    {
        public bool ApiKeyConfigured { get; set; }

        public string Endpoint { get; set; } = "https://api.prospeo.io/enrich-person";

        /// <summary>The request body, for the admin trace.</summary>
        public string? RequestBody { get; set; }

        public int? HttpStatus { get; set; }

        /// <summary>The verbatim Prospeo response body.</summary>
        public string? RawResponse { get; set; }

        public string? Email { get; set; }

        /// <summary>Prospeo's own status, e.g. "VERIFIED".</summary>
        public string? EmailStatus { get; set; }

        /// <summary>Whether Prospeo actually revealed the address, as opposed to knowing of one.</summary>
        public bool? Revealed { get; set; }

        /// <summary>Why this lookup produced nothing usable, when it did not.</summary>
        public string? RejectedBecause { get; set; }

        /// <summary>
        /// Set when the supplier account, not the contact, is why nothing came
        /// back: out of credits, bad key, rate limit, no access, service down.
        /// One of <see cref="PitchGenApi.Model.StageHealthIssues"/>.
        /// </summary>
        public string? HealthIssue { get; set; }

        public int ElapsedMs { get; set; }

        /// <summary>True only when a verified address came back.</summary>
        public bool Found => !string.IsNullOrWhiteSpace(Email);

        public static ProspeoLookupResult Skipped(string reason) =>
            new() { RejectedBecause = reason };
    }

    public sealed class ProspeoEnrichResponseDto
    {
        [JsonPropertyName("error")]
        public bool Error { get; set; }

        /// <summary>NO_MATCH, INSUFFICIENT_CREDITS, INVALID_API_KEY and so on.</summary>
        [JsonPropertyName("error_code")]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("person")]
        public ProspeoPersonDto? Person { get; set; }
    }

    public sealed class ProspeoPersonDto
    {
        [JsonPropertyName("email")]
        public ProspeoEmailDto? Email { get; set; }
    }

    public sealed class ProspeoEmailDto
    {
        [JsonPropertyName("status")]
        public string? Status { get; set; }

        [JsonPropertyName("revealed")]
        public bool Revealed { get; set; }

        [JsonPropertyName("email")]
        public string? Email { get; set; }
    }
}
