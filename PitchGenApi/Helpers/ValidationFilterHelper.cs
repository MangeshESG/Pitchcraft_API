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
        /// The correction fields, and whose corrections each one counts.
        ///
        /// Two kinds live here. The decision fields — pending and decided —
        /// say how much of a check's output still asks for a person, and every
        /// check has a pair. Two checks have more, which say what their
        /// corrections do rather than where they stand, because their strips
        /// sort contacts by what the run did to the record where the other
        /// three sort by score: for the enhancement check, filling a column
        /// that was empty is new data while proposing a different value for
        /// one that already held something is a change, and for the email
        /// check, any correction at all is an address it is putting forward.
        ///
        /// These are counts rather than flags so that a condition can say
        /// "more than none" with the operators the filter engine already has,
        /// and so a later rule such as "three or more corrections" needs no
        /// new field. They are computed per request rather than stored
        /// because a decision changes the count the moment it is made, and a
        /// stored tally would be one more thing to keep in step with the blob
        /// it describes.
        ///
        /// The value is the check alone: what the field counts is settled by
        /// the property it fills, and a second copy of that here would only be
        /// somewhere for the two to disagree.
        /// </summary>
        private static readonly Dictionary<string, string> SuggestionFields =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["contactFitPendingSuggestions"] = ValidationCheckTypes.ContactFit,
                ["contactFitDecidedSuggestions"] = ValidationCheckTypes.ContactFit,
                ["dataIntegrityPendingSuggestions"] = ValidationCheckTypes.DataIntegrity,
                ["dataIntegrityDecidedSuggestions"] = ValidationCheckTypes.DataIntegrity,
                ["liveContactPendingSuggestions"] = ValidationCheckTypes.LiveContact,
                ["liveContactDecidedSuggestions"] = ValidationCheckTypes.LiveContact,
                ["emailValidityPendingSuggestions"] = ValidationCheckTypes.EmailVerification,
                ["emailValidityDecidedSuggestions"] = ValidationCheckTypes.EmailVerification,
                ["emailValiditySuggestedEmails"] = ValidationCheckTypes.EmailVerification,
                ["dataEnhancementPendingSuggestions"] = ValidationCheckTypes.DataEnhancement,
                ["dataEnhancementDecidedSuggestions"] = ValidationCheckTypes.DataEnhancement,
                ["dataEnhancementNewDataSuggestions"] = ValidationCheckTypes.DataEnhancement,
                ["dataEnhancementChangedSuggestions"] = ValidationCheckTypes.DataEnhancement,
            };

        public static readonly HashSet<string> FieldKeys = new(
            new[]
            {
                "contactFitConfidence",
                "dataIntegrityConfidence",
                "liveContactConfidence",
                "emailValidityConfidence",
                "dataEnhancementConfidence",
                "insightsConfidence",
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
                if (SuggestionFields.TryGetValue(field, out var checkType))
                    checks.Add(checkType);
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
                var tally = Tally(validation, checkType);
                var pending = tally.Pending;
                var decided = tally.Decided;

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
                        row.EmailValiditySuggestedEmails = pending + decided;
                        break;
                    case ValidationCheckTypes.DataEnhancement:
                        row.DataEnhancementPendingSuggestions = pending;
                        row.DataEnhancementDecidedSuggestions = decided;
                        row.DataEnhancementNewDataSuggestions = tally.NewData;
                        row.DataEnhancementChangedSuggestions = tally.Changed;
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
        /// One check's corrections on one contact, counted four ways.
        ///
        /// Decided means accepted or dismissed, named explicitly rather than
        /// as "not pending", so a status this build has never heard of counts
        /// as still waiting — which is the side that asks a person to look.
        ///
        /// New data and changed count the same corrections by what they do:
        /// a correction whose "current" side is empty is filling a column the
        /// record left blank, and one with a value there is proposing a
        /// different one. Both ignore status, because they answer what the
        /// run found rather than what is left to decide — the pending and
        /// decided counts answer that, and a strip can ask for both at once.
        /// </summary>
        private static (int Pending, int Decided, int NewData, int Changed) Tally(
            ContactValidation? validation,
            string checkType)
        {
            if (validation == null)
                return (0, 0, 0, 0);

            var items = ValidationSuggestionJson.Deserialize(
                validation.SuggestionsJsonFor(checkType));
            if (items.Count == 0)
                return (0, 0, 0, 0);

            var decided = items.Count(item =>
                string.Equals(item.Status, ValidationSuggestionStatuses.Accepted, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(item.Status, ValidationSuggestionStatuses.Dismissed, StringComparison.OrdinalIgnoreCase));

            var newData = items.Count(item => string.IsNullOrWhiteSpace(item.Current));

            return (items.Count - decided, decided, newData, items.Count - newData);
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

        /// <summary>
        /// The email check alone: addresses it put forward for this contact,
        /// whatever has since been decided about them.
        /// </summary>
        public int? EmailValiditySuggestedEmails { get; set; }
        public int? DataEnhancementPendingSuggestions { get; set; }
        public int? DataEnhancementDecidedSuggestions { get; set; }

        /// <summary>
        /// The enhancement check alone: corrections that fill an empty column,
        /// and corrections that replace a value the record already held.
        /// </summary>
        public int? DataEnhancementNewDataSuggestions { get; set; }
        public int? DataEnhancementChangedSuggestions { get; set; }
    }
}
