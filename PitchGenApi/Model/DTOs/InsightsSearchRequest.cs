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

        public string? UserInstructions { get; set; }
    }

    /// <summary>A started run, or no job when every contact already had an answer.</summary>
    public sealed record InsightsQueued(ValidationJobDto? Job, int SkippedCount);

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
