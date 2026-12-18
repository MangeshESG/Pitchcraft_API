namespace PitchGenApi.Services
{
    using System.Diagnostics;
    using System.Text.Json;
    using PitchGenApi.Interfaces;
    using PitchGenApi.Model;
    using PitchGenApi.Model.DTOs;

    /// <summary>
    /// ZeroBounce v2 email validation, asked about one address at a time.
    ///
    /// Three things about this API shape the code here.
    ///
    /// It answers 200 with <c>{"error": "..."}</c> for a bad key or an empty
    /// credit balance, so a successful HTTP status is not a verdict and the
    /// body has to be read before anything is believed.
    ///
    /// It answers "unknown" rather than waiting when a mail server is slow or
    /// defensive, and documents that unknown results are never charged. So a
    /// timeout is not a failure worth retrying here: the API has already made
    /// that trade, and the <c>timeout</c> parameter is how we tell it where to
    /// make it. Ours is deliberately a few seconds under the HttpClient's, so a
    /// slow mail server comes back as a verdict rather than as a dead stage.
    ///
    /// It validates; it never discovers. Nothing in this class can produce an
    /// address, which is the whole reason the stage that uses it runs last.
    /// </summary>
    public class ZeroBounceEmailService : IZeroBounceEmailService
    {
        /// <summary>
        /// The region-neutral host. ZeroBounce also publishes api-us and api-eu
        /// hosts; both process data in their own region, so which one is used
        /// is a data-residency decision rather than a performance one and is
        /// left to configuration.
        /// </summary>
        private const string DefaultBaseUrl = "https://api.zerobounce.net/v2";

        /// <summary>
        /// Seconds given to ZeroBounce before it gives up and answers
        /// "unknown". Its own documented range is 3-60 and its default is 30,
        /// which is longer than this stage should hold a bulk run open for.
        /// </summary>
        private const int DefaultTimeoutSeconds = 15;

        private readonly HttpClient _httpClient;
        private readonly IConfiguration _configuration;
        private readonly SupplierApiKeyService _supplierKeys;
        private readonly ILogger<ZeroBounceEmailService> _logger;

        public ZeroBounceEmailService(
            HttpClient httpClient,
            IConfiguration configuration,
            SupplierApiKeyService supplierKeys,
            ILogger<ZeroBounceEmailService> logger)
        {
            _httpClient = httpClient;
            _configuration = configuration;
            _supplierKeys = supplierKeys;
            _logger = logger;
        }

        private string BaseUrl
        {
            get
            {
                var configured = _configuration["ZeroBounce:BaseUrl"];

                return string.IsNullOrWhiteSpace(configured)
                    ? DefaultBaseUrl
                    : configured.Trim().TrimEnd('/');
            }
        }

        /// <summary>Clamped to the 3-60 range the API documents, so a typo cannot be rejected as a bad request.</summary>
        private int TimeoutSeconds
        {
            get
            {
                var configured = _configuration.GetValue<int?>("ZeroBounce:TimeoutSeconds")
                    ?? DefaultTimeoutSeconds;

                return Math.Clamp(configured, 3, 60);
            }
        }

        public bool IsConfigured => _supplierKeys.HasKey("zerobounce");

        public async Task<ZeroBounceLookupResult> VerifyAsync(
            string email,
            string? signupIp = null,
            CancellationToken cancellationToken = default)
        {
            var endpoint = BaseUrl + "/validate";
            var apiKey = await _supplierKeys.GetKeyOrNullAsync("zerobounce", cancellationToken);

            if (apiKey == null)
            {
                var skipped = ZeroBounceLookupResult.Skipped(
                    "ZeroBounce API key is not configured in supplier accounts, so the address was not verified.");

                skipped.Endpoint = endpoint;
                return skipped;
            }

            var result = new ZeroBounceLookupResult
            {
                ApiKeyConfigured = true,
                Endpoint = endpoint,
                Address = email?.Trim()
            };

            if (string.IsNullOrWhiteSpace(email))
            {
                result.RejectedBecause = "No address was available to verify.";
                return result;
            }

            var query =
                "?api_key=" + Uri.EscapeDataString(apiKey) +
                "&email=" + Uri.EscapeDataString(email.Trim()) +
                "&timeout=" + TimeoutSeconds;

            if (!string.IsNullOrWhiteSpace(signupIp))
                query += "&ip_address=" + Uri.EscapeDataString(signupIp.Trim());

            // The key is the one thing in that query string that must never
            // reach a trace, a log or an admin panel, so what is recorded is
            // the URL with it taken out rather than the URL that was sent.
            result.RequestUrl = endpoint +
                query.Replace(Uri.EscapeDataString(apiKey), "[redacted]");

            var timer = Stopwatch.StartNew();

            try
            {
                using var response = await _httpClient.GetAsync(
                    endpoint + query, cancellationToken);

                result.HttpStatus = (int)response.StatusCode;

                // Read as text first so the payload survives into the trace
                // even when it turns out not to be the JSON we expect.
                var rawBody = await response.Content.ReadAsStringAsync(cancellationToken);
                result.RawResponse = rawBody;

                if (!response.IsSuccessStatusCode)
                {
                    result.RejectedBecause =
                        $"ZeroBounce replied {(int)response.StatusCode} {response.StatusCode}.";

                    result.HealthIssue = StageHealthIssues.FromHttpStatus(result.HttpStatus)
                        ?? (result.HttpStatus is 400 ? null : StageHealthIssues.Unavailable);

                    return result;
                }

                ZeroBounceValidateResponseDto? parsed;

                try
                {
                    parsed = JsonSerializer.Deserialize<ZeroBounceValidateResponseDto>(rawBody);
                }
                catch (JsonException ex)
                {
                    result.RejectedBecause = "ZeroBounce returned unreadable JSON: " + ex.Message;
                    result.HealthIssue = StageHealthIssues.Unavailable;
                    return result;
                }

                // A 200 carrying an error is how a bad key and an empty credit
                // balance both arrive. Worth a log line rather than a silent
                // skip: every verification for every client fails this way, and
                // the stage would otherwise just look permanently unlucky.
                if (!string.IsNullOrWhiteSpace(parsed?.Error))
                {
                    result.RejectedBecause = "ZeroBounce refused the request: " + parsed.Error.Trim();

                    // "Invalid API Key or your account ran out of credits" is
                    // one sentence for two causes, so it stays one issue.
                    var said = parsed.Error.ToLowerInvariant();
                    result.HealthIssue =
                        said.Contains("credit") && said.Contains("key") ? StageHealthIssues.KeyOrCredits
                        : said.Contains("credit") ? StageHealthIssues.OutOfCredits
                        : said.Contains("key") ? StageHealthIssues.InvalidKey
                        : said.Contains("limit") ? StageHealthIssues.RateLimited
                        : StageHealthIssues.KeyOrCredits;

                    _logger.LogWarning(
                        "ZeroBounce refused a validation request: {Error}. " +
                        "Check the ZeroBounce supplier account key and credit balance.",
                        parsed.Error.Trim());

                    return result;
                }

                result.Address = string.IsNullOrWhiteSpace(parsed?.Address)
                    ? result.Address
                    : parsed!.Address!.Trim();

                result.Status = parsed?.Status?.Trim();
                result.SubStatus = string.IsNullOrWhiteSpace(parsed?.SubStatus)
                    ? null
                    : parsed!.SubStatus!.Trim();

                result.FreeEmail = parsed?.FreeEmail.Value;
                result.CatchAllDomain = parsed?.CatchAllDomain.Value;
                result.MxFound = parsed?.MxFound.Value;

                result.DidYouMean = Clean(parsed?.DidYouMean);
                result.Domain = Clean(parsed?.Domain);
                result.DomainAgeDays = Clean(parsed?.DomainAgeDays.Value);
                result.SmtpProvider = Clean(parsed?.SmtpProvider);
                result.MxRecord = Clean(parsed?.MxRecord);
                result.FirstName = Clean(parsed?.FirstName);
                result.LastName = Clean(parsed?.LastName);
                result.Gender = Clean(parsed?.Gender);
                result.ProcessedAt = Clean(parsed?.ProcessedAt);

                if (!result.Answered)
                {
                    result.RejectedBecause = string.IsNullOrWhiteSpace(result.Status)
                        ? "ZeroBounce returned no status for this address."
                        : "ZeroBounce returned an unrecognised status '" + result.Status + "'.";

                    // A 200 with no verdict in it is not "not deliverable": the
                    // address was never judged. Reported as a stage to check.
                    result.HealthIssue = StageHealthIssues.Unavailable;

                    _logger.LogWarning(
                        "ZeroBounce answered without a usable status: {Body}",
                        rawBody.Length > 300 ? rawBody[..300] : rawBody);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The HttpClient gave up before ZeroBounce did. Its own timeout
                // parameter is set below the client's precisely so this is the
                // unusual case rather than the normal one for a slow server.
                result.RejectedBecause = "The ZeroBounce call timed out.";
            }
            catch (HttpRequestException ex)
            {
                result.RejectedBecause = "The ZeroBounce call failed: " + ex.Message;
                result.HealthIssue = StageHealthIssues.Unavailable;
                _logger.LogWarning(ex, "ZeroBounce validate call failed.");
            }
            finally
            {
                timer.Stop();
                result.ElapsedMs = (int)timer.ElapsedMilliseconds;
            }

            return result;
        }

        public async Task<int?> GetCreditBalanceAsync(CancellationToken cancellationToken = default)
        {
            var apiKey = await _supplierKeys.GetKeyOrNullAsync("zerobounce", cancellationToken);

            if (apiKey == null)
                return null;

            try
            {
                var url = BaseUrl + "/getcredits?api_key=" + Uri.EscapeDataString(apiKey);

                using var response = await _httpClient.GetAsync(url, cancellationToken);

                if (!response.IsSuccessStatusCode)
                    return null;

                var rawBody = await response.Content.ReadAsStringAsync(cancellationToken);

                using var document = JsonDocument.Parse(rawBody);

                if (!document.RootElement.TryGetProperty("Credits", out var credits))
                    return null;

                // Documented as a number, delivered as a string. -1 is passed
                // through as it comes: it is how ZeroBounce reports an invalid
                // key, and flattening it to null would lose that.
                return credits.ValueKind switch
                {
                    JsonValueKind.Number => credits.GetInt32(),
                    JsonValueKind.String =>
                        int.TryParse(credits.GetString(), out var parsed) ? parsed : null,
                    _ => null
                };
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
            {
                _logger.LogWarning(ex, "The ZeroBounce credit balance could not be read.");
                return null;
            }
        }

        /// <summary>
        /// ZeroBounce sends absent values as both null and "", and the two mean
        /// the same thing to everything that reads them.
        /// </summary>
        private static string? Clean(string? value) =>
            string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
