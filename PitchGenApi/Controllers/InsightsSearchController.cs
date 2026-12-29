using System.Security.Claims;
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
    /// <summary>
    /// Insights: researches one topic (funding, hiring, events ...) for the
    /// selected contacts and saves the organised answer into one of the
    /// client's custom attributes. A run is a background job working in
    /// batches, followed and stopped through api/contact-validation like any
    /// other check.
    /// </summary>
    [ApiController]
    [Authorize]
    [Route("api/insights-search")]
    public sealed class InsightsSearchController : ControllerBase
    {
        /// <summary>Most contacts listed in the panel after a run.</summary>
        private const int MaxResultRows = 50;

        private int SignedInClientId =>
            int.TryParse(User.FindFirstValue("UserId"), out var id) ? id : 0;

        /// <summary>
        /// Starts a run and returns straight away. The job is null when every
        /// contact already had an answer.
        /// </summary>
        [HttpPost("run")]
        public async Task<IActionResult> Run(
            [FromBody] InsightsRunRequest request,
            [FromServices] IContactValidationService validation,
            [FromServices] IServiceScopeFactory scopes,
            [FromServices] IHostApplicationLifetime lifetime,
            [FromServices] ILogger<InsightsSearchController> logger,
            CancellationToken cancellationToken)
        {
            if (SignedInClientId <= 0 || SignedInClientId != request.ClientId)
                return Forbid();

            InsightsQueued queued;
            try
            {
                queued = await validation.QueueInsightsAsync(request, cancellationToken);
            }
            catch (InvalidOperationException ex) when (ex.InnerException is null)
            {
                // Written for the user: no question, no credit, wrong attribute.
                return BadRequest(new { success = false, message = ex.Message });
            }

            if (queued.Job is { } job)
            {
                // Not awaited: the run takes minutes. It gets its own scope
                // because this request's ends with the response.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var scope = scopes.CreateScope();
                        await scope.ServiceProvider.GetRequiredService<IContactValidationService>()
                            .ProcessJobAsync(job.Id, lifetime.ApplicationStopping);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Insights job {JobId} could not be run.", job.Id);
                    }
                });
            }

            return Ok(new { success = true, job = queued.Job, skippedCount = queued.SkippedCount });
        }

        [HttpGet("job/{id:int}/results")]
        public async Task<IActionResult> Results(
            int id,
            [FromQuery] int clientId,
            [FromServices] AppDbContext db,
            CancellationToken cancellationToken)
        {
            if (SignedInClientId <= 0 || SignedInClientId != clientId)
                return Forbid();

            var job = await db.contact_validation_jobs.AsNoTracking().FirstOrDefaultAsync(
                j => j.Id == id && j.ClientId == clientId && j.CheckType == ValidationCheckTypes.Insights,
                cancellationToken);

            if (job is null)
                return NotFound(new { success = false, message = "No such Insights run." });

            return Ok(new
            {
                success = true,
                results = await InsightsResearchService.ResultsAsync(db, job, MaxResultRows, cancellationToken)
            });
        }
    }
}
