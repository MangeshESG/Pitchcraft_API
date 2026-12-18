using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PitchGenApi.Database;
using PitchGenApi.Model;

namespace PitchGenApi.Services;

public sealed class SupplierBalanceService
{
    private readonly AppDbContext _db;
    private readonly SupplierApiKeyService _keys;
    private readonly IHttpClientFactory _clients;
    private readonly ILogger<SupplierBalanceService> _logger;

    public SupplierBalanceService(
        AppDbContext db, SupplierApiKeyService keys,
        IHttpClientFactory clients, ILogger<SupplierBalanceService> logger)
    {
        _db = db;
        _keys = keys;
        _clients = clients;
        _logger = logger;
    }

    public async Task<SupplierAccount?> RefreshAsync(string slug, CancellationToken cancellationToken = default)
    {
        var account = await _db.SupplierAccounts.SingleOrDefaultAsync(
            supplier => supplier.Slug == slug && supplier.SupportsBalanceApi, cancellationToken);
        if (account == null) return null;

        try
        {
            var key = await _keys.GetRequiredKeyAsync(slug, cancellationToken);
            using var request = CreateRequest(slug, key);
            using var client = _clients.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(30);
            using var response = await client.SendAsync(request, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                account.BalanceStatus = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? "auth_error" : "error";
                _logger.LogError("Supplier {Supplier} balance check returned HTTP {StatusCode}.",
                    slug, (int)response.StatusCode);
            }
            else
            {
                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                account.CachedBalance = ParseBalance(slug, document.RootElement);
                account.BalanceStatus = account.CachedBalance == null ? "auth_error" : "ok";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException
            || ex is InvalidOperationException && ex.Message.Contains("SUPPLIER_CREDENTIALS_KEY", StringComparison.Ordinal))
        {
            account.BalanceStatus = "config_error";
            _logger.LogError("Supplier {Supplier} balance check cannot decrypt its API key ({ErrorType}).",
                slug, ex.GetType().Name);
        }
        catch (Exception ex)
        {
            account.BalanceStatus = "error";
            _logger.LogError("Could not refresh {Supplier} balance ({ErrorType}).", slug, ex.GetType().Name);
        }

        account.LastCheckedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
        return account;
    }

    private static HttpRequestMessage CreateRequest(string slug, string key)
    {
        var request = slug switch
        {
            "deepseek" => new HttpRequestMessage(HttpMethod.Get, "https://api.deepseek.com/user/balance"),
            "zerobounce" => new HttpRequestMessage(HttpMethod.Post,
                "https://api.zerobounce.net/v2/getcredits")
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["api_key"] = key })
            },
            "hunter" => new HttpRequestMessage(HttpMethod.Get, "https://api.hunter.io/v2/account"),
            "prospeo" => new HttpRequestMessage(HttpMethod.Get, "https://api.prospeo.io/account-information"),
            _ => throw new InvalidOperationException("Unsupported supplier.")
        };

        if (slug == "deepseek")
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        else if (slug == "hunter")
            request.Headers.Add("X-API-KEY", key);
        else if (slug == "prospeo")
            request.Headers.Add("X-KEY", key);

        return request;
    }

    private static string? ParseBalance(string slug, JsonElement root)
    {
        switch (slug)
        {
            case "deepseek":
                if (!root.TryGetProperty("balance_infos", out var balances)
                    || balances.ValueKind != JsonValueKind.Array) return null;
                var amounts = balances.EnumerateArray()
                    .Select(item => item.GetProperty("total_balance").ToString() + " "
                        + item.GetProperty("currency").GetString())
                    .ToArray();
                return amounts.Length == 0 ? null : string.Join(" / ", amounts);
            case "zerobounce":
                if (!root.TryGetProperty("Credits", out var credits) || credits.ToString() == "-1") return null;
                return credits.ToString() + " credits";
            case "hunter":
                if (!root.TryGetProperty("data", out var data)
                    || !data.TryGetProperty("requests", out var requests)) return null;
                if (requests.TryGetProperty("credits", out var pool)
                    && pool.TryGetProperty("remaining", out var remaining))
                    return remaining.ToString() + " credits";
                var quotas = new List<string>();
                foreach (var name in new[] { "searches", "verifications" })
                    if (requests.TryGetProperty(name, out var quota)
                        && quota.TryGetProperty("remaining", out var value))
                        quotas.Add(value + " " + name);
                return quotas.Count == 0 ? null : string.Join(" / ", quotas);
            case "prospeo":
                return root.TryGetProperty("response", out var body)
                    && body.TryGetProperty("remaining_credits", out var balance)
                    ? balance + " credits" : null;
            default:
                return null;
        }
    }
}
