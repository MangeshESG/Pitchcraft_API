using System.Text.Json;

namespace PitchGenApi.Model.DTOs
{
    public sealed class InsightsRunRequest
    {
        public int ClientId { get; set; }
        public int[] ContactIds { get; set; } = Array.Empty<int>();
        public string[] Fields { get; set; } = Array.Empty<string>();
        public string? UserInstructions { get; set; }
    }

    public sealed class InsightsSearchRequest
    {
        public int ClientId { get; set; }
        public JsonElement TargetFields { get; set; }
        public JsonElement ContactsJson { get; set; }
        public string? UserInstructions { get; set; }
    }

    public sealed class InsightsEnrichmentRequest
    {
        public int ClientId { get; set; }
        public JsonElement TargetFields { get; set; }
        public string? UserInstructions { get; set; }
        public JsonElement ContactsJson { get; set; }
        public JsonElement SearchEvidence { get; set; }
    }
}
