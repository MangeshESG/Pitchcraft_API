using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using PitchGenApi.Models;

namespace PitchGenApi.Model
{
    /// <summary>
    /// What one column held before an enrichment run replaced it.
    ///
    /// Written at the moment of the overwrite, not when the run is queued: the
    /// only reason to keep a copy is that the value is about to be destroyed,
    /// and a run whose suggestions are all dismissed destroys nothing. So a row
    /// here means "this cell was replaced, and this is what it used to say"
    /// rather than the much weaker "this column was once selected for a run".
    ///
    /// Written once and never again. A second run over the same column keeps
    /// the first original, which is the one the user actually typed or
    /// imported; the intermediate values are of no interest, and overwriting
    /// the snapshot with one of them would lose the only copy worth having.
    /// That rule is the unique index rather than an if-statement, so it holds
    /// even when two accepts race.
    ///
    /// Deliberately not a custom attribute. Shadow attributes would have been
    /// free to display, but they are capped at thirty per client, they appear
    /// in the Edit Contact modal where a user could edit or delete the backup
    /// they are relying on, and the enrichment picker offers every custom
    /// attribute - so "Original Job title" would itself have become enrichable.
    ///
    /// Created by hand in SSMS, like the rest of the Audience Assurance schema:
    ///
    ///   CREATE TABLE dbo.contact_original_values (
    ///       id             INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    ///       client_id      INT               NOT NULL,
    ///       contact_id     INT               NOT NULL,
    ///       field_key      NVARCHAR(100)     NOT NULL,
    ///       field_label    NVARCHAR(200)     NOT NULL,
    ///       original_value NVARCHAR(MAX)     NULL,
    ///       captured_at    DATETIME2(7)      NOT NULL
    ///           CONSTRAINT DF_contact_original_values_captured DEFAULT SYSUTCDATETIME(),
    ///       captured_by    NVARCHAR(200)     NULL,
    ///       job_id         INT               NULL
    ///   );
    ///
    ///   CREATE UNIQUE INDEX UX_contact_original_values_contact_field
    ///       ON dbo.contact_original_values (contact_id, field_key);
    ///
    ///   CREATE INDEX IX_contact_original_values_client
    ///       ON dbo.contact_original_values (client_id, contact_id);
    /// </summary>
    [Table("contact_original_values")]
    public class ContactOriginalValue
    {
        [Key]
        [Column("id")]
        public int Id { get; set; }

        [Column("client_id")]
        public int ClientId { get; set; }

        [Column("contact_id")]
        public int ContactId { get; set; }

        /// <summary>
        /// The same key the run and the suggestions speak: a contact column
        /// name such as <c>job_title</c>, or <c>custom:17</c> for a custom
        /// attribute. Keyed by id rather than name for a custom attribute for
        /// the same reason the run is - the name is editable, and a backup that
        /// started meaning a different column after a rename would be worse
        /// than no backup at all.
        /// </summary>
        [Column("field_key")]
        [MaxLength(100)]
        public string FieldKey { get; set; } = "";

        /// <summary>
        /// What the column was called when the value was replaced. Kept as the
        /// audit record of the capture; the grid column is named from the live
        /// definitions instead, so renaming an attribute moves its Original
        /// column with it rather than leaving a second one behind.
        /// </summary>
        [Column("field_label")]
        [MaxLength(200)]
        public string FieldLabel { get; set; } = "";

        /// <summary>
        /// The value as it stood. Null is meaningful and must be stored: it is
        /// how "this column was empty and enrichment filled it" is recorded,
        /// and skipping the row in that case would let the next run capture the
        /// enriched value as the original.
        /// </summary>
        [Column("original_value")]
        public string? OriginalValue { get; set; }

        [Column("captured_at")]
        public DateTime CapturedAt { get; set; } = DateTime.UtcNow;

        [Column("captured_by")]
        [MaxLength(200)]
        public string? CapturedBy { get; set; }

        /// <summary>Which run's suggestion replaced it, where that is known.</summary>
        [Column("job_id")]
        public int? JobId { get; set; }
    }

    /// <summary>
    /// Turns snapshot rows into the dictionary a contact row carries to the
    /// browser.
    ///
    /// Shared by the three list endpoints that already project
    /// <c>customFields</c>, so the three cannot drift on how an Original column
    /// is named - which would show up as the same backup appearing under two
    /// different headings depending on which grid you opened.
    /// </summary>
    public static class ContactOriginalValues
    {
        /// <summary>
        /// What an Original column is headed. The prefix is part of the
        /// contract with the grid: columns are generated from whatever keys a
        /// row carries, so this string is the column name.
        /// </summary>
        public const string LabelPrefix = "Original ";

        public static string LabelFor(string label) => LabelPrefix + label;

        /// <summary>
        /// One dictionary per contact, keyed by the heading the grid will show.
        ///
        /// The label is resolved from the client's live definitions rather than
        /// from the stored one, so an attribute renamed after a capture keeps a
        /// single Original column instead of accumulating one per old name. The
        /// stored label is the fallback for an attribute that has since been
        /// deleted, whose backup is still worth showing.
        /// </summary>
        public static Dictionary<int, Dictionary<string, string?>> ByContact(
            IEnumerable<ContactOriginalValue> rows,
            IEnumerable<CrmCustomField>? customFields)
        {
            var customNameById = (customFields ?? Enumerable.Empty<CrmCustomField>())
                .GroupBy(field => field.id)
                .ToDictionary(group => group.Key, group => group.First().field_name);

            var byContact = new Dictionary<int, Dictionary<string, string?>>();

            foreach (var row in rows)
            {
                var label = LiveLabelFor(row, customNameById);

                if (!byContact.TryGetValue(row.ContactId, out var values))
                {
                    values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                    byContact[row.ContactId] = values;
                }

                values[LabelFor(label)] = row.OriginalValue;
            }

            return byContact;
        }

        public static Dictionary<string, string?> Empty() =>
            new(StringComparer.OrdinalIgnoreCase);

        private static string LiveLabelFor(
            ContactOriginalValue row,
            Dictionary<int, string> customNameById)
        {
            if (DataEnhancementFields.TryParseCustomKey(row.FieldKey, out var customFieldId))
            {
                return customNameById.TryGetValue(customFieldId, out var liveName) &&
                       !string.IsNullOrWhiteSpace(liveName)
                    ? liveName
                    : Fallback(row);
            }

            var system = DataEnhancementFields.NormalizeSystem(row.FieldKey);

            return system != null
                ? DataEnhancementFields.SystemLabel(system)
                : Fallback(row);
        }

        private static string Fallback(ContactOriginalValue row) =>
            string.IsNullOrWhiteSpace(row.FieldLabel) ? row.FieldKey : row.FieldLabel;
    }
}
