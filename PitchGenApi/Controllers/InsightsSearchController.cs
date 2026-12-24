using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PitchGenApi.Database;
using PitchGenApi.Interfaces;
using PitchGenApi.Model;
using PitchGenApi.Model.DTOs;
using PitchGenApi.Services;

namespace PitchGenApi.Controllers
{
    /// <summary>Standalone Insights search endpoint, not wired into enrichment.</summary>
    [ApiController]
    [Authorize]
    [Route("api/insights-search")]
    public sealed class InsightsSearchController : ControllerBase
    {
        private readonly IPromptSettingsService _prompts;
        private readonly IAiModelSettingsService _models;
        private readonly DeepSeekPitchService _deepSeek;
        private readonly QwenPitchService _qwen;
        private readonly IPitchService _openAi;

        public InsightsSearchController(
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

        [HttpPost]
        public async Task<IActionResult> Search([FromBody] InsightsSearchRequest request)
        {
            var claimedClientId = User.FindFirstValue("UserId");
            if (!int.TryParse(claimedClientId, out var clientId) || clientId != request.ClientId)
                return Forbid();

            if (request.TargetFields.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                return BadRequest(new { message = "targetFields are required." });

            if (request.ContactsJson.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                return BadRequest(new { message = "contactsJson is required." });

            var prompt = await _prompts.GetPromptAsync(PromptKeys.DeepSeekSearch);
            if (string.IsNullOrWhiteSpace(prompt))
                return StatusCode(503, new { message = "Save the deep_seek_search prompt in Admin > Prompts first." });

            prompt = prompt
                .Replace("{today_date}", DateTime.UtcNow.ToString("yyyy-MM-dd"), StringComparison.Ordinal)
                .Replace("{target_fields}", request.TargetFields.GetRawText(), StringComparison.Ordinal)
                .Replace("{contacts_json}", request.ContactsJson.GetRawText(), StringComparison.Ordinal)
                .Replace("{user_instructions}", request.UserInstructions?.Trim() ?? "None", StringComparison.Ordinal);

            var modelName = await _models.GetModelAsync(AiModelPurposes.DeepSeekSearch);
            var generationRequest = new EnquiryRequest
            {
                Prompt = prompt,
                ScrappedData = "",
                ModelName = modelName,
                RequireJsonObject = false
            };

            var result = modelName.StartsWith("deepseek-", StringComparison.OrdinalIgnoreCase)
                ? await _deepSeek.GenerateWebSearchAsync(generationRequest, clientId)
                : modelName.StartsWith("qwen", StringComparison.OrdinalIgnoreCase)
                    ? await _qwen.GenerateWebSearchAsync(generationRequest, clientId)
                    : await _openAi.GenerateWebSearchAsync(generationRequest, clientId);

            if (!result.IsSuccess)
                return StatusCode(502, new { message = "Insights search failed.", error = result.Content });

            return Ok(new
            {
                success = true,
                model = modelName,
                content = result.Content,
                webSearchCalls = result.WebSearchCalls,
                searchEvidence = result.SearchEvidence,
                promptTokens = result.PromptTokens,
                completionTokens = result.CompletionTokens,
                totalTokens = result.TotalTokens,
                currentCost = result.CurrentCost
            });
        }

        [HttpPost("run")]
        public async Task<IActionResult> Run(
            [FromBody] InsightsRunRequest request,
            [FromServices] IContactValidationService validation,
            [FromServices] AppDbContext db,
            CancellationToken cancellationToken)
        {
            if (!int.TryParse(User.FindFirstValue("UserId"), out var clientId) ||
                clientId <= 0 || clientId != request.ClientId)
                return Forbid();

            var contactIds = request.ContactIds.Distinct().ToArray();
            var fields = request.Fields.Where(field => !string.IsNullOrWhiteSpace(field))
                .Select(field => field.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (contactIds.Length is < 1 or > 10 || fields.Length is < 1 or > 25)
                return BadRequest(new { message = "Select 1–10 contacts and 1–25 columns." });

            var input = await validation.BuildInsightsInputAsync(clientId, contactIds, fields, cancellationToken);
            if (input is null)
                return BadRequest(new { message = "One or more selected contacts or columns are unavailable." });

            using var contacts = JsonDocument.Parse(input.Value.ContactsJson);
            var targetFields = JsonSerializer.SerializeToElement(input.Value.Fields,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var search = await Search(new InsightsSearchRequest
            {
                ClientId = clientId,
                TargetFields = targetFields,
                ContactsJson = contacts.RootElement,
                UserInstructions = request.UserInstructions
            });

            if (search is not OkObjectResult evidence)
                return search;

            var searchEvidence = JsonSerializer.SerializeToElement(evidence.Value);
            if (searchEvidence.GetProperty("webSearchCalls").GetInt32() == 0)
                return StatusCode(502, new { message = "The search model returned no web searches. Check the DeepSeek Search prompt and model settings." });

            var analysis = await Enrich(new InsightsEnrichmentRequest
            {
                ClientId = clientId,
                TargetFields = targetFields,
                ContactsJson = contacts.RootElement,
                UserInstructions = request.UserInstructions,
                SearchEvidence = searchEvidence
            });
            if (analysis is not OkObjectResult result)
                return analysis;

            var output = JsonSerializer.SerializeToElement(result.Value).GetProperty("content").GetString();
            var findings = new Dictionary<int, (int Score, string? Comments, string Json)>();
            try
            {
                using var parsed = JsonDocument.Parse(output ?? "");
                foreach (var item in parsed.RootElement.EnumerateArray())
                {
                    if (!int.TryParse(item.GetProperty("ID").ToString(), out var id) || !contactIds.Contains(id) ||
                        !item.GetProperty("Insight confidence").TryGetInt32(out var score) || score is < 0 or > 100 ||
                        !findings.TryAdd(id, (score, item.GetProperty("Insight comments").GetString(), item.GetRawText())))
                        return StatusCode(502, new { message = "Insights returned an invalid contact ID or score." });
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                return StatusCode(502, new { message = "Insights returned an unreadable result." });
            }

            if (findings.Count != contactIds.Length)
                return StatusCode(502, new { message = "Insights did not return results for all selected contacts." });

            var rows = await db.contact_validations
                .Where(row => row.ClientId == clientId && contactIds.Contains(row.ContactId))
                .ToDictionaryAsync(row => row.ContactId, cancellationToken);
            var checkedAt = DateTime.UtcNow;
            foreach (var (id, finding) in findings)
            {
                if (!rows.TryGetValue(id, out var row))
                {
                    row = new ContactValidation { ClientId = clientId, ContactId = id, CreatedAt = checkedAt };
                    db.contact_validations.Add(row);
                }

                row.InsightsConfidence = finding.Score;
                row.InsightsComments = finding.Comments;
                row.InsightsCheckedAt = checkedAt;
                row.InsightsResultJson = finding.Json;
                row.UpdatedAt = checkedAt;
            }

            await db.SaveChangesAsync(cancellationToken);
            return result;
        }

        [HttpPost("enrich")]
        public async Task<IActionResult> Enrich([FromBody] InsightsEnrichmentRequest request)
        {
            var claimedClientId = User.FindFirst("UserId")?.Value;
            if (!int.TryParse(claimedClientId, out var clientId) || clientId != request.ClientId)
                return Forbid();

            if (request.TargetFields.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ||
                request.ContactsJson.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ||
                request.SearchEvidence.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            {
                return BadRequest(new
                {
                    message = "targetFields, contactsJson, and searchEvidence are required."
                });
            }

            var prompt = await _prompts.GetPromptAsync(PromptKeys.Insight);
            if (string.IsNullOrWhiteSpace(prompt))
                return StatusCode(503, new { message = "Save the insight prompt in Admin > Prompts first." });

            prompt = prompt
                .Replace("{today_date}", DateTime.UtcNow.ToString("yyyy-MM-dd"), StringComparison.Ordinal)
                .Replace("{target_fields}", request.TargetFields.GetRawText(), StringComparison.Ordinal)
                .Replace("{user_instructions}", request.UserInstructions?.Trim() ?? "None", StringComparison.Ordinal)
                .Replace("{contacts_json}", request.ContactsJson.GetRawText(), StringComparison.Ordinal)
                .Replace("{web_searched_data}", request.SearchEvidence.GetRawText(), StringComparison.Ordinal);

            var modelName = "qwen3.8-flash";
            var result = await _qwen.GeneratePitchAsync(new EnquiryRequest
            {
                Prompt = prompt,
                ScrappedData = "",
                ModelName = modelName,
                DisableWebSearchTool = true,
                RequireJsonObject = false
            });

            if (!result.IsSuccess)
                return StatusCode(502, new { message = "Insights enrichment failed.", error = result.Content });

            return Ok(new
            {
                success = true,
                model = modelName,
                content = result.Content,
                promptTokens = result.PromptTokens,
                completionTokens = result.CompletionTokens,
                totalTokens = result.TotalTokens,
                currentCost = result.CurrentCost
            });
        }
    }
}
