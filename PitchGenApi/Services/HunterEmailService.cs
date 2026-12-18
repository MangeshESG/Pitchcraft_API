namespace PitchGenApi.Services
{
    using System.Diagnostics;
    using System.Text.Json;
    using PitchGenApi.Interfaces;
    using PitchGenApi.Model;
    using PitchGenApi.Model.DTOs;

    /// <summary>
    /// Hunter.io Email Finder, used as the stage after the AI search.
    ///
    /// Hunter is asked for one address and answers with a 0-100 score, which is
    /// read on the same scale as the model's own confidence so the two can be
    /// compared directly by the caller. Only the Email Finder endpoint is
    /// called: one request per unlock, never a domain crawl.
    /// </summary>
    public class HunterEmailService : IHunterEmailService
    {
        private const string FinderEndpoint = "https://api.hunter.io/v2/email-finder";

        /// <summary>Used when Hunter:ConfidenceThreshold is absent or nonsensical.</summary>
        private const int DefaultConfidenceThreshold = 80;

        /// <summary>
        /// Hunter's own cap on how long it may spend, in seconds. The documented
        /// range is 3-20; 10 is its default and is kept here so a slow lookup
        /// cannot hold the unlock open indefinitely.
        /// </summary>
        private const int MaxDurationSeconds = 10;

        private readonly HttpClient _httpClient;
        private readonly IConfiguration _configuration;
        private readonly SupplierApiKeyService _supplierKeys;
        private readonly ILogger<HunterEmailService> _logger;

        public HunterEmailService(
            HttpClient httpClient,
            IConfiguration configuration,
            SupplierApiKeyService supplierKeys,
            ILogger<HunterEmailService> logger)
        {
            _httpClient = httpClient;
            _configuration = configuration;
            _supplierKeys = supplierKeys;
            _logger = logger;
        }

        public bool IsConfigured => _supplierKeys.HasKey("hunter");

        public int ConfidenceThreshold
        {
            get
            {
                var configured = _configuration.GetValue<int?>("Hunter:ConfidenceThreshold");

                // Outside 1-100 the setting cannot mean anything: 0 would never
                // escalate and above 100 would always escalate.
                return configured is > 0 and <= 100
                    ? configured.Value
                    : DefaultConfidenceThreshold;
            }
        }

        public async Task<HunterLookupResult> FindEmailAsync(
            HunterLookupRequest request,
            CancellationToken cancellationToken = default)
        {
            var apiKey = await _supplierKeys.GetKeyOrNullAsync("hunter", cancellationToken);

            if (apiKey == null)
                return HunterLookupResult.Skipped("Hunter API key is not configured in supplier accounts.");

            var result = new HunterLookupResult
            {
                ApiKeyConfigured = true,
                Endpoint = FinderEndpoint
            };

            var (domain, domainSource) = ResolveDomain(request);
            var company = Clean(request.Company);
            var fullName = Clean(request.FullName);

            // Hunter matches a person against an employer. Without a name, or
            // without anything naming the employer, there is nothing to ask.
            if (fullName == null)
            {
                result.RejectedBecause = "No contact name was available to search with.";
                return result;
            }

            if (domain == null && company == null)
            {
                result.RejectedBecause =
                    "No company domain or company name was available to search with. " +
                    "Nothing supplied pointed at a real company website.";
                return result;
            }

            result.Domain = domain;
            result.DomainSource = domain == null
                ? "no usable domain; searched by company name instead"
                : domainSource;

            var query = new List<KeyValuePair<string, string>>();

            if (domain != null)
                query.Add(new("domain", domain));
            else
                query.Add(new("company", company!));

            // first_name/last_name is the pair Hunter matches on best; full_name
            // is its documented fallback for names that will not split.
            var (firstName, lastName) = SplitName(fullName);

            if (firstName != null && lastName != null)
            {
                query.Add(new("first_name", firstName));
                query.Add(new("last_name", lastName));
            }
            else
            {
                query.Add(new("full_name", fullName));
            }

            query.Add(new("max_duration", MaxDurationSeconds.ToString()));

            // Kept without the key so the trace can be shown to an admin.
            result.RequestUrl = FinderEndpoint + "?" + string.Join(
                "&",
                query.Select(pair =>
                    Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));

            var url = result.RequestUrl + "&api_key=" + Uri.EscapeDataString(apiKey);
            var timer = Stopwatch.StartNew();

            try
            {
                using var httpRequest = new HttpRequestMessage(HttpMethod.Get, url);
                using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);

                result.HttpStatus = (int)response.StatusCode;

                // Read as text first so the payload survives into the trace even
                // when it turns out not to be the JSON we expect.
                var rawBody = await response.Content.ReadAsStringAsync(cancellationToken);
                result.RawResponse = rawBody;

                HunterEmailFinderResponseDto? parsed = null;

                try
                {
                    parsed = JsonSerializer.Deserialize<HunterEmailFinderResponseDto>(rawBody);
                }
                catch (JsonException ex)
                {
                    result.RejectedBecause = "Hunter returned unreadable JSON: " + ex.Message;
                }

                if (result.RejectedBecause == null && !response.IsSuccessStatusCode)
                {
                    var error = parsed?.Errors?.FirstOrDefault();
                    var detail = error?.Details;

                    // Hunter's statuses mean the account, not the person:
                    // 401 no valid key, 403 rate limit (or a plan without
                    // access), 429 the monthly usage limit. 451 is a person who
                    // asked not to be processed, which is a miss, not health.
                    result.HealthIssue = (int)response.StatusCode switch
                    {
                        401 => StageHealthIssues.InvalidKey,
                        403 when error?.Id?.Contains("access") == true => StageHealthIssues.NoAccess,
                        403 => StageHealthIssues.RateLimited,
                        429 => StageHealthIssues.OutOfCredits,
                        >= 500 => StageHealthIssues.Unavailable,
                        _ => null
                    };

                    if (result.HealthIssue != null)
                    {
                        _logger.LogWarning(
                            "Hunter account problem: {Issue} (HTTP {Status}, {Detail}).",
                            result.HealthIssue, result.HttpStatus, detail);
                    }

                    result.RejectedBecause =
                        $"Hunter replied {(int)response.StatusCode} {response.StatusCode}" +
                        (string.IsNullOrWhiteSpace(detail) ? "." : ": " + detail);
                }

                if (result.RejectedBecause == null)
                {
                    var data = parsed?.Data;
                    var email = data?.Email?.Trim();

                    result.Score = data?.Score ?? 0;
                    result.VerificationStatus = data?.Verification?.Status;
                    result.Position = data?.Position;
                    result.SourceCount = data?.Sources?.Count ?? 0;

                    if (!string.IsNullOrWhiteSpace(data?.Domain))
                        result.Domain = data.Domain;

                    result.RejectedBecause =
                        string.IsNullOrWhiteSpace(email)
                            ? "Hunter found no address for this person at " +
                              (domain ?? company) + "."
                        : !System.Net.Mail.MailAddress.TryCreate(email, out _)
                            ? "Hunter returned '" + email + "', which is not a valid address."
                        : null;

                    if (result.RejectedBecause == null)
                        result.Email = email;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                result.RejectedBecause = "The Hunter call timed out.";
            }
            catch (HttpRequestException ex)
            {
                result.RejectedBecause = "The Hunter call failed: " + ex.Message;
                result.HealthIssue = StageHealthIssues.Unavailable;
                _logger.LogWarning(ex, "Hunter email-finder call failed.");
            }
            finally
            {
                timer.Stop();
                result.ElapsedMs = (int)timer.ElapsedMilliseconds;
            }

            return result;
        }

        /// <summary>
        /// The domain to ask Hunter about, and which input it came from.
        ///
        /// What the AI search found comes first. It is the only input here
        /// produced by actually researching this person; the extension's values
        /// are scraped from the profile page and are frequently the company's
        /// LinkedIn URL rather than its website. Returns a null domain when none
        /// of the inputs yields a real company domain.
        /// </summary>
        private static (string? Domain, string? Source) ResolveDomain(HunterLookupRequest request)
        {
            var candidates = new (string? Value, string Source)[]
            {
                (request.AiWebsite, "the company website the AI search reported"),
                (DomainOfEmail(request.EmailHint), "the domain of the address the AI search found"),
                (request.Domain, "the domain the extension read from the page"),
                (request.CompanyUrl, "the company URL the extension read from the page")
            };

            foreach (var (value, source) in candidates)
            {
                var domain = NormaliseDomain(value);

                if (domain != null)
                    return (domain, source);
            }

            return (null, null);
        }

        private static string? DomainOfEmail(string? email) =>
            PitchGenApi.Helpers.DomainNames.DomainOfEmail(email);

        /// <summary>
        /// Reduces anything domain-shaped - "https://www.acme.com/about",
        /// "ACME.com", "acme.com:443" - to "acme.com". Returns null for text
        /// that is not a domain at all, and for any host that cannot be an
        /// employer (see <see cref="PitchGenApi.Helpers.DomainNames.NonCompanyDomains"/>).
        /// </summary>
        private static string? NormaliseDomain(string? value) =>
            PitchGenApi.Helpers.DomainNames.NormaliseDomain(value);

        /// <summary>
        /// Splits a display name into the first and last name Hunter matches on.
        /// Middle names and initials are dropped; a single-word name returns
        /// (null, null) so the caller falls back to full_name.
        /// </summary>
        private static (string? First, string? Last) SplitName(string fullName)
        {
            var parts = fullName
                .Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                // Initials and honorific dots carry no matching value.
                .Where(part => part.Trim('.').Length > 1)
                .ToArray();

            return parts.Length >= 2
                ? (parts[0], parts[^1])
                : (null, null);
        }

        private static string? Clean(string? value) =>
            string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
