using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace PitchGenApi.Model;

[Table("auth_sessions")]
[Index(nameof(ClientId))]
public class AuthSession
{
    public Guid Id { get; set; }
    public int ClientId { get; set; }
    public byte[] RefreshTokenHash { get; set; } = Array.Empty<byte>();
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public bool IsPersistent { get; set; }
}
