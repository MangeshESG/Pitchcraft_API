using System.Globalization;
using System.Text;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PitchGenApi.Model;

namespace PitchGenApi.Services
{
    /// <summary>
    /// DeepSeek's Search API: POST /v1/tools/search, a raw search engine that
    /// returns ranked web pages. Not a model endpoint — there is no prompt, no
    /// system instruction and no token usage. A short query string goes in,
    /// titles, summaries and links come out.
    ///
    /// Used by Insights in place of a search-capable model. The difference is
    /// the whole point: a model with a server-side web_search tool bills every
    /// token it spends deciding what to search for and reading what it found,
    /// which on a ten-contact batch is the dominant cost of a run. This bills
    /// $0.75 per thousand successful requests and leaves the reading to the
    /// Qwen step that was going to run anyway.
    /// </summary>
    public sealed class DeepSeekSearchService
    {
        /// <summary>
        /// $0.75 per 1,000 successful requests, as published. A constant rather
        /// than a ModelRates row because it is not priced per token and there
        /// is no model to look up: the rate table has nowhere to put it.
        /// </summary>
        private const decimal PricePerRequest = 0.75m / 1000m;

        /// <summary>
        /// The API's own ceiling on the query. Nothing like this long is a
        /// useful query — it is here only so a mistyped template is rejected by
        /// us, with a readable reason, rather than by the API.
        /// </summary>
        public const int MaxQueryLength = 10000;

        /// <summary>
        /// 408, 429 and 5xx are the statuses the API documents as worth
        /// retrying. 402 (no balance) and the other 4xx are not: they fail the
        /// same way the second time, only later.
        /// </summary>
        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

        private readonly HttpClient _httpClient;
        private readonly SupplierApiKeyService _supplierKeys;
        private readonly string _baseUrl;

        public DeepSeekSearchService(
            HttpClient httpClient,
            IOptions<DeepSeekSettings> options,
            SupplierApiKeyService supplierKeys)
        {
            _httpClient = httpClient;
            _supplierKeys = supplierKeys;
            _baseUrl = string.IsNullOrWhiteSpace(options.Value.BaseUrl)
                ? "https://api.deepseek.com"
                : options.Value.BaseUrl.TrimEnd('/');

            _httpClient.Timeout = TimeSpan.FromSeconds(60);
            _httpClient.DefaultRequestHeaders.Clear();
            _httpClient.DefaultRequestHeaders.Add("Accept", "application/json");
        }

        /// <summary>One result page, as the Insight step is given it.</summary>
        public sealed record SearchHit(
            double RerankScore,
            string Title,
            string Url,
            string Snippet,
            string Summary,
            string? SiteName,
            string? Date,
            int Authority);

        /// <summary>
        /// One search. <see cref="Billable"/> is the API's own rule — HTTP 200
        /// with a non-empty results array — so a run's recorded cost matches
        /// what DeepSeek will invoice rather than how many times we asked.
        /// </summary>
        public sealed class SearchOutcome
        {
            public bool IsSuccess { get; init; }
            public string? Error { get; init; }
            public IReadOnlyList<SearchHit> Hits { get; init; } = Array.Empty<SearchHit>();
            public bool Billable { get; init; }
            public decimal Cost => Billable ? PricePerRequest : 0m;

            /// <summary>Requests actually sent, retries included. For diagnosis only — unbilled attempts cost nothing.</summary>
            public int Attempts { get; init; }
        }

        /// <summary>
        /// Runs one text search.
        /// </summary>
        /// <param name="query">
        /// The search query, with DeepSeek's operators (site:, lang:, after:,
        /// -"phrase") intact. This is a search box, not a prompt.
        /// </param>
        /// <param name="oriQuestion">
        /// The question that prompted the search, used by the engine to
        /// interpret the query. Documented as improving query understanding
        /// only: it does not filter results, so nothing that must be enforced
        /// belongs here.
        /// </param>
        /// <param name="count">Results to return, 1-50.</param>
        public async Task<SearchOutcome> SearchAsync(
            string query,
            string? oriQuestion,
            int count,
            CancellationToken cancellationToken)
        {
            query = (query ?? "").Trim();

            if (query.Length == 0)
                return new SearchOutcome { Error = "The search query is empty. Check the DeepSeek Search query template in Admin > Prompts." };

            if (query.Length > MaxQueryLength)
                return new SearchOutcome { Error = $"The search query is {query.Length:N0} characters; the API accepts at most {MaxQueryLength:N0}." };

            var body = new Dictionary<string, object>
            {
                ["type"] = "text",
                ["query"] = query,
                ["count"] = Math.Clamp(count, 1, 50),

                // The page text is not fetched: `summary` is 600-800 characters
                // written for a model to read, which is exactly what the Insight
                // step does with it. Turning content on would multiply that
                // step's input tokens by the length of every page found, which
                // is the cost this whole change exists to remove.
                ["need_content"] = false
            };

            var question = (oriQuestion ?? "").Trim();
            if (question.Length > 0)
                body["ori_question"] = Truncate(question, MaxQueryLength);

            var payload = JsonConvert.SerializeObject(body);

            for (var attempt = 1; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string problem;
                bool worthRetrying;

                try
                {
                    using var content = new StringContent(payload, Encoding.UTF8, "application/json");

                    var response = await _supplierKeys.PostAsync(
                        _httpClient, "deepseek", $"{_baseUrl}/v1/tools/search", content, cancellationToken);

                    var responseContent = await response.Content.ReadAsStringAsync(cancellationToken);

                    if (response.IsSuccessStatusCode)
                        return Read(responseContent, attempt);

                    var status = (int)response.StatusCode;

                    problem = status switch
                    {
                        401 => "The DeepSeek API key was rejected (401). Check the supplier account.",
                        402 => "The DeepSeek account has no balance (402). Top it up and run again.",
                        429 => "DeepSeek's search rate limit was hit (429).",
                        _ => $"DeepSeek search error ({status}): {Truncate(ReadErrorMessage(responseContent), 300)}"
                    };

                    worthRetrying = status is 408 or 429 || status >= 500;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (TaskCanceledException)
                {
                    problem = $"The DeepSeek search timed out after {_httpClient.Timeout.TotalSeconds:N0} seconds.";
                    worthRetrying = true;
                }
                catch (Exception ex)
                {
                    problem = "The DeepSeek search failed: " + ex.Message;
                    worthRetrying = false;
                }

                if (!worthRetrying || attempt == 2)
                    return new SearchOutcome { Error = problem, Attempts = attempt };

                await Task.Delay(RetryDelay, cancellationToken);
            }
        }

        /// <summary>
        /// Reads a 200. An empty results array is a success, not an error: the
        /// question has no answer on the web, which is a finding, and DeepSeek
        /// does not bill for it.
        /// </summary>
        private static SearchOutcome Read(string responseContent, int attempt)
        {
            JObject parsed;

            try
            {
                parsed = JObject.Parse(responseContent);
            }
            catch (JsonException ex)
            {
                return new SearchOutcome
                {
                    Error = "DeepSeek search returned a body that is not JSON: " + ex.Message,
                    Attempts = attempt
                };
            }

            var hits = new List<SearchHit>();

            if (parsed["results"] is JArray results)
            {
                foreach (var item in results.OfType<JObject>())
                {
                    var url = item["url"]?.ToString() ?? "";
                    if (url.Length == 0) continue;

                    hits.Add(new SearchHit(
                        RerankScore: item["rerank_score"]?.Value<double?>() ?? 0,
                        Title: item["title"]?.ToString() ?? "",
                        Url: url,
                        Snippet: item["snippet"]?.ToString() ?? "",
                        Summary: item["summary"]?.ToString() ?? "",
                        SiteName: item["site_name"]?.ToString(),
                        Date: item["date"]?.ToString(),

                        // -1 is the API's "unknown", and it has to survive as
                        // such: scoring an unrated page as less authoritative
                        // than a rated 0 would be inventing a judgement.
                        Authority: item["authority"]?.Value<int?>() ?? -1));
                }
            }

            return new SearchOutcome
            {
                IsSuccess = true,
                Hits = hits,
                Billable = hits.Count > 0,
                Attempts = attempt
            };
        }

        private static string ReadErrorMessage(string responseContent)
        {
            try
            {
                return JObject.Parse(responseContent)["error"]?["message"]?.ToString() ?? responseContent;
            }
            catch (JsonException)
            {
                return responseContent;
            }
        }

        private static string Truncate(string value, int max) =>
            value.Length <= max ? value : value[..max];

        /// <summary>
        /// What a given number of billable searches costs, for a caller adding
        /// it to a run's total.
        /// </summary>
        public static decimal CostOf(int billableRequests) =>
            billableRequests * PricePerRequest;

        /// <summary>The published price, for display.</summary>
        public static string PriceLabel =>
            (PricePerRequest * 1000m).ToString("C2", CultureInfo.GetCultureInfo("en-US")) + " per 1,000 searches";
    }
}
