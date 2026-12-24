using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PitchGenApi.Model
{
    /// <summary>
    /// A saved combination of enhancement columns and an instruction, so a run
    /// a user does every week is one click rather than fifteen ticks and a
    /// retyped paragraph.
    ///
    /// Scoped to the client, which is the account the run panel already works
    /// in: the same person opens the panel from Lists, Views and Segments, and
    /// a preset keyed to anything narrower would be missing from two of the
    /// three. One preset per client may be the default, so the panel can come
    /// up with the usual columns already ticked.
    ///
    /// A system preset is the exception: <see cref="ClientId"/> is null and
    /// every account sees it. They are the ready-made runs an admin maintains
    /// centrally, so a fix to the wording of one reaches everybody at once
    /// rather than being copied into every account. Only an admin may write
    /// one, which the controller checks against ClientDetails.IsAdmin — the
    /// panel hiding the button is not the guard.
    ///
    /// Created by hand in SQL, like the rest of the Audience Assurance schema:
    ///
    ///   CREATE TABLE dbo.enrichment_presets (
    ///       id            INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
    ///       client_id     INT               NULL,
    ///       name          NVARCHAR(200)     NOT NULL,
    ///       description   NVARCHAR(500)     NULL,
    ///       is_system     BIT               NOT NULL CONSTRAINT DF_enrichment_presets_system DEFAULT 0,
    ///       fields_json   NVARCHAR(MAX)     NOT NULL CONSTRAINT DF_enrichment_presets_fields DEFAULT N'[]',
    ///       instructions  NVARCHAR(MAX)     NULL,
    ///       keep_original BIT               NOT NULL CONSTRAINT DF_enrichment_presets_keep DEFAULT 1,
    ///       is_default    BIT               NOT NULL CONSTRAINT DF_enrichment_presets_default DEFAULT 0,
    ///       created_at    DATETIME2(7)      NOT NULL CONSTRAINT DF_enrichment_presets_created DEFAULT SYSUTCDATETIME(),
    ///       updated_at    DATETIME2(7)      NULL,
    ///       updated_by    NVARCHAR(200)     NULL
    ///   );
    ///
    ///   CREATE UNIQUE INDEX UX_enrichment_presets_client_name
    ///       ON dbo.enrichment_presets (client_id, name);
    ///
    ///   CREATE UNIQUE INDEX UX_enrichment_presets_client_default
    ///       ON dbo.enrichment_presets (client_id) WHERE is_default = 1;
    ///
    /// On a database that already has the table, the system presets and the
    /// columns the run panel's preset editor saves are added with:
    ///
    ///   ALTER TABLE dbo.enrichment_presets
    ///       ADD description   NVARCHAR(500) NULL,
    ///           is_system     BIT NOT NULL CONSTRAINT DF_enrichment_presets_system DEFAULT 0,
    ///           keep_original BIT NOT NULL CONSTRAINT DF_enrichment_presets_keep   DEFAULT 1;
    ///
    ///   DROP INDEX UX_enrichment_presets_client_name    ON dbo.enrichment_presets;
    ///   DROP INDEX UX_enrichment_presets_client_default ON dbo.enrichment_presets;
    ///
    ///   ALTER TABLE dbo.enrichment_presets ALTER COLUMN client_id INT NULL;
    ///
    ///   CREATE UNIQUE INDEX UX_enrichment_presets_client_name
    ///       ON dbo.enrichment_presets (client_id, name);
    ///   CREATE UNIQUE INDEX UX_enrichment_presets_client_default
    ///       ON dbo.enrichment_presets (client_id) WHERE is_default = 1;
    ///
    /// The two indexes have to come off and go back on: SQL Server refuses
    /// ALTER COLUMN on a column an index sits on, so widening client_id to
    /// NULL fails with "The index is dependent on column" while they stand.
    /// Run the whole thing in one transaction, so a failure halfway cannot
    /// leave the table without its uniqueness.
    ///
    /// Both indexes mean the same thing afterwards: SQL Server treats NULL as
    /// a value in a unique index, so the global presets are unique among
    /// themselves by name and at most one of them can be the default.
    ///
    /// Until the ALTER has run, GET presets returns a 500 naming the three
    /// columns - the query EF writes selects every mapped column, so one
    /// missing column fails the whole endpoint rather than one field.
    ///
    /// Presets for the Data Integrity check share this table, told apart by
    /// check_type. On a database that predates them:
    ///
    ///   ALTER TABLE dbo.enrichment_presets
    ///       ADD check_type NVARCHAR(40) NOT NULL
    ///           CONSTRAINT DF_enrichment_presets_check DEFAULT N'data_enhancement';
    ///
    ///   DROP INDEX UX_enrichment_presets_client_name    ON dbo.enrichment_presets;
    ///   DROP INDEX UX_enrichment_presets_client_default ON dbo.enrichment_presets;
    ///
    ///   CREATE UNIQUE INDEX UX_enrichment_presets_client_name
    ///       ON dbo.enrichment_presets (client_id, check_type, name);
    ///   CREATE UNIQUE INDEX UX_enrichment_presets_client_default
    ///       ON dbo.enrichment_presets (client_id, check_type) WHERE is_default = 1;
    ///
    /// Both indexes have to take check_type in: without it the first integrity
    /// preset an account saves collides with the enhancement preset of the
    /// same name, and one account could hold only one default across both
    /// checks rather than one for each.
    ///
    /// The default on the column is what makes the ALTER safe on a table with
    /// rows in it: every preset that existed before this was an enrichment
    /// preset, which is exactly what it says.
    ///
    /// Insights presets share the table as well, told apart by preset_type,
    /// and carry two columns of their own. On a database that predates them:
    ///
    ///   ALTER TABLE dbo.enrichment_presets
    ///       ADD preset_type           NVARCHAR(40)  NOT NULL
    ///               CONSTRAINT DF_enrichment_presets_type DEFAULT N'enrichment',
    ///           research_scope        NVARCHAR(20)  NULL,
    ///           destination_attribute NVARCHAR(200) NULL;
    ///
    ///   DROP INDEX UX_enrichment_presets_client_name    ON dbo.enrichment_presets;
    ///   DROP INDEX UX_enrichment_presets_client_default ON dbo.enrichment_presets;
    ///
    ///   CREATE UNIQUE INDEX UX_enrichment_presets_client_name
    ///       ON dbo.enrichment_presets (client_id, preset_type, check_type, name);
    ///   CREATE UNIQUE INDEX UX_enrichment_presets_client_default
    ///       ON dbo.enrichment_presets (client_id, preset_type, check_type)
    ///       WHERE is_default = 1;
    ///
    /// preset_type belongs in both indexes for the reason check_type does: an
    /// insights preset and an enrichment preset of the same name are two
    /// different things, and an account picks a default for each list it is
    /// shown rather than one across all of them.
    ///
    /// Where the check_type ALTER has already run, only the three columns
    /// above are new - the index statements are the same two, rewritten to
    /// take preset_type in as well, and are safe to run again on top.
    /// </summary>
    [Table("enrichment_presets")]
    public class EnrichmentPreset
    {
        [Key]
        [Column("id")]
        public int Id { get; set; }

        /// <summary>
        /// The account the preset belongs to, or null for a system preset,
        /// which every account sees.
        /// </summary>
        [Column("client_id")]
        public int? ClientId { get; set; }

        /// <summary>
        /// Which check this preset configures - a <see cref="ValidationCheckTypes"/>
        /// key, and only one of the checks that takes columns.
        ///
        /// The table started as the enrichment panel's alone, so a row without
        /// one is an enhancement preset: that is what the column defaults to
        /// and what every row held before the integrity check gained presets
        /// of its own. The two sets never mix in a dropdown — the lists, the
        /// name clash and the one-default rule are all scoped by this column.
        /// </summary>
        [Column("check_type")]
        [MaxLength(40)]
        public string CheckType { get; set; } = ValidationCheckTypes.DataEnhancement;

        /// <summary>
        /// What shape the preset is: <c>enrichment</c>, a column selection with
        /// an instruction, or <c>insights</c>, a research question with one
        /// attribute to write its answer to.
        /// </summary>
        /// <remarks>
        /// A different axis to <see cref="CheckType"/>, which says which run
        /// reads the preset rather than what it holds. A Data Integrity preset
        /// has the enrichment shape, so it is stored under that type and told
        /// apart by its check; an insights preset keeps the default check,
        /// which no insights run looks at. Both columns scope every list, name
        /// clash and default, so the dropdowns cannot bleed into one another.
        ///
        /// Like check_type, a row without one is an enrichment preset: that is
        /// what the column defaults to and what every row held before.
        /// </remarks>
        [Column("preset_type")]
        [MaxLength(40)]
        public string PresetType { get; set; } = "enrichment";

        /// <summary>
        /// Whether an insights question is asked about the contact or about
        /// the organisation they work for. Null on every other kind of preset.
        /// </summary>
        [Column("research_scope")]
        [MaxLength(20)]
        public string? ResearchScope { get; set; }

        /// <summary>
        /// The attribute an insights answer is written to. Null on every other
        /// kind of preset, which write to the columns named in
        /// <see cref="FieldsJson"/> instead.
        /// </summary>
        [Column("destination_attribute")]
        [MaxLength(200)]
        public string? DestinationAttribute { get; set; }

        [Column("name")]
        [MaxLength(200)]
        public string Name { get; set; } = "";

        /// <summary>
        /// What this preset does, in a sentence, shown beside the columns in
        /// the run panel. A user picking "Company information" should not have
        /// to read four column names to work out what they are about to run.
        /// </summary>
        [Column("description")]
        [MaxLength(500)]
        public string? Description { get; set; }

        /// <summary>
        /// Maintained centrally and read-only to everyone but an admin. A
        /// system preset has no <see cref="ClientId"/>.
        /// </summary>
        [Column("is_system")]
        public bool IsSystem { get; set; }

        /// <summary>
        /// The column keys, as a JSON array — <c>["job_title","custom:17"]</c>.
        /// Stored as text rather than a child table because nothing ever
        /// queries one key: the list is read and written whole, by the one
        /// panel that wrote it.
        /// </summary>
        [Column("fields_json")]
        public string FieldsJson { get; set; } = "[]";

        /// <summary>
        /// What the user typed into the run panel's Instructions box. Runs to
        /// a few thousand characters, so nvarchar(max).
        /// </summary>
        [Column("instructions")]
        public string? Instructions { get; set; }

        /// <summary>
        /// Keep a copy of every value a run from this preset replaces, under
        /// an "Original ..." column. Saved with the preset because it belongs
        /// to the job the preset describes: a preset that corrects job titles
        /// wants the old title kept, and one that fills empty columns has
        /// nothing to keep.
        /// </summary>
        [Column("keep_original")]
        public bool KeepOriginal { get; set; } = true;

        /// <summary>
        /// Applied when the enhancement check is first chosen. A filtered
        /// unique index keeps at most one default per client.
        /// </summary>
        [Column("is_default")]
        public bool IsDefault { get; set; }

        [Column("created_at")]
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [Column("updated_at")]
        public DateTime? UpdatedAt { get; set; }

        [Column("updated_by")]
        [MaxLength(200)]
        public string? UpdatedBy { get; set; }
    }
}
