using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace PitchGenApi.Model;

[Table("notification_preferences")]
[Index(nameof(ClientId), nameof(SourceKey), IsUnique = true)]
public class NotificationPreference
{
    public int Id { get; set; }
    public int ClientId { get; set; }
    [MaxLength(40)] public string SourceKey { get; set; } = "";
    public bool IsEnabled { get; set; } = true;
    public bool VoiceAlertEnabled { get; set; }
}
