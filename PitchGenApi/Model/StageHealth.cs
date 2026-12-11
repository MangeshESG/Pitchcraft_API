namespace PitchGenApi.Model
{
    /// <summary>
    /// A stage that could not do its job because of the supplier account
    /// behind it, not because of the contact: out of credits, a bad or expired
    /// key, a rate limit, a plan without access, or the supplier being down.
    ///
    /// Kept apart from "not found" on purpose. A run where Prospeo is out of
    /// credits otherwise reads as Prospeo being unlucky on every contact, and
    /// nobody goes and tops it up.
    ///
    /// Users are told which stage needs attention; only admins are told which
    /// supplier is behind it, the same rule the admin trace follows.
    /// </summary>
    public static class StageHealthIssues
    {
        public const string OutOfCredits = "out_of_credits";
        public const string InvalidKey = "invalid_key";

        /// <summary>
        /// ZeroBounce answers a bad key and an empty balance with the same
        /// sentence, so this one cannot be split.
        /// </summary>
        public const string KeyOrCredits = "key_or_credits";

        public const string RateLimited = "rate_limited";
        public const string NoAccess = "no_access";
        public const string Unavailable = "unavailable";

        /// <summary>What went wrong, in words, for the admin who has to fix it.</summary>
        public static string Describe(string? issue) => issue switch
        {
            OutOfCredits => "the account is out of credits",
            InvalidKey => "the API key is invalid or expired",
            KeyOrCredits => "the API key is invalid or the account is out of credits",
            RateLimited => "the account hit its rate or usage limit",
            NoAccess => "the account's plan does not include this",
            Unavailable => "the service did not respond properly",
            _ => "the service returned an account error"
        };

        /// <summary>
        /// The supplier behind a stage, for admins. Null for stages that call
        /// nobody outside (the cache and the pattern stage).
        /// </summary>
        public static string? ToolOf(string? stageKey) => stageKey switch
        {
            EmailEnrichmentStages.PrimarySources => "Prospeo",
            EmailEnrichmentStages.HigherSources => "Hunter",
            EmailEnrichmentStages.EmailVerification => "ZeroBounce",
            EmailEnrichmentStages.OnlineSources => "AI model",
            _ => null
        };

        /// <summary>
        /// "Please check health of Email verification", plus "(ZeroBounce)"
        /// for an admin.
        /// </summary>
        public static string Message(string? stageKey, string? tool, bool isAdmin)
        {
            var text = "Please check health of " + EmailEnrichmentStages.LabelOf(stageKey);
            var name = string.IsNullOrWhiteSpace(tool) ? ToolOf(stageKey) : tool;

            return isAdmin && !string.IsNullOrWhiteSpace(name) ? text + " (" + name + ")" : text;
        }

        /// <summary>
        /// The issue an HTTP status alone points to, for suppliers that say
        /// nothing more specific. Null for a status that is about the request
        /// (a bad parameter, nobody found) rather than the account.
        /// </summary>
        public static string? FromHttpStatus(int? status) => status switch
        {
            401 => InvalidKey,
            402 => OutOfCredits,
            403 => NoAccess,
            429 => RateLimited,
            >= 500 => Unavailable,
            _ => null
        };
    }
}
