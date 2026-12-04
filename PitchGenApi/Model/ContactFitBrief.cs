using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PitchGenApi.Model
{
    /// <summary>
    /// A saved targeting brief the Contact Fit check scores contacts against —
    /// "the company must be an events company that hosts its own events, and
    /// the job title must be one that could buy attendee data", and so on.
    ///
    /// Briefs are standalone and reusable rather than pinned to a list: a
    /// client selling into two audiences needs two briefs, and the same brief
    /// is usually run against several lists, segments and views. One brief per
    /// client may be marked the default so the run panel can preselect it.
    ///
    /// A system brief has no client of its own and belongs to every account.
    /// Only an admin may write one; everybody runs them.
    ///
    /// Applied by hand in SSMS, as the rest of the schema since InitialCreate
    /// was — there is no migration for it:
    ///
    /// client_id sits in two unique indexes, and SQL Server refuses to alter a
    /// column an index depends on, so they are dropped and rebuilt around the
    /// change. Their names were given by hand rather than by a migration, so
    /// they are looked up rather than assumed.
    ///
    /// <code>
    /// DECLARE @sql NVARCHAR(MAX) = N'';
    ///
    /// SELECT @sql = @sql + N'DROP INDEX ' + QUOTENAME(name) + N' ON dbo.contact_fit_briefs;' + CHAR(10)
    /// FROM (
    ///     SELECT DISTINCT i.name
    ///     FROM sys.indexes i
    ///     JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
    ///     JOIN sys.columns c ON c.object_id = i.object_id AND c.column_id = ic.column_id
    ///     WHERE i.object_id = OBJECT_ID('dbo.contact_fit_briefs')
    ///       AND i.is_primary_key = 0
    ///       AND i.name IS NOT NULL
    ///       AND c.name = 'client_id'
    /// ) AS d;
    ///
    /// EXEC sp_executesql @sql;
    /// GO
    ///
    /// ALTER TABLE dbo.contact_fit_briefs ALTER COLUMN client_id INT NULL;
    /// GO
    ///
    /// ALTER TABLE dbo.contact_fit_briefs
    ///     ADD description NVARCHAR(500) NULL,
    ///         is_system   BIT NOT NULL CONSTRAINT DF_contact_fit_briefs_system DEFAULT 0;
    /// GO
    ///
    /// -- Rebuilt as they were. NULLs compare equal in a unique index, so the
    /// -- system briefs behave as one more client: their names are unique
    /// -- among themselves, and at most one of them is the default.
    /// CREATE UNIQUE INDEX IX_contact_fit_briefs_ClientId_Name
    ///     ON dbo.contact_fit_briefs (client_id, name);
    ///
    /// CREATE UNIQUE INDEX IX_contact_fit_briefs_ClientId
    ///     ON dbo.contact_fit_briefs (client_id)
    ///     WHERE is_default = 1;
    /// </code>
    /// </summary>
    [Table("contact_fit_briefs")]
    public class ContactFitBrief
    {
        [Key]
        [Column("id")]
        public int Id { get; set; }

        /// <summary>
        /// The account the brief belongs to, or null for a system brief, which
        /// belongs to all of them.
        /// </summary>
        [Column("client_id")]
        public int? ClientId { get; set; }

        /// <summary>
        /// One sentence saying what the brief is for, shown beside it in the
        /// run panel. A user who cannot edit a system brief still has to be
        /// able to tell which one to pick.
        /// </summary>
        [Column("description")]
        [MaxLength(500)]
        public string? Description { get; set; }

        /// <summary>
        /// Shared with every account and writable only by an admin. The run
        /// panel hides the buttons; the controller enforces it.
        /// </summary>
        [Column("is_system")]
        public bool IsSystem { get; set; }

        [Column("name")]
        [MaxLength(200)]
        public string Name { get; set; } = "";

        /// <summary>
        /// The brief itself, in the client's own words. Runs to thousands of
        /// characters — the example in the spec lists qualifying event types,
        /// disqualifying company types and a long list of job titles — so this
        /// is nvarchar(max).
        /// </summary>
        [Column("brief_text")]
        public string BriefText { get; set; } = "";

        /// <summary>
        /// Preselected in the run panel. A filtered unique index keeps at most
        /// one default per client.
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
