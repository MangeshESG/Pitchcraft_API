using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PitchGenApi.Database;
using PitchGenApi.Interfaces;
using PitchGenApi.Model;
using PitchGenApi.Services;

namespace PitchGenApi.Controllers;

[ApiController]
[Authorize]
[Route("api/admin/suppliers")]
public class SupplierAccountsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly ISuperAdminGuard _guard;
    private readonly IConfiguration _configuration;
    private readonly SupplierBalanceService _balances;

    public SupplierAccountsController(AppDbContext db, ISuperAdminGuard guard,
        IConfiguration configuration, SupplierBalanceService balances)
    {
        _db = db;
        _guard = guard;
        _configuration = configuration;
        _balances = balances;
    }

    [HttpGet]
    public async Task<IActionResult> List()
    {
        var check = await _guard.AuthorizeAsync(User);
        if (!check.IsAllowed) return StatusCode(check.StatusCode, new { message = check.Message });

        var accounts = await _db.SupplierAccounts.AsNoTracking()
            .OrderBy(x => x.Name)
            .Select(x => new
            {
                x.Slug, x.Name, x.LoginUrl, x.UsageUrl, x.PortalUsername,
                HasApiKey = x.ApiKeyEncrypted != null,
                HasPortalPassword = x.PortalPasswordEncrypted != null,
                x.UpdatedAt, x.SupportsBalanceApi, x.CachedBalance,
                x.BalanceStatus, x.LastCheckedAt
            }).ToListAsync();
        return Ok(accounts);
    }

    [HttpPost("{slug}/refresh-balance")]
    public async Task<IActionResult> RefreshBalance(string slug, CancellationToken cancellationToken)
    {
        var check = await _guard.AuthorizeAsync(User, cancellationToken);
        if (!check.IsAllowed) return StatusCode(check.StatusCode, new { message = check.Message });

        var account = await _balances.RefreshAsync(slug, cancellationToken);
        if (account == null) return NotFound(new { message = "Supplier does not support balance polling." });
        return Ok(new
        {
            account.Slug, account.CachedBalance, account.BalanceStatus, account.LastCheckedAt
        });
    }

    public sealed class UpdateRequest
    {
        public string LoginUrl { get; set; } = "";
        public string UsageUrl { get; set; } = "";
        public string? PortalUsername { get; set; }
        public string? ApiKey { get; set; }
        public string? PortalPassword { get; set; }
    }

    [HttpPut("{slug}")]
    public async Task<IActionResult> Update(string slug, [FromBody] UpdateRequest request)
    {
        var check = await _guard.AuthorizeAsync(User);
        if (!check.IsAllowed) return StatusCode(check.StatusCode, new { message = check.Message });
        var account = await _db.SupplierAccounts.SingleOrDefaultAsync(x => x.Slug == slug);
        if (account == null) return NotFound();
        if (!IsHttpsUrl(request.LoginUrl) || !IsHttpsUrl(request.UsageUrl))
            return BadRequest(new { message = "Login and usage URLs must be HTTPS links." });

        byte[] key;
        try { key = await SupplierEncryptionKey.ReadAsync(_db, _configuration); }
        catch (InvalidOperationException) { return StatusCode(503, new { message = "Supplier encryption key is not configured." }); }

        account.LoginUrl = request.LoginUrl.Trim();
        account.UsageUrl = request.UsageUrl.Trim();
        account.PortalUsername = request.PortalUsername?.Trim();
        if (request.ApiKey != null)
        {
            account.ApiKeyEncrypted = request.ApiKey.Length == 0 ? null : Encrypt(request.ApiKey, key);
            if (account.SupportsBalanceApi)
            {
                account.CachedBalance = null;
                account.BalanceStatus = "error";
                account.LastCheckedAt = null;
            }
        }
        if (request.PortalPassword != null) account.PortalPasswordEncrypted = request.PortalPassword.Length == 0 ? null : Encrypt(request.PortalPassword, key);
        account.UpdatedAt = DateTime.UtcNow;
        _db.SupplierCredentialAudits.Add(new SupplierCredentialAudit
        {
            SupplierSlug = slug, ClientId = check.CallerId, Action = "update", CreatedAt = DateTime.UtcNow
        });
        await _db.SaveChangesAsync();
        return NoContent();
    }

    [HttpPost("{slug}/reveal/{field}")]
    public async Task<IActionResult> Reveal(string slug, string field)
    {
        var check = await _guard.AuthorizeAsync(User);
        if (!check.IsAllowed) return StatusCode(check.StatusCode, new { message = check.Message });
        var account = await _db.SupplierAccounts.AsNoTracking().SingleOrDefaultAsync(x => x.Slug == slug);
        if (account == null) return NotFound();
        if (field is not ("api-key" or "portal-password")) return BadRequest();
        var encrypted = field == "api-key" ? account.ApiKeyEncrypted : account.PortalPasswordEncrypted;
        if (encrypted == null) return NotFound();

        byte[] key;
        try { key = await SupplierEncryptionKey.ReadAsync(_db, _configuration); }
        catch (InvalidOperationException) { return StatusCode(503, new { message = "Supplier encryption key is not configured." }); }
        string value;
        try { value = Decrypt(encrypted, key); }
        catch (CryptographicException) { return StatusCode(500, new { message = "Credential could not be decrypted." }); }

        _db.SupplierCredentialAudits.Add(new SupplierCredentialAudit
        {
            SupplierSlug = slug, ClientId = check.CallerId,
            Action = "reveal:" + field, CreatedAt = DateTime.UtcNow
        });
        await _db.SaveChangesAsync();
        Response.Headers.CacheControl = "no-store";
        return Ok(new { value });
    }

    private static bool IsHttpsUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

    private static string Encrypt(string value, byte[] key)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plaintext = Encoding.UTF8.GetBytes(value);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16)) aes.Encrypt(nonce, plaintext, ciphertext, tag);
        return Convert.ToBase64String(nonce.Concat(tag).Concat(ciphertext).ToArray());
    }

    private static string Decrypt(string value, byte[] key)
    {
        var data = Convert.FromBase64String(value);
        if (data.Length < 28) throw new CryptographicException("Invalid credential.");
        var plaintext = new byte[data.Length - 28];
        using (var aes = new AesGcm(key, 16))
            aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), plaintext);
        return Encoding.UTF8.GetString(plaintext);
    }
}
