using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PitchGenApi.Database;
using PitchGenApi.Model;

namespace PitchGenApi.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class NotificationController : ControllerBase
    {
        private readonly AppDbContext _context;
        public NotificationController(AppDbContext context) => _context = context;

        private static readonly (string Key, string Label)[] Sources =
        {
            ("WebsiteContact", "Website contacts"),
            ("WebsiteContactRepeat", "Repeat website enquiries"),
            ("UnreadEmails", "Unread emails"),
            ("Unsubscribes", "Unsubscribes"),
            ("BounceBack", "Bounce backs"),
            ("AutoReply", "Auto replies")
        };

        public record SettingUpdate(string SourceKey, bool IsEnabled, bool VoiceAlertEnabled);

        [HttpGet("settings")]
        [AllowAnonymous]
        public async Task<IActionResult> GetSettings([FromQuery] int? clientId)
        {
            if (clientId is not > 0) return BadRequest(new { message = "Client ID is required." });
            var saved = await _context.NotificationPreferences.AsNoTracking()
                .Where(p => p.ClientId == clientId).ToDictionaryAsync(p => p.SourceKey);
            return Ok(Sources.Select(source => new
            {
                sourceKey = source.Key,
                label = source.Label,
                isEnabled = !saved.TryGetValue(source.Key, out var preference) || preference.IsEnabled,
                voiceAlertEnabled = saved.TryGetValue(source.Key, out preference) && preference.VoiceAlertEnabled
            }));
        }

        [HttpPost("settings")]
        public async Task<IActionResult> UpdateSetting([FromQuery] int? clientId, [FromBody] SettingUpdate update)
        {
            var account = await ResolveClientIdAsync(clientId);
            if (!account.HasValue) return Forbid();
            if (!Sources.Any(source => source.Key == update.SourceKey))
                return BadRequest(new { message = "Invalid notification source." });

            var preference = await _context.NotificationPreferences
                .FirstOrDefaultAsync(p => p.ClientId == account && p.SourceKey == update.SourceKey);
            if (preference == null)
            {
                preference = new NotificationPreference { ClientId = account.Value, SourceKey = update.SourceKey };
                _context.NotificationPreferences.Add(preference);
            }
            preference.IsEnabled = update.IsEnabled;
            preference.VoiceAlertEnabled = update.VoiceAlertEnabled;
            await _context.SaveChangesAsync();
            return NoContent();
        }

        private async Task<int?> ResolveClientIdAsync(int? clientId)
        {
            if (!int.TryParse(User.FindFirst("UserId")?.Value, out var callerId) || callerId <= 0)
                return null;
            if (!clientId.HasValue || clientId == callerId) return callerId;
            if (clientId <= 0) return null;
            var username = User.Identity?.Name;
            if (string.IsNullOrWhiteSpace(username)) return null;
            var isAdmin = await _context.ClientDetails.AsNoTracking()
                .AnyAsync(c => c.Id == callerId && c.Username == username && c.IsAdmin)
                || await _context.tbl_clientdetails.AsNoTracking()
                    .AnyAsync(c => c.ClientID == callerId && c.UserName == username && c.IsAdmin == true);
            if (!isAdmin) return null;
            return await _context.ClientDetails.AsNoTracking().AnyAsync(c => c.Id == clientId)
                || await _context.tbl_clientdetails.AsNoTracking().AnyAsync(c => c.ClientID == clientId)
                ? clientId : null;
        }

        [HttpGet]
        [AllowAnonymous]
        public async Task<IActionResult> List([FromQuery] int? clientId, [FromQuery] int? beforeId)
        {
            if (clientId is not > 0) return BadRequest(new { message = "Client ID is required." });
            var account = clientId.Value;
            var disabled = await _context.NotificationPreferences.AsNoTracking()
                .Where(p => p.ClientId == account && !p.IsEnabled)
                .Select(p => p.SourceKey).ToListAsync();
            var query = _context.Notifications.AsNoTracking()
                .Where(n => n.ClientId == account && n.ReadAt == null);
            if (disabled.Contains("Unsubscribes"))
                query = query.Where(n => n.Source != "UnsubscribeByToken" && n.Source != "OneClick");
            if (disabled.Contains("WebsiteContact"))
                query = query.Where(n => n.Source != "WebsiteContact");
            if (disabled.Contains("WebsiteContactRepeat"))
                query = query.Where(n => n.Source != "WebsiteContactRepeat");
            if (disabled.Contains("BounceBack"))
                query = query.Where(n => n.Source != "BounceBack");
            if (disabled.Contains("AutoReply"))
                query = query.Where(n => n.Source != "AutoReply");
            var unreadCount = await query.CountAsync();
            if (beforeId.HasValue) query = query.Where(n => n.Id < beforeId);
            var rows = await query.OrderByDescending(n => n.Id).Take(21)
                .Select(n => new { n.Id, n.ContactId, n.Email, n.Source, n.CreatedAt,
                    isRead = n.ReadAt != null,
                    contactName = _context.contacts.Where(c => c.id == n.ContactId)
                        .Select(c => c.full_name).FirstOrDefault() })
                .ToListAsync();
            var items = rows.Take(20).ToList();
            return Ok(new { items, unreadCount, hasMore = rows.Count > 20,
                nextCursor = items.Count > 0 ? (int?)items[^1].Id : null });
        }

        [HttpPost("read")]
        public async Task<IActionResult> MarkRead([FromQuery] int? clientId)
        {
            var account = await ResolveClientIdAsync(clientId);
            if (!account.HasValue) return Forbid();
            await _context.Notifications
                .Where(n => n.ClientId == account && n.ReadAt == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(n => n.ReadAt, (DateTime?)DateTime.UtcNow));
            return NoContent();
        }
    }
}
