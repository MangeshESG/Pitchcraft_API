using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PitchGenApi.Model
{
    // The known email pattern stage's tables. Created by hand in SSMS from the
    // feature doc, like every other schema change in this repo; there is no
    // migration for them. They are global rather than per client: how a
    // company formats its addresses is a fact about that company, and sharing
    // it across clients is the whole saving. Only email_pattern_pending carries
    // a client id, and ClientPurgeService clears it with the client.

    /// <summary>A company, and through <see cref="EmailPatternDomain.CompanyId"/> every mail domain it uses.</summary>
    [Table("email_pattern_companies")]
    public class EmailPatternCompany
    {
        [Key]
        [Column("id")]
        public int Id { get; set; }

        /// <summary>The company's LinkedIn page, normalised. The strongest identity we get.</summary>
        [Column("linkedin_company_url")]
        [MaxLength(400)]
        public string? LinkedInCompanyUrl { get; set; }

        [Column("company_name_normalised")]
        [MaxLength(300)]
        public string CompanyNameNormalised { get; set; } = "";

        /// <summary>The mail domain most of its people use, once we know it.</summary>
        [Column("canonical_domain")]
        [MaxLength(255)]
        public string? CanonicalDomain { get; set; }

        [Column("created_at")]
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// One mail domain — the part after the @, exactly. The unit a pattern
    /// belongs to: acme.com and acme.in are two of these and never share
    /// evidence unless their mail servers say they are one system.
    /// </summary>
    [Table("email_pattern_domains")]
    public class EmailPatternDomain
    {
        [Key]
        [Column("id")]
        public int Id { get; set; }

        [Column("domain")]
        [MaxLength(255)]
        public string Domain { get; set; } = "";

        [Column("company_id")]
        public int? CompanyId { get; set; }

        /// <summary>ISO-3166 alpha-2 from a country-code ending or from evidence: "IN" for acme.in.</summary>
        [Column("region_hint")]
        [MaxLength(2)]
        public string? RegionHint { get; set; }

        /// <summary>The domain's MX hosts, lower case, sorted, joined by '|'.</summary>
        [Column("mx_fingerprint")]
        [MaxLength(400)]
        public string? MxFingerprint { get; set; }

        [Column("mail_provider")]
        [MaxLength(50)]
        public string? MailProvider { get; set; }

        /// <summary>Null until something has told us. True means no verifier can confirm a guess here.</summary>
        [Column("is_catch_all")]
        public bool? IsCatchAll { get; set; }

        [Column("is_region_split")]
        public bool IsRegionSplit { get; set; }

        /// <summary>Free mailboxes, or a domain an admin told us to forget. Never learned, never guessed.</summary>
        [Column("is_blocked")]
        public bool IsBlocked { get; set; }

        /// <summary>An admin's override. Wins over every observation.</summary>
        [Column("manual_template")]
        [MaxLength(60)]
        public string? ManualTemplate { get; set; }

        [Column("mx_checked_at")]
        public DateTime? MxCheckedAt { get; set; }

        [Column("created_at")]
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    /// <summary>A website that turned out to receive mail somewhere else: acme.com's people at acmecorp.com.</summary>
    [Table("email_domain_links")]
    public class EmailDomainLink
    {
        [Key]
        [Column("id")]
        public int Id { get; set; }

        [Column("website_domain")]
        [MaxLength(255)]
        public string WebsiteDomain { get; set; } = "";

        [Column("mail_domain_id")]
        public int MailDomainId { get; set; }

        [Column("seen_count")]
        public int SeenCount { get; set; } = 1;

        [Column("last_seen_at")]
        public DateTime LastSeenAt { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// One piece of evidence: an address that was confirmed or disproved, read
    /// back into the template it follows. Append-only — nothing updates a row,
    /// so the history a domain's score is computed from cannot be rewritten by
    /// a bug, only added to.
    /// </summary>
    [Table("email_pattern_observations")]
    public class EmailPatternObservation
    {
        [Key]
        [Column("id")]
        public long Id { get; set; }

        [Column("domain_id")]
        public int DomainId { get; set; }

        [Column("template")]
        [MaxLength(60)]
        public string Template { get; set; } = "";

        /// <summary>1 confirmed, 0 disproved.</summary>
        [Column("outcome")]
        public byte Outcome { get; set; }

        [Column("country")]
        [MaxLength(2)]
        public string? Country { get; set; }

        /// <summary>A value from <see cref="EmailPatternSources"/>.</summary>
        [Column("source")]
        [MaxLength(30)]
        public string Source { get; set; } = "";

        /// <summary>0-100: how much this source is believed.</summary>
        [Column("weight")]
        public byte Weight { get; set; }

        /// <summary>SHA-256 of the lower-cased address, so the same address is never counted twice.</summary>
        [Column("email_hash")]
        [MaxLength(32)]
        public byte[] EmailHash { get; set; } = Array.Empty<byte>();

        [Column("norm_version")]
        public short NormVersion { get; set; }

        [Column("observed_at")]
        public DateTime ObservedAt { get; set; } = DateTime.UtcNow;
    }

    /// <summary>An address proven wrong. Never generated again.</summary>
    [Table("email_pattern_exclusions")]
    public class EmailPatternExclusion
    {
        [Key]
        [Column("id")]
        public long Id { get; set; }

        [Column("domain_id")]
        public int DomainId { get; set; }

        [Column("email_hash")]
        [MaxLength(32)]
        public byte[] EmailHash { get; set; } = Array.Empty<byte>();

        [Column("reason")]
        [MaxLength(200)]
        public string? Reason { get; set; }

        [Column("created_at")]
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// An address the unlock handed out, waiting to find out whether it is
    /// real. The daily outcome job resolves it from what happened when the
    /// client mailed it: delivered, replied, or bounced.
    /// </summary>
    [Table("email_pattern_pending")]
    public class EmailPatternPending
    {
        [Key]
        [Column("id")]
        public long Id { get; set; }

        [Column("client_id")]
        public int ClientId { get; set; }

        [Column("contact_id")]
        public int? ContactId { get; set; }

        [Column("domain_id")]
        public int DomainId { get; set; }

        [Column("email")]
        [MaxLength(320)]
        public string Email { get; set; } = "";

        [Column("template")]
        [MaxLength(60)]
        public string? Template { get; set; }

        [Column("country")]
        [MaxLength(2)]
        public string? Country { get; set; }

        /// <summary>The stage that found it, by trace name: "pattern", "prospeo", "ai"...</summary>
        [Column("found_by")]
        [MaxLength(30)]
        public string FoundBy { get; set; } = "";

        [Column("created_at")]
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [Column("resolved_at")]
        public DateTime? ResolvedAt { get; set; }

        /// <summary>delivered | replied | bounced | expired</summary>
        [Column("resolution")]
        [MaxLength(20)]
        public string? Resolution { get; set; }
    }

    /// <summary>
    /// Where a piece of evidence came from, and how far it is believed. The
    /// weights are the plan's table; they live here, in one place, because
    /// every writer must agree on them.
    /// </summary>
    public static class EmailPatternSources
    {
        public const string Reply = "reply";
        public const string Prospeo = "prospeo";
        public const string Delivered = "delivered";
        public const string ZeroBounce = "zerobounce";
        public const string Hunter = "hunter";
        public const string UnlockHistory = "unlock_history";
        public const string AiExample = "ai_example";
        public const string AiClaim = "ai_claim";
        public const string ContactImport = "contact_import";
        public const string Legacy = "legacy";
        public const string Bounce = "bounce";
        public const string Manual = "manual";

        /// <summary>
        /// The weight a confirmation from this source carries. Hunter is not
        /// here: it brings its own score. A delivery to a catch-all domain is
        /// handled by the caller, which knows whether the domain is one.
        /// </summary>
        public static byte WeightOf(string source) => source switch
        {
            Reply => 100,
            Prospeo => 95,
            Delivered => 85,
            ZeroBounce => 85,
            UnlockHistory => 60,
            AiExample => 50,
            ContactImport => 30,
            Legacy => 30,
            AiClaim => 25,
            // Below a reply: an unknown mailbox is also what a person who left
            // the company looks like, and that says nothing about the format.
            Bounce => 60,
            Manual => 100,
            _ => 30
        };

        /// <summary>The weight of a delivery that met no bounce on a domain that accepts everything.</summary>
        public const byte DeliveredToCatchAll = 20;

        /// <summary>The weight of a mailbox-not-found verdict from the verifier.</summary>
        public const byte ZeroBounceInvalid = 90;
    }
}
