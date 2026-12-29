using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using PitchGenApi.Database;
using PitchGenApi.Interfaces;
using PitchGenApi.Model;
using PitchGenApi.Model.DTOs;

namespace PitchGenApi.Services
{
    /// <summary>
    /// The research behind an Insights run, one batch of contacts at a time.
    /// DeepSeek searches first; Qwen then checks those findings on the web and
    /// writes the organised answer. The job around it (batching, progress,
    /// credits, stop) is in <see cref="ContactValidationService"/>.
    /// </summary>
    public sealed class InsightsResearchService
    {
        private const string AnalysisModel = "qwen3.8-flash";

        /// <summary>Output budget for the Qwen step: ten contacts, plus its searching.</summary>
        private const int AnalysisMaxTokens = 32000;

        /// <summary>
        /// What the search step answers when it found nothing at all, so the
        /// Qwen step, which is charged per search, can be skipped. Appended in
        /// code because the prompt itself is editable in Admin.
        /// </summary>
        private const string NoFindings = "NO_FINDINGS";

        private const string NoFindingsRule =
            "\n\nIf, after searching, you found nothing relevant for any of the contacts, "
          + "reply with exactly " + NoFindings + " and nothing else. This overrides the output layout above.";

        /// <summary>Sent as the system instruction of the Qwen step.</summary>
        private const string VerifyInstruction =
            "The web research in the request was collected by another model. Use your own web "
          + "search to confirm its findings and to fill gaps, and leave out anything you find "
          + "to be wrong. This applies even if the request says you cannot search the web.";

        /// <summary>
        /// Attribute types that can hold a written answer. A number, a date or
        /// a pick list cannot.
        /// </summary>
        public static bool HoldsText(string? fieldType) =>
            string.IsNullOrWhiteSpace(fieldType) ||
            fieldType.Trim().ToLowerInvariant() is "text" or "longtext";

        private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

        private readonly IPromptSettingsService _prompts;
        private readonly IAiModelSettingsService _models;
        private readonly DeepSeekPitchService _deepSeek;
        private readonly QwenPitchService _qwen;
        private readonly IPitchService _openAi;

        public InsightsResearchService(
            IPromptSettingsService prompts,
            IAiModelSettingsService models,
            DeepSeekPitchService deepSeek,
            QwenPitchService qwen,
            IPitchService openAi)
        {
            _prompts = prompts;
            _models = models;
            _deepSeek = deepSeek;
            _qwen = qwen;
            _openAi = openAi;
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
            public IReadOnlyDictionary<int, InsightAnswer> Answers { get; set; } =
                new Dictionary<int, InsightAnswer>();

            public int InputTokens { get; private set; }
            public int CachedTokens { get; private set; }
            public int OutputTokens { get; private set; }
            public int WebSearchCalls { get; private set; }
            public decimal Cost { get; private set; }

            internal void Add(PitchResult call)
            {
                InputTokens += call.PromptTokens;
                CachedTokens += call.CachedTokens;
                OutputTokens += call.CompletionTokens;
                WebSearchCalls += call.WebSearchCalls;
                Cost += call.CurrentCost;
            }
        }

        /// <summary>
        /// Researches one batch. Each of the two steps is retried once, on its
        /// own, so a bad Qwen reply does not pay for the search again.
        /// </summary>
        public async Task<BatchResult> ResearchAsync(
            EnhancementField field,
            string contactsJson,
            IReadOnlySet<int> contactIds,
            string? instructions,
            CancellationToken cancellationToken)
        {
            var result = new BatchResult();

            var targetFields = JsonSerializer.Serialize(new[] { field }, WebJson);
            var searchModel = await _models.GetModelAsync(AiModelPurposes.DeepSeekSearch);

            string Fill(string template) => template
                .Replace("{today_date}", DateTime.UtcNow.ToString("yyyy-MM-dd"), StringComparison.Ordinal)
                .Replace("{target_fields}", targetFields, StringComparison.Ordinal)
                .Replace("{user_instructions}", instructions?.Trim() ?? "None", StringComparison.Ordinal)
                .Replace("{contacts_json}", contactsJson, StringComparison.Ordinal);

            var searchPrompt = await _prompts.GetPromptAsync(PromptKeys.DeepSeekSearch);
            var answerPrompt = await _prompts.GetPromptAsync(PromptKeys.Insight);

            if (string.IsNullOrWhiteSpace(searchPrompt) || string.IsNullOrWhiteSpace(answerPrompt))
            {
                result.Error = "Save the Insights prompts in Admin > Prompts first.";
                return result;
            }

            var search = await CallAsync(
                result,
                () =>
                {
                    var request = new EnquiryRequest
                    {
                        Prompt = Fill(searchPrompt) + NoFindingsRule,
                        ScrappedData = "",
                        ModelName = searchModel,
                        RequireJsonObject = false
                    };

                    // clientId 0 throughout: the job has reserved its credits.
                    return searchModel.StartsWith("deepseek-", StringComparison.OrdinalIgnoreCase)
                        ? _deepSeek.GenerateWebSearchAsync(request, 0)
                        : searchModel.StartsWith("qwen", StringComparison.OrdinalIgnoreCase)
                            ? _qwen.GenerateWebSearchAsync(request, 0)
                            : _openAi.GenerateWebSearchAsync(request, 0);
                },
                call => call.WebSearchCalls > 0
                    ? null
                    : "The search model did not search the web. Check the DeepSeek Search prompt and model settings.",
                cancellationToken);

            if (search is null)
                return result;

            var findings = (search.Content ?? "").Trim();

            if (findings.Trim('.', '*', '`', '"').Equals(NoFindings, StringComparison.OrdinalIgnoreCase))
            {
                result.Answers = contactIds.ToDictionary(id => id, _ => new InsightAnswer(
                    0, "Nothing was found on the web for this question.", null, "{}"));
                return result;
            }

            var evidence = JsonSerializer.Serialize(new
            {
                model = searchModel,
                content = findings,
                searchEvidence = search.SearchEvidence
            });

            var answers = new Dictionary<int, InsightAnswer>();

            await CallAsync(
                result,
                () => _qwen.GenerateWebSearchAsync(new EnquiryRequest
                {
                    Prompt = Fill(answerPrompt).Replace("{web_searched_data}", evidence, StringComparison.Ordinal),
                    ScrappedData = VerifyInstruction,
                    ModelName = AnalysisModel,
                    MaxTokens = AnalysisMaxTokens,
                    RequireJsonObject = false
                }, 0),
                call =>
                {
                    answers = ReadAnswers(call.Content, field, contactIds);
                    return answers.Count > 0 ? null : "The AI returned a result that could not be read.";
                },
                cancellationToken);

            result.Answers = answers;
            return result;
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
