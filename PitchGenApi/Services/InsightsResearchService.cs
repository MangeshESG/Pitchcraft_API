using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using PitchGenApi.Database;
using PitchGenApi.Interfaces;
using PitchGenApi.Model;
using PitchGenApi.Model.DTOs;

namespace PitchGenApi.Services
{
    /// <summary>
    /// The research behind an Insights run, one batch of contacts at a time.
    /// DeepSeek's Search API retrieves the pages; Qwen then checks those pages
    /// on the web and writes the organised answer. The job around it (batching,
    /// progress, credits, stop) is in <see cref="ContactValidationService"/>.
    ///
    /// The first step used to be a search-capable DeepSeek model, which billed
    /// tokens for deciding what to search for and for reading what it found.
    /// It is now a plain search engine call per subject: the prompt behind it
    /// is a query template, not an instruction, and the reading is left to the
    /// Qwen step that ran anyway.
    /// </summary>
    public sealed class InsightsResearchService
    {
        private const string AnalysisModel = "qwen3.8-flash";

        /// <summary>Output budget for the Qwen step: ten contacts, plus its searching.</summary>
        private const int AnalysisMaxTokens = 32000;

        /// <summary>
        /// Results asked of each search. Ten is the API default; eight is
        /// enough to answer a topical question and keeps the Qwen step's input
        /// down, which is where the money now goes. The price does not depend
        /// on it either way.
        /// </summary>
        private const int ResultsPerSearch = 8;

        /// <summary>
        /// Web searches Qwen may run per contact when the Insight prompt has no
        /// "WEB SEARCHES PER CONTACT: n" line. A request, not a cap: the
        /// Responses API takes no limit on its web_search tool, so wording is
        /// the only control. Left alone it ran over fifty per contact, and each
        /// one adds its results to the tokens billed.
        /// </summary>
        private const int DefaultSearchesPerContact = 3;

        /// <summary>
        /// The limit set in the Insight prompt, so it is changed in one line in
        /// Admin > Prompts. At least one, because the Qwen search call repeats
        /// itself when no search was made.
        /// </summary>
        private static int SearchesPerContact(string prompt)
        {
            var line = Regex.Match(prompt, @"^[ \t]*WEB SEARCHES PER CONTACT[ \t]*[:=][ \t]*(\d{1,2})\b",
                RegexOptions.IgnoreCase | RegexOptions.Multiline);

            return line.Success
                ? Math.Max(1, int.Parse(line.Groups[1].Value, CultureInfo.InvariantCulture))
                : DefaultSearchesPerContact;
        }

        /// <summary>
        /// Sent as the system instruction of the Qwen step. Gives the total for
        /// the batch as well as the figure per contact, since one call covers
        /// several contacts.
        /// </summary>
        private static string VerifyInstruction(int contactCount, int searchesPerContact) =>
            "The web research in the request is raw search-engine output - titles, dated "
          + "summaries and links, not another model's prose. Work from it first. "
          + $"SEARCH LIMIT: run at most {searchesPerContact} web search(es) per contact. "
          + $"This request has {contactCount} contact(s), so at most "
          + $"{contactCount * searchesPerContact} search(es) in total. Every query counts, "
          + "including a repeat, a rewording or a search made to open a page. Use them only to "
          + "check the fact that matters most or to fill a gap the research leaves, and use "
          + "fewer when it already answers the question. At the limit, stop searching and "
          + "answer from what you have. Leave out anything you find to be wrong or cannot "
          + "stand up. This limit overrides any instruction in the request to search more.";

        /// <summary>
        /// The date the user picked, for the Qwen step. The search is already
        /// filtered by it, but a page published after a date can be about
        /// something that happened before it, and Qwen's own searches are not
        /// filtered at all.
        /// </summary>
        private static string SinceInstruction(DateTime since)
        {
            var date = since.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            return $" DATE LIMIT: the user wants only information from {date} onwards. Use only "
                 + $"things that happened on or after {date}, or that are still to come. Judge this "
                 + "by when the thing happened, not by when the page was published. Leave out "
                 + "anything older, even if it is the latest known fact, and do not confirm an "
                 + "existing answer that is only about earlier events. If nothing falls in this "
                 + "period, return the field as unresolved and say so. This overrides any other "
                 + "time period in the request.";
        }

        /// <summary>
        /// Reads a picked date: a full date, a month or a year, the last two
        /// meaning their first day. Null for anything else.
        /// </summary>
        public static DateTime? ParseSince(string? text) =>
            DateTime.TryParseExact(text?.Trim(), new[] { "yyyy-MM-dd", "yyyy-MM", "yyyy" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                ? date
                : null;

        /// <summary>
        /// Attribute types that can hold a written answer. A number, a date or
        /// a pick list cannot.
        /// </summary>
        public static bool HoldsText(string? fieldType) =>
            string.IsNullOrWhiteSpace(fieldType) ||
            fieldType.Trim().ToLowerInvariant() is "text" or "longtext";

        private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

        private readonly IPromptSettingsService _prompts;
        private readonly DeepSeekSearchService _search;
        private readonly QwenPitchService _qwen;

        public InsightsResearchService(
            IPromptSettingsService prompts,
            DeepSeekSearchService search,
            QwenPitchService qwen)
        {
            _prompts = prompts;
            _search = search;
            _qwen = qwen;
        }

        /// <summary>
        /// One thing to search for, and the contacts the findings belong to.
        ///
        /// On the "Organisation" scope a subject is a company and its
        /// colleagues share one search; on "Contact" it is one person. That is
        /// the whole of what the scope now does — it used to be a sentence
        /// appended to the research question and left to the model to honour.
        /// </summary>
        public sealed record InsightSubject(
            IReadOnlyList<int> ContactIds,
            string? Company,
            string? Website,
            string? Name,
            string? Title,
            string? Location,
            string? Linkedin)
        {
            /// <summary>How the subject is named in a log line or an error.</summary>
            public string Label =>
                Name ?? Company ?? $"contact {ContactIds.FirstOrDefault()}";
        }

        /// <summary>One contact's outcome. A null value means nothing reliable was found.</summary>
        public sealed record InsightAnswer(int Score, string? Comments, string? Value, string Json)
        {
            /// <summary>The attribute's existing answer was checked and still holds.</summary>
            public bool Confirmed { get; init; }
        }

        /// <summary>One batch's answers, or why there are none, and what it used.</summary>
        public sealed class BatchResult
        {
            public string? Error { get; set; }

            /// <summary>
            /// Something went wrong that did not stop the batch — a search that
            /// failed for one subject out of three. Logged, not shown: the
            /// contacts it covers simply get the answer Qwen can manage without
            /// those pages.
            /// </summary>
            public string? Warning { get; set; }

            public IReadOnlyDictionary<int, InsightAnswer> Answers { get; set; } =
                new Dictionary<int, InsightAnswer>();

            /// <summary>
            /// The evidence block as the Qwen step was given it, and Qwen's
            /// reply verbatim. Kept for the admin trace: an answer is the end
            /// of a chain, and these are the only two links that are otherwise
            /// thrown away. Set even on a failed batch, which is when they
            /// matter most.
            /// </summary>
            public string? SearchesJson { get; set; }

            public string? AnalysisText { get; set; }

            public int InputTokens { get; private set; }
            public int CachedTokens { get; private set; }
            public int OutputTokens { get; private set; }
            public int WebSearchCalls { get; private set; }
            public decimal Cost { get; private set; }

            /// <summary>
            /// Searches DeepSeek will invoice: HTTP 200 with at least one
            /// result. A search that found nothing, failed or timed out is
            /// counted in <see cref="WebSearchCalls"/> but not here, because it
            /// is not billed.
            /// </summary>
            public int BillableSearches { get; private set; }

            internal void Add(PitchResult call)
            {
                InputTokens += call.PromptTokens;
                CachedTokens += call.CachedTokens;
                OutputTokens += call.CompletionTokens;
                WebSearchCalls += call.WebSearchCalls;
                Cost += call.CurrentCost;
            }

            internal void AddSearch(DeepSeekSearchService.SearchOutcome search)
            {
                WebSearchCalls++;

                if (!search.Billable) return;

                BillableSearches++;
                Cost += search.Cost;
            }
        }

        /// <summary>
        /// Researches one batch: a DeepSeek search per subject, then one Qwen
        /// call that checks what came back and writes the answers.
        /// </summary>
        /// <param name="question">
        /// The research question as the user typed or picked it in the panel,
        /// with nothing appended. It is sent as the search API's
        /// <c>ori_question</c> and given to the Qwen step as
        /// <c>{user_instructions}</c>.
        /// </param>
        /// <param name="since">Only use information from this date onwards. Null for no limit.</param>
        public async Task<BatchResult> ResearchAsync(
            EnhancementField field,
            string contactsJson,
            IReadOnlyList<InsightSubject> subjects,
            string? question,
            DateTime? since,
            CancellationToken cancellationToken)
        {
            var result = new BatchResult();
            var contactIds = subjects.SelectMany(subject => subject.ContactIds).ToHashSet();

            var targetFields = JsonSerializer.Serialize(new[] { field }, WebJson);
            var today = DateTime.UtcNow.ToString("yyyy-MM-dd");
            var asked = question?.Trim() ?? "";

            string Fill(string template) => template
                .Replace("{today_date}", today, StringComparison.Ordinal)
                .Replace("{target_fields}", targetFields, StringComparison.Ordinal)
                .Replace("{user_instructions}", asked.Length > 0 ? asked : "None", StringComparison.Ordinal)
                .Replace("{contacts_json}", contactsJson, StringComparison.Ordinal);

            var queryTemplate = await _prompts.GetPromptAsync(PromptKeys.DeepSeekSearch);
            var answerPrompt = await _prompts.GetPromptAsync(PromptKeys.Insight);

            if (string.IsNullOrWhiteSpace(queryTemplate) || string.IsNullOrWhiteSpace(answerPrompt))
            {
                result.Error = "Save the Insights prompts in Admin > Prompts first.";
                return result;
            }

            var searched = new List<object>();
            var failures = new List<string>();
            var anyHits = false;

            foreach (var subject in subjects)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var query = BuildQuery(queryTemplate, subject, field, asked, today, since);

                if (query.Length == 0)
                {
                    // Every placeholder the template used was empty for this
                    // subject - a contact with no company and no name. Nothing
                    // to search for, and a bare topic query would return the
                    // same generic pages for everyone.
                    failures.Add($"{subject.Label}: there is too little on the record to build a search query.");
                    continue;
                }

                var search = await _search.SearchAsync(query, asked, ResultsPerSearch, cancellationToken);
                result.AddSearch(search);

                if (!search.IsSuccess)
                {
                    failures.Add($"{subject.Label}: {search.Error}");
                    continue;
                }

                if (search.Hits.Count > 0) anyHits = true;

                // A search that found nothing is still reported, with an empty
                // results array. Leaving it out would make its contacts
                // indistinguishable from the ones whose search never ran, and
                // those two need different answers: one was looked for and is
                // not there, the other was never looked for.
                searched.Add(new
                {
                    contactIds = subject.ContactIds,
                    subject = subject.Label,
                    company = subject.Company,
                    query,
                    results = search.Hits
                });
            }

            // Nothing to hand on, and the reason matters: a failed search is the
            // batch's error, so its contacts are retried and their credits come
            // back, while an honest empty result is an answer.
            //
            // Keyed on hits rather than on blocks, so a batch whose searches all
            // came back empty is answered here for nothing instead of paying the
            // Qwen step to read a page of empty arrays and reach the same place.
            if (!anyHits)
            {
                if (failures.Count > 0)
                {
                    result.Error = Join(failures);
                    return result;
                }

                result.Answers = contactIds.ToDictionary(id => id, _ => new InsightAnswer(
                    0, "Nothing was found on the web for this question.", null, "{}"));
                return result;
            }

            if (failures.Count > 0)
                result.Warning = Join(failures);

            var evidence = JsonSerializer.Serialize(new
            {
                source = "deepseek-search-api",
                retrieved_at = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                question = asked,
                note = "Search engine results. rerank_score is relevance 0-3 (1.5+ is strong), "
                     + "authority is the source tier 0-4 (-1 unknown, 3+ authoritative), and date "
                     + "is the page's publication time or null when the site did not state one.",
                searches = searched
            }, WebJson);

            result.SearchesJson = evidence;

            var answers = new Dictionary<int, InsightAnswer>();

            await CallAsync(
                result,
                () => _qwen.GenerateWebSearchAsync(new EnquiryRequest
                {
                    Prompt = Fill(answerPrompt).Replace("{web_searched_data}", evidence, StringComparison.Ordinal),
                    ScrappedData = VerifyInstruction(contactIds.Count, SearchesPerContact(answerPrompt))
                        + (since is { } from ? SinceInstruction(from) : ""),
                    ModelName = AnalysisModel,
                    MaxTokens = AnalysisMaxTokens,
                    RequireJsonObject = false
                }, 0),
                call =>
                {
                    // Kept before it is parsed, and kept whatever it says: the
                    // reply that cannot be read is the one worth reading.
                    result.AnalysisText = call.Content;

                    answers = ReadAnswers(call.Content, field, contactIds);
                    return answers.Count > 0 ? null : "The AI returned a result that could not be read.";
                },
                cancellationToken);

            result.Answers = answers;
            return result;
        }

        /// <summary>
        /// One line out of a batch's worth of subject failures. Capped because
        /// this ends up on every failed contact's row: ten subjects reporting
        /// the same 300-character provider error would store three thousand
        /// characters per contact to say one thing.
        /// </summary>
        private static string Join(IReadOnlyList<string> failures)
        {
            var text = string.Join(" | ", failures.Take(3));

            if (failures.Count > 3)
                text += $" (and {failures.Count - 3} more)";

            return text.Length <= 600 ? text : text[..600] + "...";
        }

        /// <summary>
        /// Fills the query template for one subject.
        ///
        /// The template is editable in Admin > Prompts, and it is a search box,
        /// not an instruction: the engine matches it against page text and
        /// honours its operators (site:, lang:, after:, -"phrase"). Everything
        /// that must actually be enforced belongs in the Qwen step instead.
        /// </summary>
        public static string BuildQuery(
            string template,
            InsightSubject subject,
            EnhancementField field,
            string question,
            string today,
            DateTime? since = null)
        {
            var values = new (string Key, string Value)[]
            {
                ("{company}", subject.Company ?? ""),
                ("{domain}", DomainOf(subject.Website)),
                ("{website}", subject.Website ?? ""),
                ("{name}", subject.Name ?? ""),
                ("{title}", subject.Title ?? ""),
                ("{location}", subject.Location ?? ""),
                ("{linkedin}", subject.Linkedin ?? ""),
                ("{attribute}", field.Label ?? ""),
                ("{question}", question),
                ("{today_date}", today),

                // A rolling window for after:, so a template written once does
                // not quietly narrow to nothing as the years pass. after:
                // {last_year} is between twelve and twenty-four months
                // depending on when in the year the run happens, which is the
                // closest a year-granular operator gets to "recently".
                ("{year}", today[..4]),
                ("{last_year}", (int.Parse(today[..4], CultureInfo.InvariantCulture) - 1)
                    .ToString(CultureInfo.InvariantCulture))
            };

            var filled = template;

            foreach (var (key, value) in values)
            {
                // An empty placeholder takes its own quotes with it, here
                // rather than by sweeping the finished query for empty pairs:
                // a template with two quoted phrases side by side ends in
                // `" "`, and a regex cannot tell that from `""`.
                if (value.Length == 0)
                    filled = filled.Replace("\"" + key + "\"", "", StringComparison.Ordinal);

                filled = filled.Replace(key, value, StringComparison.Ordinal);
            }

            var query = TidyQuery(filled);

            if (since is not { } from || query.Length == 0) return query;

            // The picked date replaces the template's own after:, so it works
            // whatever the template says.
            query = Regex.Replace(query, @"(?<!\S)after:\S*", " ");
            query = Regex.Replace(query, @"\s+", " ").Trim();

            return $"{query} after:{from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
        }

        /// <summary>
        /// What a template leaves behind when a placeholder was empty for this
        /// subject: a bare <c>site:</c> with nothing after it, and runs of
        /// spaces where the value should have been.
        ///
        /// Worth doing rather than leaving to the engine. A dangling
        /// <c>site:</c> is matched as an ordinary search term, so the results
        /// come back about the word "site" — a silent wrong answer, which is
        /// worse here than an error.
        /// </summary>
        private static string TidyQuery(string query)
        {
            // An operator with no value, including the negated forms.
            query = Regex.Replace(query, @"-?\b(?:site|lang|after|before):(?=\s|$)", " ");

            query = Regex.Replace(query, @"\s+", " ").Trim();

            // Is there anything to search for, once the filters are set aside?
            // A template built around {company} leaves nothing but
            // "after:2026-12-30" for a contact with no company — which is a
            // valid query for every page published since that date, so the API
            // answers it, bills it, and hands back pages about nothing.
            var terms = Regex.Replace(query, @"-?\b(?:site|lang|after|before):\S*", " ");

            return Regex.IsMatch(terms, @"[\p{L}\p{N}]") ? query : "";
        }

        /// <summary>
        /// The bare host of a website, for <c>site:</c>. Returns an empty
        /// string for anything that is not a usable host, so the operator is
        /// then dropped by <see cref="TidyQuery"/> rather than being sent as a
        /// search term.
        /// </summary>
        private static string DomainOf(string? website)
        {
            var value = (website ?? "").Trim();
            if (value.Length == 0) return "";

            if (!value.Contains("://", StringComparison.Ordinal))
                value = "https://" + value;

            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return "";

            var host = uri.Host;

            if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                host = host[4..];

            // A host with no dot is a hostname on someone's network, not a site
            // the public web can be filtered by.
            return host.Contains('.', StringComparison.Ordinal) ? host : "";
        }

        /// <summary>
        /// One provider call, tried twice. Returns null, with the reason on
        /// <paramref name="result"/>, when neither try was usable.
        /// </summary>
        private static async Task<PitchResult?> CallAsync(
            BatchResult result,
            Func<Task<PitchResult>> call,
            Func<PitchResult, string?> problemWith,
            CancellationToken cancellationToken)
        {
            for (var attempt = 1; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                string problem;

                try
                {
                    var reply = await call();
                    result.Add(reply);

                    if (reply.IsSuccess)
                    {
                        if (problemWith(reply) is not { } unusable)
                            return reply;

                        problem = unusable;
                    }
                    else
                    {
                        problem = string.IsNullOrWhiteSpace(reply.Content)
                            ? "The model returned nothing."
                            : reply.Content;
                    }
                }
                catch (Exception ex)
                {
                    problem = "The model call failed: " + ex.Message;
                }

                if (attempt == 2)
                {
                    result.Error = problem;
                    return null;
                }

                await Task.Delay(RetryDelay, cancellationToken);
            }
        }

        private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

        /// <summary>
        /// The finished contacts of a run, for the panel. Capped, because the
        /// grid shows every answer and a run can cover thousands.
        /// </summary>
        public static async Task<List<InsightsRunRow>> ResultsAsync(
            AppDbContext db, ContactValidationJob job, int take, CancellationToken cancellationToken)
        {
            var key = JsonSerializer.Deserialize<string[]>(job.TargetFieldsJson ?? "[]")?.FirstOrDefault();
            if (!DataEnhancementFields.TryParseCustomKey(key, out var fieldId))
                return new List<InsightsRunRow>();

            var label = await db.crm_custom_fields.AsNoTracking()
                .Where(f => f.id == fieldId && f.client_id == job.ClientId)
                .Select(f => f.field_name)
                .FirstOrDefaultAsync(cancellationToken) ?? "";
            var field = new EnhancementField { Key = key!, Label = label };

            var items = await db.contact_validation_job_items.AsNoTracking()
                .Where(i => i.JobId == job.Id && i.Status != ValidationItemStatuses.Pending)
                .OrderBy(i => i.Id)
                .Take(take)
                .ToListAsync(cancellationToken);
            var ids = items.Select(i => i.ContactId).ToList();

            var names = await db.contacts.AsNoTracking()
                .Where(c => ids.Contains(c.id))
                .Select(c => new { c.id, c.full_name, c.first_name, c.last_name })
                .ToDictionaryAsync(c => c.id, c => c.full_name ?? $"{c.first_name} {c.last_name}".Trim(), cancellationToken);

            var rows = await db.contact_validations.AsNoTracking()
                .Where(v => v.ClientId == job.ClientId && ids.Contains(v.ContactId))
                .Select(v => new { v.ContactId, v.InsightsConfidence, v.InsightsComments, v.InsightsResultJson })
                .ToDictionaryAsync(v => v.ContactId, cancellationToken);

            var values = (await db.contact_custom_field_values.AsNoTracking()
                    .Where(v => v.client_id == job.ClientId && v.field_id == fieldId && ids.Contains(v.contact_id))
                    .Select(v => new { v.contact_id, v.value })
                    .ToListAsync(cancellationToken))
                .GroupBy(v => v.contact_id)
                .ToDictionary(g => g.Key, g => g.First().value);

            return items.Select(item =>
            {
                var row = new InsightsRunRow
                {
                    ContactId = item.ContactId,
                    Name = names.GetValueOrDefault(item.ContactId) ?? ""
                };

                if (item.Status == ValidationItemStatuses.Failed ||
                    !rows.TryGetValue(item.ContactId, out var stored))
                {
                    row.Status = "failed";
                    row.Comments = item.Error;
                    return row;
                }

                row.Confidence = stored.InsightsConfidence;
                row.Comments = stored.InsightsComments;
                row.Value = ReadValue(JsonSerializer.SerializeToElement(ParseObject(stored.InsightsResultJson)), field);
                row.Status = row.Value is null
                    ? stored.InsightsConfidence > 0 ? "confirmed" : "not_found"
                    : row.Value == values.GetValueOrDefault(item.ContactId) ? "saved" : "kept";

                return row;
            }).ToList();
        }

        /// <summary>
        /// Reads the model's JSON array. A contact it left out or garbled is
        /// skipped, not fatal: one bad row should not lose the other nine.
        /// </summary>
        private static Dictionary<int, InsightAnswer> ReadAnswers(string? output, EnhancementField field, IReadOnlySet<int> contactIds)
        {
            var answers = new Dictionary<int, InsightAnswer>();

            // The model sometimes wraps the array in a code fence or a sentence.
            var start = output?.IndexOf('[') ?? -1;
            var end = output?.LastIndexOf(']') ?? -1;
            if (start < 0 || end <= start) return answers;

            JsonDocument parsed;
            try
            {
                parsed = JsonDocument.Parse(output![start..(end + 1)]);
            }
            catch (JsonException)
            {
                return answers;
            }

            using (parsed)
            {
                foreach (var item in parsed.RootElement.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object ||
                        !item.TryGetProperty("ID", out var rawId) ||
                        !int.TryParse(rawId.ToString(), out var id) ||
                        !contactIds.Contains(id))
                        continue;

                    var score = item.TryGetProperty("Insight confidence", out var rawScore) &&
                                rawScore.ValueKind == JsonValueKind.Number &&
                                rawScore.TryGetDouble(out var number)
                        ? (int)Math.Clamp(Math.Round(number), 0, 100)
                        : 0;

                    var value = ReadValue(item, field);
                    var confirmed = value is null &&
                                    item.TryGetProperty("confirmed_fields", out var kept) &&
                                    kept.ValueKind == JsonValueKind.Array &&
                                    kept.GetArrayLength() > 0;

                    // Above zero means "there is an answer", which is what the
                    // run's tally counts, so the two may not disagree.
                    score = value is null && !confirmed ? 0 : Math.Max(score, 1);

                    answers.TryAdd(id, new InsightAnswer(
                        score, Text(item, "Insight comments"), value, item.GetRawText())
                    {
                        Confirmed = confirmed
                    });
                }
            }

            return answers;
        }

        private static string? ReadValue(JsonElement item, EnhancementField field)
        {
            if (!item.TryGetProperty("Insight suggestions", out var suggestions) ||
                suggestions.ValueKind != JsonValueKind.Array)
                return null;

            foreach (var suggestion in suggestions.EnumerateArray())
            {
                if (IsAbout(suggestion, field) && Text(suggestion, "suggested") is { } value)
                    return value;
            }

            return null;
        }

        private static string? Text(JsonElement item, string property) =>
            item.TryGetProperty(property, out var value) &&
            value.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString()!.Trim()
                : null;

        /// <summary>
        /// The JSON stored for a contact: the latest run's result, plus a
        /// "topics" object holding the dated facts of every topic researched
        /// so far, so that a Hiring run does not wipe the Funding dates.
        ///
        ///   "topics": { "custom:17": {
        ///       "label": "Funding",
        ///       "checked_at": "2026-12-29T10:00:00Z",
        ///       "items": [ { "title": "...", "date": "2026-03-01",
        ///                    "date_precision": "month", "end_date": null,
        ///                    "url": "..." } ] } }
        ///
        /// "date" is always a full yyyy-MM-dd or null, so it can be compared
        /// and sorted; "date_precision" (day, month, year, unknown) says how
        /// much of it the source actually gave. Meant for monitoring and alerts.
        /// </summary>
        private static string MergeTopic(string? storedJson, string resultJson, EnhancementField field, DateTime now)
        {
            var result = ParseObject(resultJson);
            var topics = ParseObject(storedJson)["topics"]?.DeepClone() as JsonObject ?? new JsonObject();
            var items = ReadItems(result, field);

            // A run that found nothing new keeps the dates already known.
            if (items.Count == 0 && topics[field.Key]?["items"] is JsonArray known)
                items = (JsonArray)known.DeepClone();

            topics[field.Key] = new JsonObject
            {
                ["label"] = field.Label,
                ["checked_at"] = now.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                ["items"] = items
            };
            result["topics"] = topics;

            return result.ToJsonString();
        }

        private static JsonObject ParseObject(string? json)
        {
            try
            {
                return JsonNode.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json) as JsonObject ?? new JsonObject();
            }
            catch (JsonException)
            {
                return new JsonObject();
            }
        }

        private static JsonArray ReadItems(JsonObject result, EnhancementField field)
        {
            var items = new JsonArray();
            var item = JsonSerializer.SerializeToElement(result);

            foreach (var list in new[] { "Insight suggestions", "confirmed_fields" })
            {
                if (!item.TryGetProperty(list, out var entries) || entries.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var entry in entries.EnumerateArray())
                {
                    if (!IsAbout(entry, field) ||
                        !entry.TryGetProperty("items", out var facts) ||
                        facts.ValueKind != JsonValueKind.Array)
                        continue;

                    foreach (var fact in facts.EnumerateArray())
                    {
                        if (fact.ValueKind != JsonValueKind.Object || Text(fact, "title") is not { } title)
                            continue;

                        var (date, precision) = ReadDate(Text(fact, "date"));
                        items.Add(new JsonObject
                        {
                            ["title"] = title,
                            ["date"] = date,
                            ["date_precision"] = precision,
                            ["end_date"] = ReadDate(Text(fact, "end_date")).Date,
                            ["url"] = Text(fact, "url")
                        });
                    }
                }
            }

            return items;
        }

        /// <summary>A month or year on its own becomes its first day.</summary>
        private static (string? Date, string Precision) ReadDate(string? text)
        {
            foreach (var (format, precision) in new[]
                     { ("yyyy-MM-dd", "day"), ("yyyy-MM", "month"), ("yyyy", "year") })
            {
                if (DateTime.TryParseExact(text, format, CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var date))
                    return (date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), precision);
            }

            return (null, "unknown");
        }

        /// <summary>
        /// The run asks about one attribute, so an entry naming no field is
        /// still about it; one naming something else is not.
        /// </summary>
        private static bool IsAbout(JsonElement entry, EnhancementField field) =>
            entry.ValueKind == JsonValueKind.Object &&
            (Text(entry, "field") is not { } name ||
             name.Equals(field.Key, StringComparison.OrdinalIgnoreCase) ||
             name.Equals(field.Label, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Writes each answer into the attribute and its score, comments and
        /// sources onto the contact's Insights result. A contact with no answer
        /// keeps whatever the attribute already held.
        /// </summary>
        public static async Task SaveAnswersAsync(
            AppDbContext db,
            int clientId,
            EnhancementField field,
            IReadOnlyDictionary<int, InsightAnswer> answers,
            bool updateExisting)
        {
            var ids = answers.Keys.ToList();
            var now = DateTime.UtcNow;

            var rows = await db.contact_validations
                .Where(row => row.ClientId == clientId && ids.Contains(row.ContactId))
                .ToDictionaryAsync(row => row.ContactId);

            var values = (await db.contact_custom_field_values
                    .Where(value => value.client_id == clientId &&
                                    value.field_id == field.CustomFieldId &&
                                    ids.Contains(value.contact_id))
                    .ToListAsync())
                .GroupBy(value => value.contact_id)
                .ToDictionary(group => group.Key, group => group.First());

            var haveOriginal = (await db.contact_original_values
                    .Where(original => original.FieldKey == field.Key && ids.Contains(original.ContactId))
                    .Select(original => original.ContactId)
                    .ToListAsync())
                .ToHashSet();

            foreach (var (id, answer) in answers)
            {
                if (!rows.TryGetValue(id, out var row))
                {
                    row = new ContactValidation { ClientId = clientId, ContactId = id, CreatedAt = now };
                    db.contact_validations.Add(row);
                }

                row.InsightsConfidence = answer.Score;
                row.InsightsComments = answer.Comments;
                row.InsightsCheckedAt = now;
                row.InsightsResultJson = MergeTopic(row.InsightsResultJson, answer.Json, field, now);
                row.UpdatedAt = now;

                if (answer.Value is null) continue;

                if (!values.TryGetValue(id, out var stored))
                {
                    db.contact_custom_field_values.Add(new ContactCustomFieldValue
                    {
                        client_id = clientId,
                        contact_id = id,
                        field_id = field.CustomFieldId,
                        value = answer.Value,
                        created_at = now
                    });
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(stored.value))
                {
                    // Filled in by someone while the research was running.
                    if (!updateExisting) continue;

                    // Replacing an answer keeps the first one, as Enrich does.
                    if (stored.value != answer.Value && !haveOriginal.Contains(id))
                    {
                        db.contact_original_values.Add(new ContactOriginalValue
                        {
                            ClientId = clientId,
                            ContactId = id,
                            FieldKey = field.Key,
                            FieldLabel = field.Label.Length > 200 ? field.Label[..200] : field.Label,
                            OriginalValue = stored.value,
                            CapturedAt = now,
                            CapturedBy = "Insights"
                        });
                    }
                }

                stored.value = answer.Value;
            }

            await db.SaveChangesAsync();
        }
    }
}
