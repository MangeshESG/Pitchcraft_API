using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace PitchGenApi.Model;

[Table("supplier_credential_audit_logs")]
public class SupplierCredentialAudit
{
    [Key, Column("id")]
    public long Id { get; set; }
    [Column("supplier_slug")]
    public string SupplierSlug { get; set; } = "";
    [Column("client_id")]
    public int ClientId { get; set; }
    [Column("action")]
    public string Action { get; set; } = "";
    [Column("created_at")]
    public DateTime CreatedAt { get; set; }
}
