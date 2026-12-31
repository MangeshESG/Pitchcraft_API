namespace PitchGenApi.Model.DTOs
{
    public sealed class InsightsRunRequest
    {
        public int ClientId { get; set; }
        public int[] ContactIds { get; set; } = Array.Empty<int>();

        /// <summary>
        /// The custom attribute the insight is saved into, as <c>custom:17</c>.
        /// </summary>
        public string AnswerAttribute { get; set; } = "";

        /// <summary>
        /// Research contacts that already hold an answer and replace it. When
        /// false those contacts are skipped before any AI call is made.
        /// </summary>
        public bool UpdateExisting { get; set; }

        /// <summary>
        /// The research question, exactly as the user typed it or as the
        /// chosen preset holds it. Nothing is appended to it: it is sent to
        /// DeepSeek as <c>ori_question</c>, where the engine reads it to
        /// interpret the query, and anything bolted on would be read as part
        /// of the question.
        /// </summary>
        public string? UserInstructions { get; set; }

        /// <summary>
        /// "organisation" (the default) to search once per company and share
        /// the findings with its contacts, or "contact" to search for each
        /// person. It decides how many searches a batch pays for, so it is a
        /// field of its own rather than a sentence inside the question.
        /// </summary>
        public string? ResearchScope { get; set; }

        /// <summary>
        /// Only use information from this date onwards: <c>2026</c>,
        /// <c>2026-03</c> or <c>2026-03-12</c>. Empty leaves the period to the
        /// prompts.
        /// </summary>
        public string? SinceDate { get; set; }
    }

    /// <summary>A started run, or no job when every contact already had an answer.</summary>
    public sealed record InsightsQueued(ValidationJobDto? Job, int SkippedCount);

    // -----------------------------------------------------------------------
    // The admin trace: what a run actually sent and received, batch by batch.
    // Shaped for reading rather than for storage - the panel renders these
    // fields as prose, and nobody is asked to read JSON.
    // -----------------------------------------------------------------------

    /// <summary>One page the search returned.</summary>
    public sealed class InsightsTraceResult
    {
        public double RerankScore { get; set; }
        public string Title { get; set; } = "";
        public string Url { get; set; } = "";
        public string Snippet { get; set; } = "";
        public string Summary { get; set; } = "";
        public string? SiteName { get; set; }

        /// <summary>Publication time as DeepSeek gives it: RFC 3339 at UTC+8, or null.</summary>
        public string? Date { get; set; }

        /// <summary>Source tier 0-4, or -1 when the engine does not know.</summary>
        public int Authority { get; set; }
    }

    /// <summary>One subject's search within a batch.</summary>
    public sealed class InsightsTraceSearch
    {
        public int[] ContactIds { get; set; } = Array.Empty<int>();
        public string Subject { get; set; } = "";
        public string? Company { get; set; }

        /// <summary>The query string exactly as it was sent.</summary>
        public string Query { get; set; } = "";

        public List<InsightsTraceResult> Results { get; set; } = new();
    }

    /// <summary>One batch of a run.</summary>
    public sealed class InsightsTraceBatch
    {
        public int BatchIndex { get; set; }
        public DateTime CreatedAt { get; set; }
        public int[] ContactIds { get; set; } = Array.Empty<int>();

        /// <summary>Why the batch failed, or what did not run within it.</summary>
        public string? Error { get; set; }

        /// <summary>The question that was sent to the engine as ori_question.</summary>
        public string? Question { get; set; }

        public List<InsightsTraceSearch> Searches { get; set; } = new();

        /// <summary>
        /// Qwen's reply parsed into the array it was meant to be, or null when
        /// it was not valid. Null here with text below is the whole diagnosis
        /// of "the AI returned a result that could not be read".
        /// </summary>
        public object? Analysis { get; set; }

        /// <summary>The same reply verbatim, for when the parsed view is not enough.</summary>
        public string? AnalysisText { get; set; }
    }

    /// <summary>One contact's outcome, as the panel lists it.</summary>
    public sealed class InsightsRunRow
    {
        public int ContactId { get; set; }
        public string Name { get; set; } = "";

        /// <summary>
        /// saved, confirmed (the existing answer still holds), kept (someone
        /// filled the attribute in meanwhile), not_found or failed.
        /// </summary>
        public string Status { get; set; } = "";
        public string? Value { get; set; }
        public int? Confidence { get; set; }
        public string? Comments { get; set; }
    }
}
