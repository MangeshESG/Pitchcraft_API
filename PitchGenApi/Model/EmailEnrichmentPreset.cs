using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PitchGenApi.Model
{
    /// <summary>
    /// A saved email search pipeline: which stages to run, and in what order
    /// — "every stage", "primary sources only", "a fresh search that ignores
    /// recently found addresses", "just verify the addresses I already have".
    ///
    /// A table of its own rather than a flag on <see cref="EnrichmentPreset"/>,
    /// because the two presets have nothing in common but their shape: that one
    /// saves columns and an instruction for the data enhancement check, this
    /// one saves a pipeline for the email search. Sharing a table would mean
    /// every query filtering on a kind column, and every editor guarding
    /// against the other kind's fields.
    ///
    /// Ownership works exactly as it does for the other two: an account's own
    /// preset has a <see cref="ClientId"/>, a system preset has none and
    /// belongs to everybody, and only an admin may write a system one — checked
    /// server-side against ClientDetails.IsAdmin, never trusted from the
    /// client.
    ///
    /// Applied by hand in SSMS, as the rest of the Audience Assurance schema:
    ///
    /// <code>
    /// CREATE TABLE dbo.email_enrichment_presets (
    ///     id          INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    ///     client_id   INT               NULL,
    ///     name        NVARCHAR(200)     NOT NULL,
    ///     description NVARCHAR(500)     NULL,
    ///     is_system   BIT               NOT NULL CONSTRAINT DF_email_presets_system  DEFAULT 0,
    ///     stages_json NVARCHAR(400)     NOT NULL CONSTRAINT DF_email_presets_stages  DEFAULT N'[]',
    ///     is_default  BIT               NOT NULL CONSTRAINT DF_email_presets_default DEFAULT 0,
    ///     created_at  DATETIME2(7)      NOT NULL CONSTRAINT DF_email_presets_created DEFAULT SYSUTCDATETIME(),
    ///     updated_at  DATETIME2(7)      NULL,
    ///     updated_by  NVARCHAR(200)     NULL
    /// );
    ///
    /// CREATE UNIQUE INDEX UX_email_enrichment_presets_client_name
    ///     ON dbo.email_enrichment_presets (client_id, name);
    ///
    /// CREATE UNIQUE INDEX UX_email_enrichment_presets_client_default
    ///     ON dbo.email_enrichment_presets (client_id) WHERE is_default = 1;
    /// </code>
    ///
    /// SQL Server treats NULL as a value in a unique index, so the system
    /// presets are unique among themselves by name and at most one of them can
    /// be the default — the same arrangement the briefs table ended up with.
    /// </summary>
    [Table("email_enrichment_presets")]
    public class EmailEnrichmentPreset
    {
        [Key]
        [Column("id")]
        public int Id { get; set; }

        /// <summary>The owning account, or null for a system preset.</summary>
        [Column("client_id")]
        public int? ClientId { get; set; }

        [Column("name")]
        [MaxLength(200)]
        public string Name { get; set; } = "";

        /// <summary>
        /// What this preset is for, in a sentence. A user who cannot edit a
        /// system preset still has to be able to tell which one to pick.
        /// </summary>
        [Column("description")]
        [MaxLength(500)]
        public string? Description { get; set; }

        /// <summary>Shared with every account and writable only by an admin.</summary>
        [Column("is_system")]
        public bool IsSystem { get; set; }

        /// <summary>
        /// The enabled stage keys as a JSON array, <em>in run order</em>, read
        /// through <see cref="Stages"/>. Stored rather than computed because
        /// which stages exist may grow, and a preset saved today must keep
        /// meaning what it meant.
        ///
        /// The array's order is significant. A preset saved before reordering
        /// existed holds its keys in the default order anyway, so it keeps
        /// running exactly as it did.
        /// </summary>
        [Column("stages_json")]
        [MaxLength(400)]
        public string StagesJson { get; set; } = "[]";

        /// <summary>
        /// The preset drawn as a branching flow, as the JSON of
        /// <see cref="EmailEnrichmentFlow"/>. Null for a preset that is still
        /// a plain list, which runs <see cref="Stages"/> in order the way it
        /// always has. When set, the run follows the flow and
        /// <see cref="Stages"/> holds the stages the flow uses, for display.
        ///
        /// Added by hand in SSMS:
        ///   ALTER TABLE dbo.email_enrichment_presets ADD flow_json NVARCHAR(MAX) NULL;
        /// </summary>
        [Column("flow_json")]
        public string? FlowJson { get; set; }

        /// <summary>The flow, or null when this preset is a plain list or the JSON cannot be read.</summary>
        [NotMapped]
        public EmailEnrichmentFlow? Flow
        {
            get => EmailEnrichmentFlows.Parse(FlowJson);
            set => FlowJson = value == null ? null : EmailEnrichmentFlows.Serialize(value);
        }

        [Column("is_default")]
        public bool IsDefault { get; set; }

        [Column("created_at")]
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [Column("updated_at")]
        public DateTime? UpdatedAt { get; set; }

        [Column("updated_by")]
        [MaxLength(200)]
        public string? UpdatedBy { get; set; }

        /// <summary>
        /// The stages this preset runs, in its own order and without unknown
        /// keys. A preset whose stages cannot be read runs every stage in the
        /// default order rather than none, so a bad row costs accuracy rather
        /// than every search it is used for.
        /// </summary>
        [NotMapped]
        public List<string> Stages
        {
            get
            {
                try
                {
                    var parsed = System.Text.Json.JsonSerializer
                        .Deserialize<List<string>>(StagesJson ?? "[]");

                    return EmailEnrichmentStages.Normalize(parsed);
                }
                catch (System.Text.Json.JsonException)
                {
                    return EmailEnrichmentStages.InOrder.ToList();
                }
            }
            set => StagesJson = System.Text.Json.JsonSerializer.Serialize(
                EmailEnrichmentStages.Normalize(value));
        }
    }
}
