using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using PitchGenApi.Database;
using PitchGenApi.Model;

namespace PitchGenApi.Services;

public class AuthSessionService
{
    private const string CookieName = "pk_session";
    private readonly AppDbContext _context;

    public AuthSessionService(AppDbContext context) => _context = context;

    public async Task<Guid> CreateAsync(int clientId, bool persistent, HttpResponse response)
    {
        var now = DateTime.UtcNow;
        var session = new AuthSession
        {
            Id = Guid.NewGuid(), ClientId = clientId, CreatedAt = now,
            ExpiresAt = now.Add(persistent ? TimeSpan.FromDays(30) : TimeSpan.FromMinutes(60)),
            IsPersistent = persistent
        };
        var secret = NewSecret();
        session.RefreshTokenHash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(secret));
        _context.AuthSessions.Add(session);
        await _context.SaveChangesAsync();
        SetCookie(response, session, secret);
        return session.Id;
    }

    public async Task<(AuthSession Session, ClientDetails User)?> RefreshAsync(HttpRequest request, HttpResponse response)
    {
        if (!request.Cookies.TryGetValue(CookieName, out var cookie)) return null;
        var parts = cookie.Split('.', 2);
        if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out var id)) return null;

        var session = await _context.AuthSessions.FirstOrDefaultAsync(item => item.Id == id);
        if (session == null || session.RevokedAt != null || session.ExpiresAt <= DateTime.UtcNow)
        {
            ClearCookie(response);
            return null;
        }
        var user = await _context.ClientDetails.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == session.ClientId && !item.IsSuspended);
        if (user == null)
        {
            await RevokeAllAsync(session.ClientId);
            ClearCookie(response);
            return null;
        }

        var suppliedHash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(parts[1]));
        if (!CryptographicOperations.FixedTimeEquals(suppliedHash, session.RefreshTokenHash))
        {
            session.RevokedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();
            ClearCookie(response);
            return null;
        }

        if (!session.IsPersistent)
        {
            session.ExpiresAt = DateTime.UtcNow.AddMinutes(60);
            await _context.SaveChangesAsync();
        }
        return (session, user);
    }

    public async Task RevokeAsync(Guid id)
    {
        await _context.AuthSessions.Where(item => item.Id == id && item.RevokedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.RevokedAt, DateTime.UtcNow));
    }

    public async Task RevokeAllAsync(int clientId)
    {
        await _context.AuthSessions.Where(item => item.ClientId == clientId && item.RevokedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.RevokedAt, DateTime.UtcNow));
    }

    public static void ClearCookie(HttpResponse response) => response.Cookies.Delete(CookieName,
        new CookieOptions { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/api/login" });

    private static string NewSecret() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static void SetCookie(HttpResponse response, AuthSession session, string secret)
    {
        var localUi = response.HttpContext.Request.Headers.Origin.ToString()
            .StartsWith("http://localhost:3000", StringComparison.OrdinalIgnoreCase);
        response.Cookies.Append(CookieName, $"{session.Id:N}.{secret}", new CookieOptions
        {
            HttpOnly = true, Secure = true, SameSite = localUi ? SameSiteMode.None : SameSiteMode.Lax,
            Path = "/api/login",
            Expires = session.IsPersistent ? new DateTimeOffset(session.ExpiresAt, TimeSpan.Zero) : null
        });
    }
}
