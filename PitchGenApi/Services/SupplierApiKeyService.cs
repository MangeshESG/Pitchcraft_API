using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using PitchGenApi.Database;

namespace PitchGenApi.Services;

/// <summary>Reads the current encrypted key for each outbound supplier request.</summary>
public sealed class SupplierApiKeyService
{
    private readonly AppDbContext _db;
    private readonly IConfiguration _configuration;

    public SupplierApiKeyService(AppDbContext db, IConfiguration configuration)
    {
        _db = db;
        _configuration = configuration;
    }

    public bool HasKey(string slug) => _db.SupplierAccounts.AsNoTracking()
        .Any(account => account.Slug == slug && account.ApiKeyEncrypted != null);

    public async Task<string?> GetKeyOrNullAsync(string slug, CancellationToken cancellationToken = default)
    {
        var encrypted = await _db.SupplierAccounts.AsNoTracking()
            .Where(account => account.Slug == slug)
            .Select(account => account.ApiKeyEncrypted)
            .SingleOrDefaultAsync(cancellationToken);

        if (string.IsNullOrEmpty(encrypted)) return null;

        var key = await SupplierEncryptionKey.ReadAsync(_db, _configuration, cancellationToken);

        var data = Convert.FromBase64String(encrypted);
        if (data.Length < 28) throw new CryptographicException("Invalid supplier credential.");
        var plaintext = new byte[data.Length - 28];
        using (var aes = new AesGcm(key, 16))
            aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), plaintext);
        return Encoding.UTF8.GetString(plaintext);
    }

    public async Task<string> GetRequiredKeyAsync(string slug, CancellationToken cancellationToken = default) =>
        await GetKeyOrNullAsync(slug, cancellationToken)
        ?? throw new InvalidOperationException($"{slug} API key is not configured in supplier accounts.");

    public async Task<HttpResponseMessage> PostAsync(
        HttpClient client, string slug, string url, HttpContent content,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetRequiredKeyAsync(slug, cancellationToken));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return await client.SendAsync(request, cancellationToken);
    }
}
