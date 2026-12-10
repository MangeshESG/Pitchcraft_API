using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PitchGenApi.Database;
using PitchGenApi.Helpers;
using PitchGenApi.Interfaces;
using PitchGenApi.Model;

namespace PitchGenApi.Controllers
{
    /// <summary>
    /// Settings &gt; Admin &gt; Email patterns: what the known email pattern
    /// stage has learned, and the handful of levers an admin needs when it has
    /// learned something wrong — override a domain's format, block a domain,
    /// wipe its evidence, and run the backfill.
    ///
    /// Admin only, checked on every call from the caller's client id, the way
    /// the preset editor checks it.
    /// </summary>
    [ApiController]
    [Route("api/email-patterns")]
    public class EmailPatternAdminController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly IEmailPatternService _patterns;

        public EmailPatternAdminController(AppDbContext context, IEmailPatternService patterns)
        {
            _context = context;
            _patterns = patterns;
        }

        public sealed class OverrideRequest
        {
            public int ClientId { get; set; }

            /// <summary>A template such as "{first}.{last}", or empty to clear the override.</summary>
            public string? Template { get; set; }
        }

        public sealed class BlockRequest
        {
            public int ClientId { get; set; }
            public bool Blocked { get; set; }
        }

        public sealed class ClientRequest
        {
            public int ClientId { get; set; }
        }

        public sealed class BackfillRequest
        {
            public int ClientId { get; set; }

            /// <summary>replies | inbox | sent | unlocks | contacts | legacy</summary>
            public string Source { get; set; } = "";

            public long AfterId { get; set; }
            public int BatchSize { get; set; } = 500;
        }

        private async Task<bool> CallerIsAdminAsync(int clientId)
        {
            if (clientId <= 0)
                return false;

            // When the request carries a token, it must be the same account.
            var tokenClientId = User.FindFirst("UserId")?.Value;

            if (!string.IsNullOrEmpty(tokenClientId) &&
                (!int.TryParse(tokenClientId, out var parsed) || parsed != clientId))
                return false;

            return await _context.ClientDetails
                .AsNoTracking()
                .AnyAsync(client => client.Id == clientId && client.IsAdmin);
        }

        private IActionResult NotAdmin() =>
            StatusCode(403, new { success = false, message = "Only an admin can see or change email patterns." });

        // ------------------------------------------------------------ overview

        /// <summary>Table sizes and how the addresses handed out over the last 30 days turned out.</summary>
        [HttpGet("summary")]
        public async Task<IActionResult> GetSummary([FromQuery] int clientId)
        {
            if (!await CallerIsAdminAsync(clientId))
                return NotAdmin();

            var since = DateTime.UtcNow.AddDays(-30);

            var openPending = await _context.email_pattern_pending.CountAsync(p => p.ResolvedAt == null);

            var resolved = await _context.email_pattern_pending
                .AsNoTracking()
                .Where(p => p.ResolvedAt != null && p.ResolvedAt >= since)
                .GroupBy(p => p.Resolution)
                .Select(g => new { resolution = g.Key, count = g.Count() })
                .ToListAsync();

            return Ok(new
            {
                success = true,
                domains = await _context.email_pattern_domains.CountAsync(),
                companies = await _context.email_pattern_companies.CountAsync(),
                observations = await _context.email_pattern_observations.CountAsync(),
                exclusions = await _context.email_pattern_exclusions.CountAsync(),
                openPending,
                resolvedLast30Days = resolved,
                templates = EmailPatternTemplates.All
            });
        }

        // -------------------------------------------------------------- domains

        /// <summary>
        /// One page of domains, those with the most evidence first, each with
        /// its leading format. The leader here is a plain sum of confirmed
        /// weight; the stage's own scoring also weighs country and age, which
        /// the detail view and the preview show.
        /// </summary>
        [HttpGet("domains")]
        public async Task<IActionResult> GetDomains(
            [FromQuery] int clientId,
            [FromQuery] string? search,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize = 50)
        {
            if (!await CallerIsAdminAsync(clientId))
                return NotAdmin();

            page = Math.Max(1, page);
            pageSize = Math.Clamp(pageSize, 10, 200);

            var query = _context.email_pattern_domains.AsNoTracking().AsQueryable();

            if (!string.IsNullOrWhiteSpace(search))
            {
                var term = search.Trim().ToLowerInvariant();
                query = query.Where(d => d.Domain.Contains(term));
            }

            var total = await query.CountAsync();

            var rows = await query
                .Select(d => new
                {
                    d.Id,
                    d.Domain,
                    d.CompanyId,
                    d.MailProvider,
                    d.IsCatchAll,
                    d.IsRegionSplit,
                    d.IsBlocked,
                    d.ManualTemplate,
                    d.RegionHint,
                    Observations = _context.email_pattern_observations.Count(o => o.DomainId == d.Id),
                    LastObservedAt = _context.email_pattern_observations
                        .Where(o => o.DomainId == d.Id)
                        .Max(o => (DateTime?)o.ObservedAt)
                })
                .OrderByDescending(r => r.Observations)
                .ThenBy(r => r.Domain)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            var ids = rows.Select(r => r.Id).ToList();
            var companyIds = rows.Where(r => r.CompanyId != null).Select(r => r.CompanyId!.Value).Distinct().ToList();

            var templateTotals = await _context.email_pattern_observations
                .AsNoTracking()
                .Where(o => ids.Contains(o.DomainId) && o.Outcome == 1)
                .GroupBy(o => new { o.DomainId, o.Template })
                .Select(g => new { g.Key.DomainId, g.Key.Template, Weight = g.Sum(o => (int)o.Weight) })
                .ToListAsync();

            var companies = await _context.email_pattern_companies
                .AsNoTracking()
                .Where(c => companyIds.Contains(c.Id))
                .ToDictionaryAsync(c => c.Id, c => c.CompanyNameNormalised);

            var result = rows.Select(r =>
            {
                var templates = templateTotals.Where(t => t.DomainId == r.Id).OrderByDescending(t => t.Weight).ToList();
                var sum = templates.Sum(t => t.Weight);
                var top = templates.FirstOrDefault();

                return new
                {
                    id = r.Id,
                    domain = r.Domain,
                    company = r.CompanyId != null && companies.TryGetValue(r.CompanyId.Value, out var name) ? name : null,
                    mailProvider = r.MailProvider,
                    isCatchAll = r.IsCatchAll,
                    isRegionSplit = r.IsRegionSplit,
                    isBlocked = r.IsBlocked,
                    manualTemplate = r.ManualTemplate,
                    regionHint = r.RegionHint,
                    observations = r.Observations,
                    lastObservedAt = r.LastObservedAt,
                    topTemplate = r.ManualTemplate ?? top?.Template,
                    topShare = top == null || sum == 0 ? 0 : Math.Round((double)top.Weight / sum, 2)
                };
            });

            return Ok(new { success = true, total, page, pageSize, domains = result });
        }

        /// <summary>One domain with its latest evidence and the formats it has been seen using.</summary>
        [HttpGet("domains/{id:int}")]
        public async Task<IActionResult> GetDomain(int id, [FromQuery] int clientId)
        {
            if (!await CallerIsAdminAsync(clientId))
                return NotAdmin();

            var domain = await _context.email_pattern_domains.AsNoTracking().FirstOrDefaultAsync(d => d.Id == id);

            if (domain == null)
                return NotFound(new { success = false, message = "No such domain." });

            var company = domain.CompanyId == null
                ? null
                : await _context.email_pattern_companies.AsNoTracking().FirstOrDefaultAsync(c => c.Id == domain.CompanyId);

            var siblings = domain.CompanyId == null
                ? new List<object>()
                : (await _context.email_pattern_domains.AsNoTracking()
                    .Where(d => d.CompanyId == domain.CompanyId && d.Id != domain.Id)
                    .Select(d => new { d.Id, d.Domain, d.MxFingerprint })
                    .ToListAsync())
                    .Select(d => (object)new
                    {
                        id = d.Id,
                        domain = d.Domain,
                        sameMailServers = d.MxFingerprint != null && d.MxFingerprint == domain.MxFingerprint
                    })
                    .ToList();

            var templates = await _context.email_pattern_observations.AsNoTracking()
                .Where(o => o.DomainId == id)
                .GroupBy(o => o.Template)
                .Select(g => new
                {
                    template = g.Key,
                    confirmed = g.Count(o => o.Outcome == 1),
                    disproved = g.Count(o => o.Outcome == 0),
                    confirmedWeight = g.Sum(o => o.Outcome == 1 ? (int)o.Weight : 0),
                    lastSeen = g.Max(o => o.ObservedAt)
                })
                .OrderByDescending(t => t.confirmedWeight)
                .ToListAsync();

            var latest = await _context.email_pattern_observations.AsNoTracking()
                .Where(o => o.DomainId == id)
                .OrderByDescending(o => o.ObservedAt)
                .Take(100)
                .Select(o => new
                {
                    template = o.Template,
                    confirmed = o.Outcome == 1,
                    country = o.Country,
                    source = o.Source,
                    weight = o.Weight,
                    observedAt = o.ObservedAt
                })
                .ToListAsync();

            var websites = await _context.email_domain_links.AsNoTracking()
                .Where(l => l.MailDomainId == id)
                .OrderByDescending(l => l.SeenCount)
                .Select(l => new { website = l.WebsiteDomain, seen = l.SeenCount })
                .Take(20)
                .ToListAsync();

            return Ok(new
            {
                success = true,
                domain = new
                {
                    id = domain.Id,
                    domain = domain.Domain,
                    company = company?.CompanyNameNormalised,
                    companyLinkedInUrl = company?.LinkedInCompanyUrl,
                    regionHint = domain.RegionHint,
                    mxFingerprint = domain.MxFingerprint,
                    mailProvider = domain.MailProvider,
                    isCatchAll = domain.IsCatchAll,
                    isRegionSplit = domain.IsRegionSplit,
                    isBlocked = domain.IsBlocked,
                    manualTemplate = domain.ManualTemplate,
                    mxCheckedAt = domain.MxCheckedAt
                },
                siblings,
                websites,
                templates,
                observations = latest,
                exclusions = await _context.email_pattern_exclusions.CountAsync(x => x.DomainId == id)
            });
        }

        /// <summary>Sets or clears the format an admin knows this domain uses. It beats every observation.</summary>
        [HttpPost("domains/{id:int}/override")]
        public async Task<IActionResult> SetOverride(int id, [FromBody] OverrideRequest request)
        {
            if (!await CallerIsAdminAsync(request?.ClientId ?? 0))
                return NotAdmin();

            var domain = await _context.email_pattern_domains.FirstOrDefaultAsync(d => d.Id == id);

            if (domain == null)
                return NotFound(new { success = false, message = "No such domain." });

            if (string.IsNullOrWhiteSpace(request!.Template))
            {
                domain.ManualTemplate = null;
            }
            else
            {
                var template = EmailPatternTemplates.NormaliseTemplate(request.Template);

                if (template == null)
                {
                    return BadRequest(new
                    {
                        success = false,
                        message = "Not a format the stage knows. Use one of: " + string.Join(", ", EmailPatternTemplates.All)
                    });
                }

                domain.ManualTemplate = template;
            }

            await _context.SaveChangesAsync();

            return Ok(new { success = true, manualTemplate = domain.ManualTemplate });
        }

        /// <summary>Stops the stage learning or guessing at a domain, or lets it again.</summary>
        [HttpPost("domains/{id:int}/block")]
        public async Task<IActionResult> SetBlocked(int id, [FromBody] BlockRequest request)
        {
            if (!await CallerIsAdminAsync(request?.ClientId ?? 0))
                return NotAdmin();

            var updated = await _context.email_pattern_domains
                .Where(d => d.Id == id)
                .ExecuteUpdateAsync(set => set.SetProperty(d => d.IsBlocked, request!.Blocked));

            return updated == 0
                ? NotFound(new { success = false, message = "No such domain." })
                : Ok(new { success = true, isBlocked = request!.Blocked });
        }

        /// <summary>
        /// Forgets everything learned at a domain: its observations and its
        /// exclusions. The domain row stays, with its override and block flag,
        /// so the stage starts relearning from the next confirmed address.
        /// </summary>
        [HttpPost("domains/{id:int}/forget")]
        public async Task<IActionResult> Forget(int id, [FromBody] ClientRequest request)
        {
            if (!await CallerIsAdminAsync(request?.ClientId ?? 0))
                return NotAdmin();

            var observations = await _context.email_pattern_observations.Where(o => o.DomainId == id).ExecuteDeleteAsync();
            var exclusions = await _context.email_pattern_exclusions.Where(x => x.DomainId == id).ExecuteDeleteAsync();

            return Ok(new { success = true, observationsRemoved = observations, exclusionsRemoved = exclusions });
        }

        // -------------------------------------------------------------- preview

        /// <summary>
        /// What the stage would answer for a person, without running a search
        /// or spending anything. For checking a domain after an override, and
        /// for spot-checking the scoring against addresses you already know.
        /// </summary>
        [HttpGet("preview")]
        public async Task<IActionResult> Preview(
            [FromQuery] int clientId,
            [FromQuery] string? firstName,
            [FromQuery] string? lastName,
            [FromQuery] string? fullName,
            [FromQuery] string? domain,
            [FromQuery] string? website,
            [FromQuery] string? companyName,
            [FromQuery] string? location)
        {
            if (!await CallerIsAdminAsync(clientId))
                return NotAdmin();

            var resolution = await _patterns.ResolveAsync(new EmailPatternLookup
            {
                FirstName = firstName,
                LastName = lastName,
                FullName = fullName,
                Domain = domain,
                CompanyUrl = website,
                CompanyName = companyName,
                Location = location
            });

            return Ok(new { success = true, resolution });
        }

        // ------------------------------------------------------------- backfill

        /// <summary>
        /// One page of the one-off backfill. The admin screen calls this again
        /// with the returned cursor until it comes back null, so no request
        /// runs for longer than one page takes.
        /// </summary>
        [HttpPost("backfill")]
        public async Task<IActionResult> Backfill([FromBody] BackfillRequest request, CancellationToken cancellationToken)
        {
            if (!await CallerIsAdminAsync(request?.ClientId ?? 0))
                return NotAdmin();

            try
            {
                var (report, next) = await _patterns.BackfillAsync(
                    request!.Source, request.AfterId, request.BatchSize, cancellationToken);

                return Ok(new
                {
                    success = true,
                    examined = report.Examined,
                    learned = report.Learned,
                    bySource = report.BySource,
                    nextCursor = next
                });
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { success = false, message = ex.Message });
            }
        }

        /// <summary>Runs the daily outcome job and the MX refresh now, rather than waiting for the timer.</summary>
        [HttpPost("run-jobs")]
        public async Task<IActionResult> RunJobs([FromBody] ClientRequest request, CancellationToken cancellationToken)
        {
            if (!await CallerIsAdminAsync(request?.ClientId ?? 0))
                return NotAdmin();

            var report = await _patterns.RunOutcomeJobAsync(cancellationToken);
            var mx = await _patterns.RefreshMxAsync(200, cancellationToken);

            return Ok(new
            {
                success = true,
                examined = report.Examined,
                resolved = report.Resolved,
                learned = report.Learned,
                bySource = report.BySource,
                mxRefreshed = mx
            });
        }
    }
}
