using PitchGenApi.Model;
using PitchGenApi.Model.DTOs;

namespace PitchGenApi.Helpers
{
    /// <summary>
    /// The Audience Assurance fields a saved view can be filtered on.
    ///
    /// The scores live in their own table and are normally loaded for the page
    /// being returned — one row per contact on screen. A filter changes that:
    /// the scores decide which contacts are on the page in the first place, so
    /// they have to be in hand before the filter runs, for every contact the
    /// view could return. That is a materially bigger query, so it is only
    /// worth paying for when a saved filter actually mentions one of these
    /// fields — which is what this helper is for.
    ///
    /// The keys match the ones the grid renders and the filter picker offers
    /// (src/components/feature/validation/validationColumns.tsx), plus the
    /// decision fields below, which the checks and updates strip sends.
    /// </summary>
    public static class ValidationFilterHelper
    {
        /// <summary>
        /// The decision fields, and what each one counts: whose corrections it
        /// looks at, and whether it wants the ones still waiting or the ones
        /// already accepted or dismissed.
        ///
        /// These are counts rather than flags so that a condition can say
        /// "more than none" with the operators the filter engine already has,
        /// and so a later rule such as "three or more corrections" needs no
        /// new field. They are computed per request rather than stored
        /// because a decision changes the count the moment it is made, and a
        /// stored tally would be one more thing to keep in step with the blob
        /// it describes.
        /// </summary>
        private static readonly Dictionary<string, (string CheckType, bool Decided)> SuggestionFields =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["contactFitPendingSuggestions"] = (ValidationCheckTypes.ContactFit, false),
                ["contactFitDecidedSuggestions"] = (ValidationCheckTypes.ContactFit, true),
                ["dataIntegrityPendingSuggestions"] = (ValidationCheckTypes.DataIntegrity, false),
                ["dataIntegrityDecidedSuggestions"] = (ValidationCheckTypes.DataIntegrity, true),
                ["liveContactPendingSuggestions"] = (ValidationCheckTypes.LiveContact, false),
                ["liveContactDecidedSuggestions"] = (ValidationCheckTypes.LiveContact, true),
                ["emailValidityPendingSuggestions"] = (ValidationCheckTypes.EmailVerification, false),
                ["emailValidityDecidedSuggestions"] = (ValidationCheckTypes.EmailVerification, true),
                ["dataEnhancementPendingSuggestions"] = (ValidationCheckTypes.DataEnhancement, false),
                ["dataEnhancementDecidedSuggestions"] = (ValidationCheckTypes.DataEnhancement, true),
            };

        public static readonly HashSet<string> FieldKeys = new(
            new[]
            {
                "contactFitConfidence",
                "dataIntegrityConfidence",
                "liveContactConfidence",
                "emailValidityConfidence",
                "dataEnhancementConfidence",
                "isVerified",
                "lastChecked"
            }.Concat(SuggestionFields.Keys),
            StringComparer.OrdinalIgnoreCase);

        public static bool IsValidationField(string? field) =>
            !string.IsNullOrWhiteSpace(field) && FieldKeys.Contains(field.Trim());

        /// <summary>
        /// True when the saved filter asks about at least one validation score,
        /// so the scores have to be loaded for the whole view rather than for
        /// the returned page.
        /// </summary>
        public static bool UsesValidationFields(FiltersPayload? payload) =>
            Conditions(payload).Any(cond => IsValidationField(cond.Field));

        /// <summary>
        /// The checks whose corrections the filter asks about — none, for the
        /// great majority of requests.
        ///
        /// Counting a check's corrections means parsing its stored blob for
        /// every contact the filter considers, so only the checks actually
        /// named are counted, and a filter that mentions none pays nothing.
        /// </summary>
        public static HashSet<string> SuggestionChecksUsed(FiltersPayload? payload)
        {
            var checks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var cond in Conditions(payload))
            {
                var field = cond.Field?.Trim() ?? "";
                if (SuggestionFields.TryGetValue(field, out var meaning))
                    checks.Add(meaning.CheckType);
            }

            return checks;
        }

        /// <summary>
        /// One contact's corrections, counted for the checks the filter named.
        ///
        /// Null for a check the filter did not mention: the engine reads a
        /// field by name off the row, and a null there is never compared
        /// because no condition points at it.
        /// </summary>
        public static void FillSuggestionCounts(
            SuggestionCountFields row,
            ContactValidation? validation,
            IReadOnlyCollection<string> checkTypes)
        {
            if (row == null || checkTypes.Count == 0)
                return;

            foreach (var checkType in checkTypes)
            {
                var (pending, decided) = Tally(validation, checkType);

                switch (ValidationCheckTypes.Normalize(checkType))
                {
                    case ValidationCheckTypes.ContactFit:
                        row.ContactFitPendingSuggestions = pending;
                        row.ContactFitDecidedSuggestions = decided;
                        break;
                    case ValidationCheckTypes.DataIntegrity:
                        row.DataIntegrityPendingSuggestions = pending;
                        row.DataIntegrityDecidedSuggestions = decided;
                        break;
                    case ValidationCheckTypes.LiveContact:
                        row.LiveContactPendingSuggestions = pending;
                        row.LiveContactDecidedSuggestions = decided;
                        break;
                    case ValidationCheckTypes.EmailVerification:
                        row.EmailValidityPendingSuggestions = pending;
                        row.EmailValidityDecidedSuggestions = decided;
                        break;
                    case ValidationCheckTypes.DataEnhancement:
                        row.DataEnhancementPendingSuggestions = pending;
                        row.DataEnhancementDecidedSuggestions = decided;
                        break;
                }
            }
        }

        /// <summary>
        /// The same counts for a row that cannot inherit the fields — the
        /// saved-view path builds its rows as anonymous objects.
        /// </summary>
        public static SuggestionCountFields SuggestionCounts(
            ContactValidation? validation,
            IReadOnlyCollection<string> checkTypes)
        {
            var counts = new SuggestionCountFields();
            FillSuggestionCounts(counts, validation, checkTypes);
            return counts;
        }

        /// <summary>
        /// Waiting and decided, for one check on one contact.
        ///
        /// Decided means accepted or dismissed, named explicitly rather than
        /// as "not pending", so a status this build has never heard of counts
        /// as still waiting — which is the side that asks a person to look.
        /// </summary>
        private static (int Pending, int Decided) Tally(
            ContactValidation? validation,
            string checkType)
        {
            if (validation == null)
                return (0, 0);

            var items = ValidationSuggestionJson.Deserialize(
                validation.SuggestionsJsonFor(checkType));
            if (items.Count == 0)
                return (0, 0);

            var decided = items.Count(item =>
                string.Equals(item.Status, ValidationSuggestionStatuses.Accepted, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(item.Status, ValidationSuggestionStatuses.Dismissed, StringComparison.OrdinalIgnoreCase));

            return (items.Count - decided, decided);
        }

        private static IEnumerable<FilterConditionDto> Conditions(FiltersPayload? payload) =>
            TrackingFilterHelper.NormalizeGroups(payload)
                .SelectMany(group => group.Conditions ?? new List<FilterConditionDto>())
                .Where(TrackingFilterHelper.IsCompleteCondition);
    }

    /// <summary>
    /// The decision fields as properties, for rows the in-memory filter engine
    /// reads by name.
    ///
    /// A base class rather than a dictionary on the row because the engine
    /// resolves a condition with reflection: the field key the browser sends
    /// has to be the name of a property, and an inherited one is found just
    /// the same.
    /// </summary>
    public class SuggestionCountFields
    {
        public int? ContactFitPendingSuggestions { get; set; }
        public int? ContactFitDecidedSuggestions { get; set; }
        public int? DataIntegrityPendingSuggestions { get; set; }
        public int? DataIntegrityDecidedSuggestions { get; set; }
        public int? LiveContactPendingSuggestions { get; set; }
        public int? LiveContactDecidedSuggestions { get; set; }
        public int? EmailValidityPendingSuggestions { get; set; }
        public int? EmailValidityDecidedSuggestions { get; set; }
        public int? DataEnhancementPendingSuggestions { get; set; }
        public int? DataEnhancementDecidedSuggestions { get; set; }
    }
}
