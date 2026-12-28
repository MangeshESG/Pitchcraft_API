namespace PitchGenApi.Model
{
    /// <summary>
    /// The answer to one criterion inside a research check: is the company
    /// right, is the job title right.
    ///
    /// Three answers rather than two, and the third is the one that matters.
    /// Employment Match and Target Audience Match both carry the rule in
    /// <see cref="ValidationCheckTypes.RequiresSearchEvidence"/> — a verdict
    /// reached without looking is failed — so "I looked and found nothing"
    /// has to be sayable. Folding it into <see cref="No"/> would tell the user
    /// a contact is wrong when all we established is that the web is quiet
    /// about them, and that is the difference between deleting a good contact
    /// and going to check it by hand.
    ///
    /// Stored as the word, not a number: these are categories, and a score
    /// column already carries the quantity beside them.
    /// </summary>
    public static class ValidationVerdicts
    {
        /// <summary>Current public evidence confirms it.</summary>
        public const string Yes = "YES";

        /// <summary>Searched, and no evidence either way.</summary>
        public const string NotVerified = "NOT VERIFIED";

        /// <summary>Current public evidence contradicts it.</summary>
        public const string No = "NO";

        /// <summary>
        /// The canonical spelling of whatever the model actually wrote.
        ///
        /// Lenient in the same spirit as the field-name reading in
        /// ParseResults: an answer of "yes", "Confirmed" or "match" has done
        /// the work, and failing it over its capitals would mean paying to run
        /// the check again. Anything unrecognised becomes null rather than a
        /// guess — an unreadable answer is not evidence, and the cell shows
        /// nothing instead of inventing a verdict.
        /// </summary>
        public static string? Normalize(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;

            var text = value.Trim().Trim('.', '!').ToUpperInvariant();

            return text switch
            {
                "YES" or "Y" or "TRUE" or "CONFIRMED" or "MATCH" or "MATCHES"
                    or "CURRENT" or "VERIFIED" => Yes,

                "NO" or "N" or "FALSE" or "MISMATCH" or "NOT A MATCH"
                    or "NO MATCH" or "CHANGED" or "STALE" or "CONTRADICTED" => No,

                "NOT VERIFIED" or "NOT_VERIFIED" or "NOTVERIFIED" or "UNVERIFIED"
                    or "UNKNOWN" or "NO EVIDENCE" or "INCONCLUSIVE"
                    or "UNCLEAR" or "UNCONFIRMED" => NotVerified,

                _ => null
            };
        }
    }
}
