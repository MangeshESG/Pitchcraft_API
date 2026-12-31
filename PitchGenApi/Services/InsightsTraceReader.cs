using System.Text.Json;
using PitchGenApi.Model.DTOs;

namespace PitchGenApi.Services
{
    /// <summary>
    /// Turns a remembered batch back into something that can be read.
    ///
    /// The parsing happens here rather than in the panel because both pieces
    /// it holds are allowed to be malformed - that is most of why they are
    /// kept - and a screen that throws on a bad trace is useless exactly when
    /// the trace matters.
    /// </summary>
    public static class InsightsTraceReader
    {
        private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

        public static InsightsTraceBatch Read(InsightsTraceBuffer.Batch trace)
        {
            var batch = new InsightsTraceBatch
            {
                BatchIndex = trace.BatchIndex,
                CreatedAt = trace.CreatedAt,
                ContactIds = trace.ContactIds.ToArray(),
                Error = trace.Error,
                AnalysisText = trace.AnalysisText
            };

            ReadSearches(trace.SearchesJson, batch);

            batch.Analysis = ReadAnalysis(trace.AnalysisText);

            return batch;
        }

        /// <summary>
        /// Reads the evidence block. Its own wrapper fields are flattened onto
        /// the batch: the question is worth showing, the rest was written for
        /// the model and would only be noise on screen.
        /// </summary>
        private static void ReadSearches(string? json, InsightsTraceBatch batch)
        {
            if (string.IsNullOrWhiteSpace(json)) return;

            try
            {
                using var parsed = JsonDocument.Parse(json);
                var root = parsed.RootElement;

                if (root.TryGetProperty("question", out var question) &&
                    question.ValueKind == JsonValueKind.String)
                    batch.Question = question.GetString();

                if (!root.TryGetProperty("searches", out var searches) ||
                    searches.ValueKind != JsonValueKind.Array)
                    return;

                batch.Searches =
                    JsonSerializer.Deserialize<List<InsightsTraceSearch>>(searches.GetRawText(), WebJson)
                    ?? new List<InsightsTraceSearch>();
            }
            catch (JsonException)
            {
                // Left empty. The raw reply and the error are still on the
                // batch, which is enough to see that the searches never ran.
            }
        }

        /// <summary>
        /// The model's reply as structured data, or null when it is not the
        /// JSON array it was asked for.
        ///
        /// Takes the outermost array from the text, the same way the run's own
        /// parser does, because a model that wraps its answer in a code fence
        /// or a sentence has still answered - and a trace that called that
        /// unreadable while the run accepted it would be lying about the run.
        /// </summary>
        private static object? ReadAnalysis(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;

            var start = text.IndexOf('[');
            var end = text.LastIndexOf(']');

            if (start < 0 || end <= start) return null;

            try
            {
                return JsonSerializer.Deserialize<JsonElement>(text[start..(end + 1)]);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
