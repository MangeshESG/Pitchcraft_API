using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PitchGenApi.Model;

[Table("supplier_accounts")]
public class SupplierAccount
{
    [Key]
    [Column("id")]
    public int Id { get; set; }
    [Column("slug")]
    public string Slug { get; set; } = "";
    [Column("supplier_name")]
    public string Name { get; set; } = "";
    [Column("login_url")]
    public string LoginUrl { get; set; } = "";
    [Column("usage_url")]
    public string UsageUrl { get; set; } = "";
    [Column("portal_username")]
    public string? PortalUsername { get; set; }
    [Column("api_key_encrypted")]
    public string? ApiKeyEncrypted { get; set; }
    [Column("portal_password_encrypted")]
    public string? PortalPasswordEncrypted { get; set; }
    [Column("updated_at")]
    public DateTime UpdatedAt { get; set; }
    [Column("supports_balance_api")]
    public bool SupportsBalanceApi { get; set; }
    [Column("cached_balance")]
    public string? CachedBalance { get; set; }
    [Column("balance_status")]
    public string BalanceStatus { get; set; } = "manual";
    [Column("last_checked_at")]
    public DateTime? LastCheckedAt { get; set; }
}
