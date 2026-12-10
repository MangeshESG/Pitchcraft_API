using System.Security.Cryptography;
using System.Text;
using DnsClient;
using DnsClient.Protocol;
using Microsoft.EntityFrameworkCore;
using PitchGenApi.Database;
using PitchGenApi.Helpers;
using PitchGenApi.Interfaces;
using PitchGenApi.Model;

namespace PitchGenApi.Services
{
    /// <summary>
    /// The known email pattern stage's memory: what format each company's mail
    /// domain uses, learned from every address we ever confirmed or saw fail.
    ///
    /// Three rules shape everything in here.
    ///
    /// The pattern belongs to the mail domain, not the company. acme.com and
    /// acme.in are separate rows that learn separately; the company only links
    /// them, and one may borrow from the other only when both deliver to the
    /// same mail servers.
    ///
    /// Country is a weight, not a key. Every observation carries the contact's
    /// country and counts three times as much for a contact in the same one,
    /// so a domain that formats its US and Indian staff differently is read
    /// correctly without splitting its evidence into buckets of one.
    ///
    /// Nothing here can settle a search. Every address is offered below the
    /// settle threshold and only becomes an answer once the verification stage
    /// that follows it in the preset says the mailbox exists — the order of
    /// stages is the verification, by design.
    ///
    /// Every public method opens its own DI scope and DbContext. The unlock
    /// that calls in here has its own context with its own transaction, and a
    /// failure to learn (the tables not created yet, a deadlock) must not leave
    /// half-written pattern rows tracked on it.
    /// </summary>
    public sealed class EmailPatternService : IEmailPatternService
    {
        /// <summary>Offered confidences per tier. All below the 80 threshold on purpose.</summary>
        private const int KnownConfidence = 75;
        private const int LikelyConfidence = 65;
        private const int HintConfidence = 50;

        private const double BorrowFactor = 0.6;
        private const int MaxObservationsRead = 600;

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IConfiguration _configuration;
        private readonly ILogger<EmailPatternService> _logger;

        public EmailPatternService(
            IServiceScopeFactory scopeFactory,
            IConfiguration configuration,
            ILogger<EmailPatternService> logger)
        {
            _scopeFactory = scopeFactory;
            _configuration = configuration;
            _logger = logger;
        }

        private int DeliveredAfterDays =>
            Math.Max(1, _configuration.GetValue<int?>("EmailPattern:DeliveredAfterDays") ?? 7);

        // ================================================================ read

        public async Task<EmailPatternResolution> ResolveAsync(
            EmailPatternLookup lookup,
            CancellationToken cancellationToken = default)
        {
            var resolution = new EmailPatternResolution();

            var name = PersonNameNormaliser.Parse(lookup.FirstName, lookup.LastName, lookup.FullName);

            if (name == null)
            {
                resolution.Reason = "No usable first name, so no address can be built.";
                return resolution;
            }

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var country = await CountryResolver.ResolveAsync(db, lookup.Location, cancellationToken);
            resolution.Country = country;

            var candidates = await CandidateDomainsAsync(db, lookup, country, cancellationToken);

            if (candidates.Count == 0)
            {
                resolution.Reason = "No company mail domain could be worked out from the contact, its website or its company.";
                return resolution;
            }

            EmailPatternResolution? best = null;

            foreach (var (domainName, why) in candidates)
            {
                resolution.DomainsTried.Add(domainName + " (" + why + ")");

                var attempt = await ResolveOnDomainAsync(db, domainName, why, name, country, lookup.RejectedEmail, cancellationToken);

                if (attempt == null)
                    continue;

                if (best == null || TierRank(attempt.Tier) > TierRank(best.Tier))
                    best = attempt;

                // The first domain that knows its format well is the answer;
                // a weaker one is kept in case nothing better turns up.
                if (attempt.Tier == "known")
                    break;
            }

            if (best == null || !best.HasAnswer)
            {
                resolution.Domain = candidates[0].Domain;
                resolution.DomainReason = candidates[0].Why;
                resolution.Reason = best?.Reason ??
                    "None of the candidate domains has any recorded evidence of its email format yet.";
                resolution.Scores = best?.Scores ?? new();
                return resolution;
            }

            best.Country = country;
            best.DomainsTried = resolution.DomainsTried;
            return best;
        }

        private static int TierRank(string tier) => tier switch
        {
            "known" => 3,
            "likely" => 2,
            "hint" => 1,
            _ => 0
        };

        /// <summary>
        /// The mail domains worth asking about, most trustworthy first.
        ///
        /// An address already on the contact names its mail domain outright.
        /// A website only suggests one — acme.com's people may be at
        /// acmecorp.com — so a website is first looked up in the learned
        /// website-to-mail map. The company's own list comes last, preferring a
        /// domain whose country matches the contact's.
        /// </summary>
        private static async Task<List<(string Domain, string Why)>> CandidateDomainsAsync(
            AppDbContext db,
            EmailPatternLookup lookup,
            string? country,
            CancellationToken cancellationToken)
        {
            var result = new List<(string Domain, string Why)>();

            void Add(string? domain, string why)
            {
                if (domain != null && !result.Any(item => item.Domain == domain))
                    result.Add((domain, why));
            }

            Add(DomainNames.NormaliseDomain(DomainNames.DomainOfEmail(lookup.ContactEmail)),
                "the domain of the address already on the contact");

            Add(DomainNames.NormaliseDomain(lookup.Domain), "the domain sent with the request");

            foreach (var (website, why) in new[]
                     {
                         (lookup.CompanyUrl, "the company website"),
                         (lookup.AiWebsite, "the website the online search found")
                     })
            {
                var websiteDomain = DomainNames.NormaliseDomain(website);

                if (websiteDomain == null)
                    continue;

                var mapped = await db.email_domain_links
                    .AsNoTracking()
                    .Where(link => link.WebsiteDomain == websiteDomain)
                    .OrderByDescending(link => link.SeenCount)
                    .Join(db.email_pattern_domains, link => link.MailDomainId, d => d.Id, (link, d) => d.Domain)
                    .FirstOrDefaultAsync(cancellationToken);

                if (mapped != null)
                    Add(mapped, "where people at " + websiteDomain + " have had their mail");

                Add(websiteDomain, why);
            }

            var company = await FindCompanyAsync(db, lookup.CompanyLinkedInUrl, lookup.CompanyName, cancellationToken);

            if (company != null)
            {
                var domains = await db.email_pattern_domains
                    .AsNoTracking()
                    .Where(d => d.CompanyId == company.Id && !d.IsBlocked)
                    .Select(d => new { d.Domain, d.RegionHint })
                    .ToListAsync(cancellationToken);

                foreach (var d in domains.Where(d => country != null && d.RegionHint == country))
                    Add(d.Domain, "the company's domain for " + country);

                Add(company.CanonicalDomain, "the company's main mail domain");

                foreach (var d in domains)
                    Add(d.Domain, "another domain this company uses");
            }

            return result.Take(4).ToList();
        }

        private async Task<EmailPatternResolution?> ResolveOnDomainAsync(
            AppDbContext db,
            string domainName,
            string why,
            PersonName name,
            string? country,
            string? rejectedEmail,
            CancellationToken cancellationToken)
        {
            var domain = await db.email_pattern_domains
                .AsNoTracking()
                .FirstOrDefaultAsync(d => d.Domain == domainName, cancellationToken);

            if (domain == null)
                return null;

            var resolution = new EmailPatternResolution
            {
                DomainId = domain.Id,
                Domain = domain.Domain,
                DomainReason = why,
                IsCatchAll = domain.IsCatchAll
            };

            if (domain.IsBlocked)
            {
                resolution.Reason = domain.Domain + " is blocked from pattern guessing.";
                return resolution;
            }

            List<EmailPatternTemplateScore> scores;
            var regionSplit = false;

            if (!string.IsNullOrWhiteSpace(domain.ManualTemplate) &&
                EmailPatternTemplates.IsKnown(domain.ManualTemplate))
            {
                scores = new List<EmailPatternTemplateScore>
                {
                    new() { Template = domain.ManualTemplate!, Score = 99, Share = 1, People = 99 }
                };
            }
            else
            {
                var observations = await ReadObservationsAsync(db, domain.Id, cancellationToken);
                scores = Score(observations, country, 1.0);
                regionSplit = DetectRegionSplit(observations);

                if (regionSplit != domain.IsRegionSplit)
                {
                    await db.email_pattern_domains
                        .Where(d => d.Id == domain.Id)
                        .ExecuteUpdateAsync(set => set.SetProperty(d => d.IsRegionSplit, regionSplit), cancellationToken);
                }

                if (FlippedRecently(observations, scores))
                {
                    // The latest evidence disagrees with the long-run winner:
                    // the company has probably changed its mail system. Treat
                    // the domain as barely known until it relearns.
                    foreach (var score in scores)
                        score.Score = Math.Min(score.Score, 1.0);
                }

                if (scores.All(s => s.Score <= 0) && domain.CompanyId != null && domain.MxFingerprint != null)
                {
                    var borrowed = await BorrowFromSiblingsAsync(db, domain, country, cancellationToken);

                    if (borrowed.Count > 0)
                    {
                        scores = borrowed;
                        resolution.Borrowed = true;
                    }
                }
            }

            resolution.IsRegionSplit = regionSplit;
            resolution.Scores = scores;

            var ranked = scores.Where(s => s.Score > 0).OrderByDescending(s => s.Score)
                .ThenBy(s => EmailPatternTemplates.All.ToList().IndexOf(s.Template))
                .ToList();

            if (ranked.Count == 0)
            {
                resolution.Reason = "There is no positive evidence for any format at " + domain.Domain + ".";
                return resolution;
            }

            // The first ranked format whose address is neither excluded nor the
            // one a forced refresh rejected.
            foreach (var candidate in ranked)
            {
                var email = EmailPatternTemplates.RenderAddress(candidate.Template, name, domain.Domain);

                if (email == null)
                    continue;

                if (SameAddress(email, rejectedEmail))
                    continue;

                var hash = Hash(email);
                var excluded = await db.email_pattern_exclusions
                    .AsNoTracking()
                    .AnyAsync(x => x.DomainId == domain.Id && x.EmailHash == hash, cancellationToken);

                if (excluded)
                    continue;

                resolution.Template = candidate.Template;
                resolution.Email = email;
                resolution.Tier = TierOf(candidate, regionSplit, country);
                resolution.Confidence = resolution.Tier switch
                {
                    "known" => KnownConfidence,
                    "likely" => LikelyConfidence,
                    _ => HintConfidence
                };

                resolution.Reason =
                    (resolution.Borrowed ? "Borrowed from a sister domain on the same mail servers: " : "") +
                    candidate.Template + " scores " + candidate.Score.ToString("0.0") +
                    " (" + (candidate.Share * 100).ToString("0") + "% of the evidence, " +
                    candidate.People + " people) at " + domain.Domain + ".";

                return resolution;
            }

            resolution.Reason = "Every format with evidence at " + domain.Domain +
                " produces an address already proven wrong for this person.";
            return resolution;
        }

        private static string TierOf(EmailPatternTemplateScore score, bool regionSplit, string? country)
        {
            // A domain that formats different countries differently cannot be
            // confident about a contact whose country we do not know.
            var regionDoubt = regionSplit && country == null;

            if (score.Score >= 3 && score.People >= 2 && score.Share >= 0.75 &&
                !score.RecentlyDisproved && !regionDoubt)
                return "known";

            if (score.Score >= 1.5 && score.Share >= 0.5 && !regionDoubt)
                return "likely";

            return "hint";
        }

        private sealed record ObservationRow(
            string Template, byte Outcome, string? Country, byte Weight, byte[] EmailHash, DateTime ObservedAt);

        private static async Task<List<ObservationRow>> ReadObservationsAsync(
            AppDbContext db, int domainId, CancellationToken cancellationToken) =>
            await db.email_pattern_observations
                .AsNoTracking()
                .Where(o => o.DomainId == domainId)
                .OrderByDescending(o => o.ObservedAt)
                .Take(MaxObservationsRead)
                .Select(o => new ObservationRow(o.Template, o.Outcome, o.Country, o.Weight, o.EmailHash, o.ObservedAt))
                .ToListAsync(cancellationToken);

        /// <summary>
        /// score = Σ weight of confirmations − 2 × Σ weight of disproofs, each
        /// weight scaled by how close the observation's country is to the
        /// contact's and halved for every year of age.
        /// </summary>
        private static List<EmailPatternTemplateScore> Score(
            List<ObservationRow> observations, string? country, double factor)
        {
            var now = DateTime.UtcNow;
            var scores = new Dictionary<string, EmailPatternTemplateScore>();
            var people = new Dictionary<string, HashSet<string>>();

            foreach (var o in observations)
            {
                if (!scores.TryGetValue(o.Template, out var score))
                {
                    score = new EmailPatternTemplateScore { Template = o.Template };
                    scores[o.Template] = score;
                    people[o.Template] = new HashSet<string>();
                }

                var ageDays = Math.Max(0, (now - o.ObservedAt).TotalDays);
                var w = o.Weight / 100.0 * RegionFactor(country, o.Country) * Math.Pow(0.5, ageDays / 365.0) * factor;

                if (o.Outcome == 1)
                {
                    score.Score += w;
                    people[o.Template].Add(Convert.ToHexString(o.EmailHash));
                }
                else
                {
                    score.Score -= 2 * w;

                    if (ageDays <= 90)
                        score.RecentlyDisproved = true;
                }
            }

            var positive = scores.Values.Where(s => s.Score > 0).Sum(s => s.Score);

            foreach (var score in scores.Values)
            {
                score.Share = positive > 0 && score.Score > 0 ? score.Score / positive : 0;
                score.People = people[score.Template].Count;
            }

            return scores.Values.OrderByDescending(s => s.Score).ToList();
        }

        private static double RegionFactor(string? contactCountry, string? observationCountry)
        {
            if (contactCountry == null || observationCountry == null)
                return 1.2;

            if (string.Equals(contactCountry, observationCountry, StringComparison.OrdinalIgnoreCase))
                return 3.0;

            var a = CountryResolver.RegionGroupOf(contactCountry);
            var b = CountryResolver.RegionGroupOf(observationCountry);

            return a != null && a == b ? 1.5 : 1.0;
        }

        /// <summary>
        /// Whether two countries each clearly prefer a different format at this
        /// domain. Needs at least two confirmed people in each, so one odd
        /// address does not split a domain.
        /// </summary>
        private static bool DetectRegionSplit(List<ObservationRow> observations)
        {
            var winners = observations
                .Where(o => o.Outcome == 1 && o.Country != null)
                .GroupBy(o => o.Country!)
                .Select(byCountry =>
                {
                    var total = byCountry.Count();
                    var top = byCountry.GroupBy(o => o.Template)
                        .Select(t => new { Template = t.Key, Count = t.Count() })
                        .OrderByDescending(t => t.Count)
                        .First();

                    return new { Total = total, top.Template, Share = (double)top.Count / total };
                })
                .Where(c => c.Total >= 2 && c.Share >= 0.7)
                .Select(c => c.Template)
                .Distinct()
                .Count();

            return winners >= 2;
        }

        /// <summary>
        /// True when at least three of the latest five confirmations disagree
        /// with the format that leads overall — what a move from one mail
        /// system to another looks like from here.
        /// </summary>
        private static bool FlippedRecently(List<ObservationRow> observations, List<EmailPatternTemplateScore> scores)
        {
            var leader = scores.FirstOrDefault(s => s.Score > 0)?.Template;

            if (leader == null)
                return false;

            var latest = observations.Where(o => o.Outcome == 1).Take(5).ToList();

            return latest.Count == 5 && latest.Count(o => o.Template != leader) >= 3;
        }

        /// <summary>
        /// Evidence from the company's other domains, only when they deliver to
        /// the same mail servers as this one. Same MX means one Google or
        /// Microsoft tenant and, nearly always, one format; different MX means
        /// a separate system and nothing transfers.
        /// </summary>
        private static async Task<List<EmailPatternTemplateScore>> BorrowFromSiblingsAsync(
            AppDbContext db, EmailPatternDomain domain, string? country, CancellationToken cancellationToken)
        {
            var siblingIds = await db.email_pattern_domains
                .AsNoTracking()
                .Where(d => d.CompanyId == domain.CompanyId && d.Id != domain.Id &&
                            d.MxFingerprint == domain.MxFingerprint && !d.IsBlocked)
                .Select(d => d.Id)
                .ToListAsync(cancellationToken);

            if (siblingIds.Count == 0)
                return new List<EmailPatternTemplateScore>();

            var observations = await db.email_pattern_observations
                .AsNoTracking()
                .Where(o => siblingIds.Contains(o.DomainId))
                .OrderByDescending(o => o.ObservedAt)
                .Take(MaxObservationsRead)
                .Select(o => new ObservationRow(o.Template, o.Outcome, o.Country, o.Weight, o.EmailHash, o.ObservedAt))
                .ToListAsync(cancellationToken);

            return Score(observations, country, BorrowFactor);
        }

        // =============================================================== write

        public async Task LearnAsync(EmailPatternEvidence evidence, CancellationToken cancellationToken = default)
        {
            if (evidence == null || string.IsNullOrWhiteSpace(evidence.Email))
                return;

            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                await LearnCoreAsync(db, evidence, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Email pattern learning failed for a {Source} observation.", evidence.Source);
            }
        }

        /// <summary>
        /// The one place an observation is written. Returns the number of
        /// observation rows added (several when the address fits more than one
        /// format for this name, each at a share of the weight).
        /// </summary>
        private static async Task<int> LearnCoreAsync(
            AppDbContext db, EmailPatternEvidence evidence, CancellationToken cancellationToken)
        {
            var email = evidence.Email.Trim().ToLowerInvariant();

            if (!System.Net.Mail.MailAddress.TryCreate(email, out _))
                return 0;

            var host = DomainNames.DomainOfEmail(email);
            var local = DomainNames.LocalPartOf(email);

            if (host == null || local == null || DomainNames.IsNonCompanyDomain(host))
                return 0;

            if (EmailPatternTemplates.IsRoleAccount(local))
                return 0;

            var name = PersonNameNormaliser.Parse(evidence.FirstName, evidence.LastName, evidence.FullName);

            if (name == null)
                return 0;

            var templates = EmailPatternTemplates.Detect(name, local);
            var domain = await GetOrCreateDomainAsync(db, host, cancellationToken);

            if (domain.IsBlocked)
                return 0;

            await LinkCompanyAndWebsiteAsync(db, domain, evidence, cancellationToken);

            var hash = Hash(email);

            if (!evidence.Confirmed)
                await AddExclusionAsync(db, domain.Id, hash, evidence.Reason ?? evidence.Source, cancellationToken);

            // An address we could not read a format out of still taught us the
            // company's mail domain (above); it is not evidence of a format.
            if (templates.Count == 0)
            {
                await db.SaveChangesAsync(cancellationToken);
                return 0;
            }

            var country = await CountryResolver.ResolveAsync(db, evidence.Location, cancellationToken);
            var weight = evidence.Weight ?? EmailPatternSources.WeightOf(evidence.Source);
            var share = (byte)Math.Max(1, weight / templates.Count);
            var outcome = (byte)(evidence.Confirmed ? 1 : 0);
            var added = 0;

            foreach (var template in templates)
            {
                // The dedupe key holds one row per address, outcome and source;
                // the template is not in it, so an ambiguous address is stored
                // under a hash per template to keep each reading.
                var rowHash = templates.Count == 1 ? hash : Hash(email + "#" + template);

                var exists = await db.email_pattern_observations.AnyAsync(o =>
                    o.DomainId == domain.Id && o.EmailHash == rowHash &&
                    o.Outcome == outcome && o.Source == evidence.Source, cancellationToken);

                if (exists)
                    continue;

                db.email_pattern_observations.Add(new EmailPatternObservation
                {
                    DomainId = domain.Id,
                    Template = template,
                    Outcome = outcome,
                    Country = country,
                    Source = evidence.Source,
                    Weight = share,
                    EmailHash = rowHash,
                    NormVersion = PersonNameNormaliser.NormVersion,
                    ObservedAt = DateTime.UtcNow
                });

                added++;
            }

            await SaveIgnoringDuplicatesAsync(db, cancellationToken);
            return added;
        }

        public async Task LearnClaimAsync(
            string domain, string template, string? location, CancellationToken cancellationToken = default)
        {
            var normalisedDomain = DomainNames.NormaliseDomain(domain);
            var normalisedTemplate = EmailPatternTemplates.NormaliseTemplate(template);

            if (normalisedDomain == null || normalisedTemplate == null)
                return;

            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                var row = await GetOrCreateDomainAsync(db, normalisedDomain, cancellationToken);

                if (row.IsBlocked)
                    return;

                // One claim per domain and format, ever: the model saying the
                // same thing on every search is one opinion, not many.
                var hash = Hash("claim:" + normalisedDomain + ":" + normalisedTemplate);

                var exists = await db.email_pattern_observations.AnyAsync(o =>
                    o.DomainId == row.Id && o.EmailHash == hash && o.Source == EmailPatternSources.AiClaim,
                    cancellationToken);

                if (exists)
                    return;

                db.email_pattern_observations.Add(new EmailPatternObservation
                {
                    DomainId = row.Id,
                    Template = normalisedTemplate,
                    Outcome = 1,
                    Country = await CountryResolver.ResolveAsync(db, location, cancellationToken),
                    Source = EmailPatternSources.AiClaim,
                    Weight = EmailPatternSources.WeightOf(EmailPatternSources.AiClaim),
                    EmailHash = hash,
                    NormVersion = PersonNameNormaliser.NormVersion
                });

                await SaveIgnoringDuplicatesAsync(db, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Storing the AI's pattern claim for {Domain} failed.", normalisedDomain);
            }
        }

        public async Task NoteDomainFactsAsync(
            string email, bool? catchAll, string? smtpProvider, CancellationToken cancellationToken = default)
        {
            var host = DomainNames.NormaliseDomain(DomainNames.DomainOfEmail(email));

            if (host == null || (catchAll == null && string.IsNullOrWhiteSpace(smtpProvider)))
                return;

            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                var row = await GetOrCreateDomainAsync(db, host, cancellationToken);

                if (catchAll != null)
                    row.IsCatchAll = catchAll;

                if (!string.IsNullOrWhiteSpace(smtpProvider) && string.IsNullOrWhiteSpace(row.MailProvider))
                    row.MailProvider = Truncate(smtpProvider.Trim().ToLowerInvariant(), 50);

                await db.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Recording verifier facts for {Domain} failed.", host);
            }
        }

        public async Task AddPendingAsync(
            int clientId, string? contactId, string email, string foundBy, string? location,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(email))
                return;

            var normalised = email.Trim().ToLowerInvariant();
            var host = DomainNames.NormaliseDomain(DomainNames.DomainOfEmail(normalised));

            if (host == null)
                return;

            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                var row = await GetOrCreateDomainAsync(db, host, cancellationToken);

                var open = await db.email_pattern_pending.AnyAsync(p =>
                    p.Email == normalised && p.ClientId == clientId && p.ResolvedAt == null, cancellationToken);

                if (open)
                    return;

                db.email_pattern_pending.Add(new EmailPatternPending
                {
                    ClientId = clientId,
                    ContactId = int.TryParse(contactId, out var id) ? id : null,
                    DomainId = row.Id,
                    Email = normalised,
                    Country = await CountryResolver.ResolveAsync(db, location, cancellationToken),
                    FoundBy = Truncate(foundBy, 30)
                });

                await db.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Recording a pending address for the pattern job failed.");
            }
        }

        public async Task LearnFromBounceAsync(
            string? recipientEmail, string? statusCode, string? bounceType, int? contactId, string? recipientName,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(recipientEmail) || !IsMailboxUnknown(statusCode, bounceType))
                return;

            try
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

                var evidence = await EvidenceForContactAsync(db, contactId, recipientEmail, recipientName, cancellationToken);
                evidence.Source = EmailPatternSources.Bounce;
                evidence.Confirmed = false;
                evidence.Reason = "Hard bounce " + statusCode;

                await LearnCoreAsync(db, evidence, cancellationToken);

                await db.email_pattern_pending
                    .Where(p => p.Email == evidence.Email && p.ResolvedAt == null)
                    .ExecuteUpdateAsync(set => set
                        .SetProperty(p => p.ResolvedAt, DateTime.UtcNow)
                        .SetProperty(p => p.Resolution, "bounced"), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Learning from a bounce failed.");
            }
        }

        /// <summary>
        /// Only "this mailbox does not exist" says anything about the address.
        /// A policy block (5.7.x), a full mailbox or a soft bounce is about the
        /// sender or the moment, not about whether we built the address right.
        /// </summary>
        private static bool IsMailboxUnknown(string? statusCode, string? bounceType)
        {
            if (!string.Equals(bounceType?.Trim(), "Hard Bounce", StringComparison.OrdinalIgnoreCase))
                return false;

            // 5.1.0 bad address, 5.1.1 unknown mailbox, 5.1.10 recipient not
            // found (Microsoft). Not 5.1.6 "moved", which is a person leaving.
            var code = statusCode?.Trim() ?? "";

            return code is "5.1.0" or "5.1.1" or "5.1.10";
        }

        // ================================================================ jobs

        public async Task<EmailPatternJobReport> RunOutcomeJobAsync(CancellationToken cancellationToken = default)
        {
            var report = new EmailPatternJobReport();

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            await ResolvePendingAsync(db, report, cancellationToken);
            await LearnFromRecentSendsAsync(db, report, cancellationToken);
            await LearnFromRecentRepliesAsync(db, report, cancellationToken);

            return report;
        }

        /// <summary>
        /// Each address the unlock handed out, once it has had time to bounce.
        /// A reply beats a delivery beats silence; a row nobody ever mailed
        /// expires after 60 days.
        ///
        /// A row is claimed by an UPDATE that only succeeds while it is still
        /// open, so two servers running this at once resolve each row once.
        /// </summary>
        private async Task ResolvePendingAsync(AppDbContext db, EmailPatternJobReport report, CancellationToken cancellationToken)
        {
            var cutoff = DateTime.UtcNow.AddDays(-DeliveredAfterDays);
            var expiry = DateTime.UtcNow.AddDays(-60);

            var rows = await db.email_pattern_pending
                .AsNoTracking()
                .Where(p => p.ResolvedAt == null && p.CreatedAt <= cutoff)
                .OrderBy(p => p.Id)
                .Take(500)
                .ToListAsync(cancellationToken);

            foreach (var row in rows)
            {
                report.Examined++;

                var replied = await db.EmailReplies.AsNoTracking().AnyAsync(r =>
                    r.FromEmail == row.Email && !r.IsAutoReply && r.ClientId == row.ClientId, cancellationToken);

                var sends = await db.EmailLogs.AsNoTracking()
                    .Where(l => l.ToEmail == row.Email && l.ClientId == row.ClientId && l.IsSuccess && l.SentAt != null)
                    .Select(l => new { l.SentAt, l.IsBounced, l.EmailRecipientName })
                    .ToListAsync(cancellationToken);

                string? resolution =
                    replied ? "replied"
                    : sends.Any(s => s.IsBounced) ? "bounced"
                    : sends.Any(s => s.SentAt <= cutoff) ? "delivered"
                    : row.CreatedAt <= expiry ? "expired"
                    : null;

                if (resolution == null)
                    continue;

                var claimed = await db.email_pattern_pending
                    .Where(p => p.Id == row.Id && p.ResolvedAt == null)
                    .ExecuteUpdateAsync(set => set
                        .SetProperty(p => p.ResolvedAt, DateTime.UtcNow)
                        .SetProperty(p => p.Resolution, resolution), cancellationToken);

                if (claimed == 0)
                    continue;

                report.Resolved++;

                // A bounce was learned when the inbox sync saved it, with its
                // status code; here it only closes the row.
                if (resolution is not ("replied" or "delivered"))
                    continue;

                var evidence = await EvidenceForContactAsync(
                    db, row.ContactId, row.Email, sends.FirstOrDefault()?.EmailRecipientName, cancellationToken);

                evidence.Source = resolution == "replied" ? EmailPatternSources.Reply : EmailPatternSources.Delivered;
                evidence.Weight = resolution == "replied" ? null : await DeliveredWeightAsync(db, row.DomainId, cancellationToken);

                var added = await SafeLearnAsync(db, evidence, cancellationToken);
                Count(report, evidence.Source, added);
            }
        }

        /// <summary>
        /// Every campaign send from the last fortnight that is old enough to
        /// have bounced and did not. The dedupe index makes re-reading the same
        /// sends tomorrow free of side effects.
        /// </summary>
        private async Task LearnFromRecentSendsAsync(AppDbContext db, EmailPatternJobReport report, CancellationToken cancellationToken)
        {
            var newest = DateTime.UtcNow.AddDays(-DeliveredAfterDays);
            var oldest = newest.AddDays(-7);

            var sends = await db.EmailLogs.AsNoTracking()
                .Where(l => l.IsSuccess && !l.IsBounced && l.SentAt != null && l.SentAt >= oldest && l.SentAt <= newest)
                .OrderBy(l => l.Id)
                .Select(l => new { l.ToEmail, l.ContactId, l.EmailRecipientName })
                .Take(5000)
                .ToListAsync(cancellationToken);

            foreach (var send in sends.DistinctBy(s => s.ToEmail?.Trim().ToLowerInvariant()))
            {
                report.Examined++;

                if (string.IsNullOrWhiteSpace(send.ToEmail))
                    continue;

                var evidence = await EvidenceForContactAsync(db, send.ContactId, send.ToEmail, send.EmailRecipientName, cancellationToken);
                evidence.Source = EmailPatternSources.Delivered;
                evidence.Weight = await DeliveredWeightAsync(db, DomainNames.DomainOfEmail(send.ToEmail), cancellationToken);

                Count(report, evidence.Source, await SafeLearnAsync(db, evidence, cancellationToken));
            }
        }

        private async Task LearnFromRecentRepliesAsync(AppDbContext db, EmailPatternJobReport report, CancellationToken cancellationToken)
        {
            var oldest = DateTime.UtcNow.AddDays(-14);

            var replies = await db.EmailReplies.AsNoTracking()
                .Where(r => !r.IsAutoReply && r.CreatedAt >= oldest && r.FromEmail != null && r.FromEmail != "mailer-daemon")
                .OrderBy(r => r.Id)
                .Select(r => new { r.FromEmail, r.FromName, r.ContactId })
                .Take(5000)
                .ToListAsync(cancellationToken);

            foreach (var reply in replies.DistinctBy(r => r.FromEmail!.Trim().ToLowerInvariant()))
            {
                report.Examined++;

                var evidence = await EvidenceForContactAsync(db, reply.ContactId, reply.FromEmail!, reply.FromName, cancellationToken);
                evidence.Source = EmailPatternSources.Reply;

                Count(report, evidence.Source, await SafeLearnAsync(db, evidence, cancellationToken));
            }
        }

        /// <summary>
        /// The weight of "it was delivered and did not bounce": high where the
        /// domain is known to reject unknown mailboxes, low where it accepts
        /// everything, in between when we do not know which.
        /// </summary>
        private static async Task<byte> DeliveredWeightAsync(AppDbContext db, int domainId, CancellationToken cancellationToken)
        {
            var catchAll = await db.email_pattern_domains.AsNoTracking()
                .Where(d => d.Id == domainId).Select(d => d.IsCatchAll).FirstOrDefaultAsync(cancellationToken);

            return DeliveredWeightFor(catchAll);
        }

        private static async Task<byte> DeliveredWeightAsync(AppDbContext db, string? host, CancellationToken cancellationToken)
        {
            if (host == null)
                return 50;

            var catchAll = await db.email_pattern_domains.AsNoTracking()
                .Where(d => d.Domain == host).Select(d => d.IsCatchAll).FirstOrDefaultAsync(cancellationToken);

            return DeliveredWeightFor(catchAll);
        }

        private static byte DeliveredWeightFor(bool? catchAll) => catchAll switch
        {
            false => EmailPatternSources.WeightOf(EmailPatternSources.Delivered),
            true => EmailPatternSources.DeliveredToCatchAll,
            _ => 50
        };

        public async Task<int> RefreshMxAsync(int maxDomains, CancellationToken cancellationToken = default)
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var stale = DateTime.UtcNow.AddDays(-30);

            var domains = await db.email_pattern_domains
                .Where(d => !d.IsBlocked && (d.MxCheckedAt == null || d.MxCheckedAt < stale))
                .OrderBy(d => d.MxCheckedAt)
                .Take(maxDomains)
                .ToListAsync(cancellationToken);

            var client = new LookupClient(new LookupClientOptions { Timeout = TimeSpan.FromSeconds(5), Retries = 1 });
            var updated = 0;

            foreach (var domain in domains)
            {
                try
                {
                    var result = await client.QueryAsync(domain.Domain, QueryType.MX, cancellationToken: cancellationToken);

                    var hosts = result.Answers.MxRecords()
                        .Select(mx => mx.Exchange.Value.TrimEnd('.').ToLowerInvariant())
                        .Distinct()
                        .OrderBy(h => h)
                        .ToList();

                    var fingerprint = hosts.Count == 0 ? null : Truncate(string.Join("|", hosts), 400);

                    if (domain.MxFingerprint != null && fingerprint != null && domain.MxFingerprint != fingerprint)
                    {
                        _logger.LogInformation(
                            "Mail servers for {Domain} changed from {Old} to {New}; its format may change too.",
                            domain.Domain, domain.MxFingerprint, fingerprint);
                    }

                    domain.MxFingerprint = fingerprint;
                    domain.MailProvider = ProviderOf(hosts) ?? domain.MailProvider;
                    updated++;
                }
                catch (Exception ex) when (ex is DnsResponseException or System.Net.Sockets.SocketException or TimeoutException)
                {
                    // A domain that does not answer is retried next month.
                }

                domain.MxCheckedAt = DateTime.UtcNow;
            }

            await db.SaveChangesAsync(cancellationToken);
            return updated;
        }

        private static string? ProviderOf(List<string> hosts)
        {
            if (hosts.Count == 0)
                return null;

            bool Any(params string[] parts) => hosts.Any(h => parts.Any(p => h.Contains(p, StringComparison.Ordinal)));

            return Any("google.com", "googlemail.com") ? "google"
                : Any("outlook.com", "office365") ? "microsoft"
                : Any("mimecast") ? "mimecast"
                : Any("pphosted", "proofpoint") ? "proofpoint"
                : Any("barracuda") ? "barracuda"
                : Any("zoho") ? "zoho"
                : "other";
        }

        // ============================================================ backfill

        public async Task<(EmailPatternJobReport Report, long? NextCursor)> BackfillAsync(
            string source, long afterId, int batchSize, CancellationToken cancellationToken = default)
        {
            var report = new EmailPatternJobReport();

            batchSize = Math.Clamp(batchSize, 50, 2000);

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            long? next = null;

            switch ((source ?? "").Trim().ToLowerInvariant())
            {
                case "replies":
                {
                    var rows = await db.EmailReplies.AsNoTracking()
                        .Where(r => r.Id > afterId && !r.IsAutoReply && r.FromEmail != null && r.FromEmail != "mailer-daemon")
                        .OrderBy(r => r.Id).Take(batchSize)
                        .Select(r => new { r.Id, r.FromEmail, r.FromName, r.ContactId })
                        .ToListAsync(cancellationToken);

                    foreach (var r in rows)
                    {
                        report.Examined++;
                        var e = await EvidenceForContactAsync(db, r.ContactId, r.FromEmail!, r.FromName, cancellationToken);
                        e.Source = EmailPatternSources.Reply;
                        Count(report, e.Source, await SafeLearnAsync(db, e, cancellationToken));
                    }

                    next = rows.Count == batchSize ? rows[^1].Id : null;
                    break;
                }

                case "inbox":
                {
                    var rows = await db.InboxEmails.AsNoTracking()
                        .Where(r => r.Id > afterId && !r.IsAutoReply && r.FromEmail != null && r.FromName != null)
                        .OrderBy(r => r.Id).Take(batchSize)
                        .Select(r => new { r.Id, r.FromEmail, r.FromName, r.Contactid })
                        .ToListAsync(cancellationToken);

                    foreach (var r in rows)
                    {
                        report.Examined++;
                        var e = await EvidenceForContactAsync(db, r.Contactid, r.FromEmail!, r.FromName, cancellationToken);
                        e.Source = EmailPatternSources.Reply;
                        Count(report, e.Source, await SafeLearnAsync(db, e, cancellationToken));
                    }

                    next = rows.Count == batchSize ? rows[^1].Id : null;
                    break;
                }

                case "sent":
                {
                    var cutoff = DateTime.UtcNow.AddDays(-DeliveredAfterDays);

                    var rows = await db.EmailLogs.AsNoTracking()
                        .Where(l => l.Id > afterId && l.IsSuccess && l.SentAt != null && l.SentAt <= cutoff)
                        .OrderBy(l => l.Id).Take(batchSize)
                        .Select(l => new { l.Id, l.ToEmail, l.ContactId, l.EmailRecipientName, l.IsBounced, l.BounceReason })
                        .ToListAsync(cancellationToken);

                    foreach (var l in rows)
                    {
                        report.Examined++;

                        if (string.IsNullOrWhiteSpace(l.ToEmail))
                            continue;

                        var e = await EvidenceForContactAsync(db, l.ContactId, l.ToEmail, l.EmailRecipientName, cancellationToken);

                        if (l.IsBounced)
                        {
                            // Only a bounce whose saved record says the mailbox
                            // is unknown counts against the address.
                            var hard = await db.EmailBounces.AsNoTracking().AnyAsync(b =>
                                b.EmailLogId == l.Id && b.BounceType == "Hard Bounce" &&
                                (b.StatusCode == "5.1.0" || b.StatusCode == "5.1.1" || b.StatusCode == "5.1.10"),
                                cancellationToken);

                            if (!hard)
                                continue;

                            e.Source = EmailPatternSources.Bounce;
                            e.Confirmed = false;
                            e.Reason = "Hard bounce (backfill)";
                        }
                        else
                        {
                            e.Source = EmailPatternSources.Delivered;
                            e.Weight = await DeliveredWeightAsync(db, DomainNames.DomainOfEmail(l.ToEmail), cancellationToken);
                        }

                        Count(report, e.Source, await SafeLearnAsync(db, e, cancellationToken));
                    }

                    next = rows.Count == batchSize ? rows[^1].Id : null;
                    break;
                }

                case "unlocks":
                {
                    var rows = await db.UnlockedContacts.AsNoTracking()
                        .Where(u => u.Id > afterId && u.EmailId != null && u.EmailId != "")
                        .OrderBy(u => u.Id).Take(batchSize)
                        .Select(u => new { u.Id, u.EmailId, u.ContactId })
                        .ToListAsync(cancellationToken);

                    foreach (var u in rows)
                    {
                        report.Examined++;

                        if (!int.TryParse(u.ContactId, out var contactId))
                            continue;

                        var e = await EvidenceForContactAsync(db, contactId, u.EmailId, null, cancellationToken);
                        e.Source = EmailPatternSources.UnlockHistory;
                        Count(report, e.Source, await SafeLearnAsync(db, e, cancellationToken));
                    }

                    next = rows.Count == batchSize ? rows[^1].Id : null;
                    break;
                }

                case "contacts":
                {
                    var rows = await db.contacts.AsNoTracking()
                        .Where(c => c.id > afterId && c.email != null && c.email != "")
                        .OrderBy(c => c.id).Take(batchSize)
                        .Select(c => new
                        {
                            c.id, c.email, c.first_name, c.last_name, c.full_name,
                            c.country_or_address, c.company_name, c.CompanyLinkedInURL, c.website
                        })
                        .ToListAsync(cancellationToken);

                    foreach (var c in rows)
                    {
                        report.Examined++;

                        var e = new EmailPatternEvidence
                        {
                            Email = c.email!,
                            FirstName = c.first_name,
                            LastName = c.last_name,
                            FullName = c.full_name,
                            Location = c.country_or_address,
                            CompanyName = c.company_name,
                            CompanyLinkedInUrl = c.CompanyLinkedInURL,
                            Website = c.website,
                            Source = EmailPatternSources.ContactImport
                        };

                        Count(report, e.Source, await SafeLearnAsync(db, e, cancellationToken));
                    }

                    next = rows.Count == batchSize ? rows[^1].id : null;
                    break;
                }

                case "legacy":
                {
                    // The old table holds formats per domain with no addresses,
                    // so each becomes one weak observation keyed on the domain
                    // and format rather than on a person.
                    var rows = await db.EmailPattern.AsNoTracking()
                        .Where(p => p.Id > afterId)
                        .OrderBy(p => p.Id).Take(batchSize)
                        .Join(db.Domain, p => p.DomainId, d => d.id, (p, d) => new { p.Id, d.domain, p.EmailPatternName })
                        .ToListAsync(cancellationToken);

                    foreach (var p in rows)
                    {
                        report.Examined++;

                        var template = LegacyTemplate(p.EmailPatternName);
                        var host = DomainNames.NormaliseDomain(p.domain);

                        if (template == null || host == null)
                            continue;

                        var row = await GetOrCreateDomainAsync(db, host, cancellationToken);
                        var hash = Hash("legacy:" + host + ":" + template);

                        if (await db.email_pattern_observations.AnyAsync(o =>
                                o.DomainId == row.Id && o.EmailHash == hash && o.Source == EmailPatternSources.Legacy,
                                cancellationToken))
                            continue;

                        db.email_pattern_observations.Add(new EmailPatternObservation
                        {
                            DomainId = row.Id,
                            Template = template,
                            Outcome = 1,
                            Source = EmailPatternSources.Legacy,
                            Weight = EmailPatternSources.WeightOf(EmailPatternSources.Legacy),
                            EmailHash = hash,
                            NormVersion = PersonNameNormaliser.NormVersion
                        });

                        await SaveIgnoringDuplicatesAsync(db, cancellationToken);
                        Count(report, EmailPatternSources.Legacy, 1);
                    }

                    next = rows.Count == batchSize ? rows[^1].Id : null;
                    break;
                }

                default:
                    throw new ArgumentException(
                        "Unknown backfill source. Use replies, inbox, sent, unlocks, contacts or legacy.");
            }

            return (report, next);
        }

        private static string? LegacyTemplate(string? legacyName) => (legacyName ?? "").Trim().ToLowerInvariant() switch
        {
            "firstnameonly" => "{first}",
            "firstnamedotlastname" => "{first}.{last}",
            "firstinitialandlastname" => "{f}{last}",
            "firstinitialdotlastname" => "{f}.{last}",
            "firstinitialunderscorelastname" => "{f}_{last}",
            "firstnamedotlastinitial" => "{first}.{l}",
            "firstnameandlastname" => "{first}{last}",
            "firstnameunderscorelastinitial" => "{first}_{l}",
            "lastinitialdotfirstname" => "{l}.{first}",
            "lastinitialandfirstname" => "{l}{first}",
            "lastinitialunderscorefirstname" => "{l}_{first}",
            "lastnamedotfirstname" => "{last}.{first}",
            "lastnameunderscorefirstname" => "{last}_{first}",
            "lastnameandfirstname" => "{last}{first}",
            "lastnamedotfirstinitial" => "{last}.{f}",
            "lastnameunderscorefirstinitial" => "{last}_{f}",
            "lastnameandfirstinitial" => "{last}{f}",
            "firstnameandlastinitial" => "{first}{l}",
            "firstnameunderscorelastname" => "{first}_{last}",
            _ => null
        };

        // ============================================================= helpers

        /// <summary>
        /// The owner of an address, as well as we can tell: the contact record
        /// when there is one (first and last name, country, company), the
        /// display name on the mail otherwise.
        /// </summary>
        private static async Task<EmailPatternEvidence> EvidenceForContactAsync(
            AppDbContext db, int? contactId, string email, string? displayName, CancellationToken cancellationToken)
        {
            var evidence = new EmailPatternEvidence
            {
                Email = email.Trim().ToLowerInvariant(),
                FullName = CleanDisplayName(displayName)
            };

            if (contactId is > 0)
            {
                var contact = await db.contacts.AsNoTracking()
                    .Where(c => c.id == contactId.Value)
                    .Select(c => new
                    {
                        c.email, c.first_name, c.last_name, c.full_name, c.country_or_address,
                        c.company_name, c.CompanyLinkedInURL, c.website
                    })
                    .FirstOrDefaultAsync(cancellationToken);

                // The contact is only the owner if it still holds this address;
                // otherwise the mail went to someone else on the record.
                if (contact != null && SameAddress(contact.email, email))
                {
                    evidence.FirstName = contact.first_name;
                    evidence.LastName = contact.last_name;
                    evidence.FullName = contact.full_name ?? evidence.FullName;
                    evidence.Location = contact.country_or_address;
                    evidence.CompanyName = contact.company_name;
                    evidence.CompanyLinkedInUrl = contact.CompanyLinkedInURL;
                    evidence.Website = contact.website;
                }
            }

            return evidence;
        }

        /// <summary>"\"Smith, John (Acme)\" " and "john.smith@acme.com" are not names.</summary>
        private static string? CleanDisplayName(string? displayName)
        {
            if (string.IsNullOrWhiteSpace(displayName))
                return null;

            var text = displayName.Trim().Trim('"', '\'').Trim();

            return text.Contains('@') ? null : text;
        }

        private async Task<int> SafeLearnAsync(AppDbContext db, EmailPatternEvidence evidence, CancellationToken cancellationToken)
        {
            try
            {
                return await LearnCoreAsync(db, evidence, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // One bad row must not stop a job over thousands. Detach what it
                // left behind so the next row starts clean.
                db.ChangeTracker.Clear();
                _logger.LogDebug(ex, "Skipped a {Source} observation.", evidence.Source);
                return 0;
            }
        }

        private static void Count(EmailPatternJobReport report, string source, int added)
        {
            if (added <= 0)
                return;

            report.Learned += added;
            report.BySource[source] = report.BySource.TryGetValue(source, out var n) ? n + added : added;
        }

        private static async Task<EmailPatternDomain> GetOrCreateDomainAsync(
            AppDbContext db, string host, CancellationToken cancellationToken)
        {
            var existing = await db.email_pattern_domains.FirstOrDefaultAsync(d => d.Domain == host, cancellationToken);

            if (existing != null)
                return existing;

            var created = new EmailPatternDomain
            {
                Domain = host,
                RegionHint = DomainNames.RegionHintOf(host),
                IsBlocked = DomainNames.IsNonCompanyDomain(host)
            };

            db.email_pattern_domains.Add(created);

            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return created;
            }
            catch (DbUpdateException)
            {
                // Another request created it between our read and our insert.
                db.Entry(created).State = EntityState.Detached;

                return await db.email_pattern_domains.FirstAsync(d => d.Domain == host, cancellationToken);
            }
        }

        private static async Task<EmailPatternCompany?> FindCompanyAsync(
            AppDbContext db, string? linkedInUrl, string? companyName, CancellationToken cancellationToken)
        {
            var url = NormaliseLinkedInCompanyUrl(linkedInUrl);

            if (url != null)
            {
                var byUrl = await db.email_pattern_companies
                    .FirstOrDefaultAsync(c => c.LinkedInCompanyUrl == url, cancellationToken);

                if (byUrl != null)
                    return byUrl;
            }

            var name = NormaliseCompanyName(companyName);

            if (name == null)
                return null;

            // A bare name is only trusted when exactly one company has it:
            // "Global Solutions" is a dozen different employers.
            var byName = await db.email_pattern_companies
                .Where(c => c.CompanyNameNormalised == name)
                .Take(2)
                .ToListAsync(cancellationToken);

            return byName.Count == 1 ? byName[0] : null;
        }

        /// <summary>
        /// Ties a mail domain to its company and records a website that receives
        /// its mail elsewhere. Only ever fills gaps: a domain already tied to a
        /// company keeps it, because one mislabelled contact must not move it.
        /// </summary>
        private static async Task LinkCompanyAndWebsiteAsync(
            AppDbContext db, EmailPatternDomain domain, EmailPatternEvidence evidence, CancellationToken cancellationToken)
        {
            var websiteDomain = DomainNames.NormaliseDomain(evidence.Website);

            if (websiteDomain != null && websiteDomain != domain.Domain)
            {
                var link = await db.email_domain_links.FirstOrDefaultAsync(l =>
                    l.WebsiteDomain == websiteDomain && l.MailDomainId == domain.Id, cancellationToken);

                if (link == null)
                {
                    db.email_domain_links.Add(new EmailDomainLink
                    {
                        WebsiteDomain = websiteDomain,
                        MailDomainId = domain.Id
                    });
                }
                else
                {
                    link.SeenCount++;
                    link.LastSeenAt = DateTime.UtcNow;
                }
            }

            if (domain.CompanyId != null)
                return;

            var url = NormaliseLinkedInCompanyUrl(evidence.CompanyLinkedInUrl);
            var name = NormaliseCompanyName(evidence.CompanyName);

            if (url == null && name == null)
                return;

            var company = await FindCompanyAsync(db, url, name, cancellationToken);

            if (company == null && url != null)
            {
                company = new EmailPatternCompany
                {
                    LinkedInCompanyUrl = url,
                    CompanyNameNormalised = name ?? domain.Domain,
                    CanonicalDomain = domain.Domain
                };

                db.email_pattern_companies.Add(company);
                await db.SaveChangesAsync(cancellationToken);
            }
            else if (company == null && name != null)
            {
                // Without a LinkedIn page a name is weak; create the company only
                // when no other company already uses it.
                var taken = await db.email_pattern_companies.AnyAsync(c => c.CompanyNameNormalised == name, cancellationToken);

                if (taken)
                    return;

                company = new EmailPatternCompany
                {
                    CompanyNameNormalised = name,
                    CanonicalDomain = domain.Domain
                };

                db.email_pattern_companies.Add(company);
                await db.SaveChangesAsync(cancellationToken);
            }

            if (company == null)
                return;

            domain.CompanyId = company.Id;
            company.CanonicalDomain ??= domain.Domain;
        }

        private static async Task AddExclusionAsync(
            AppDbContext db, int domainId, byte[] hash, string reason, CancellationToken cancellationToken)
        {
            var exists = await db.email_pattern_exclusions
                .AnyAsync(x => x.DomainId == domainId && x.EmailHash == hash, cancellationToken);

            if (!exists)
            {
                db.email_pattern_exclusions.Add(new EmailPatternExclusion
                {
                    DomainId = domainId,
                    EmailHash = hash,
                    Reason = Truncate(reason, 200)
                });
            }
        }

        /// <summary>
        /// Saves, treating a unique-index clash as "someone recorded this
        /// first" rather than an error — the dedupe index is how two servers
        /// learning the same fact at once end up with one row.
        /// </summary>
        private static async Task SaveIgnoringDuplicatesAsync(AppDbContext db, CancellationToken cancellationToken)
        {
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (IsDuplicateKey(ex))
            {
                db.ChangeTracker.Clear();
            }
        }

        private static bool IsDuplicateKey(DbUpdateException ex) =>
            ex.InnerException is Microsoft.Data.SqlClient.SqlException sql && (sql.Number == 2601 || sql.Number == 2627);

        public static string? NormaliseLinkedInCompanyUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return null;

            var text = url.Trim().ToLowerInvariant();
            var at = text.IndexOf("linkedin.com/company/", StringComparison.Ordinal);

            if (at < 0)
                return null;

            var slug = text[(at + "linkedin.com/company/".Length)..].Split('/', '?', '#')[0];

            return slug.Length == 0 ? null : "linkedin.com/company/" + slug;
        }

        private static readonly string[] CompanySuffixes =
        {
            "private limited", "pvt ltd", "pvt. ltd.", "pvt. ltd", "pvt ltd.", "limited", "ltd", "ltd.", "llc", "l.l.c.",
            "inc", "inc.", "incorporated", "corp", "corp.", "corporation", "co", "co.", "company", "gmbh", "ag", "sa",
            "s.a.", "plc", "llp", "bv", "b.v.", "nv", "pty", "pty ltd", "srl", "s.r.l.", "spa", "s.p.a.", "oy", "ab", "as", "kk"
        };

        public static string? NormaliseCompanyName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return null;

            var text = " " + name.Trim().ToLowerInvariant().Replace(",", " ").Replace("&", " and ") + " ";
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ");

            var changed = true;

            while (changed)
            {
                changed = false;

                foreach (var suffix in CompanySuffixes)
                {
                    if (text.EndsWith(" " + suffix + " ", StringComparison.Ordinal))
                    {
                        text = text[..^(suffix.Length + 1)];
                        changed = true;
                    }
                }
            }

            text = text.Trim().Trim('.', '-').Trim();

            return text.Length < 2 ? null : Truncate(text, 300);
        }

        public static byte[] Hash(string value) =>
            SHA256.HashData(Encoding.UTF8.GetBytes(value.Trim().ToLowerInvariant()));

        private static bool SameAddress(string? left, string? right) =>
            !string.IsNullOrWhiteSpace(left) &&
            !string.IsNullOrWhiteSpace(right) &&
            string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

        private static string Truncate(string value, int max) =>
            value.Length <= max ? value : value[..max];
    }

    /// <summary>
    /// Free-text locations into ISO-3166 alpha-2 codes, using the country list
    /// the app already has (Countriesdropdown), loaded once per process.
    /// </summary>
    internal static class CountryResolver
    {
        private static IReadOnlyList<(string Name, string Iso2)>? _names;
        private static readonly SemaphoreSlim Gate = new(1, 1);

        private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
        {
            ["usa"] = "US", ["u.s.a."] = "US", ["u.s."] = "US", ["us"] = "US", ["america"] = "US",
            ["united states of america"] = "US", ["uk"] = "GB", ["u.k."] = "GB", ["england"] = "GB",
            ["scotland"] = "GB", ["wales"] = "GB", ["great britain"] = "GB", ["britain"] = "GB",
            ["uae"] = "AE", ["dubai"] = "AE", ["abu dhabi"] = "AE", ["ksa"] = "SA", ["holland"] = "NL",
            ["bharat"] = "IN", ["south korea"] = "KR", ["korea"] = "KR", ["russia"] = "RU", ["vietnam"] = "VN",
            ["czechia"] = "CZ", ["turkey"] = "TR", ["türkiye"] = "TR"
        };

        public static async Task<string?> ResolveAsync(AppDbContext db, string? location, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(location))
                return null;

            var names = await LoadAsync(db, cancellationToken);
            var text = location.Trim();

            // "Pune, Maharashtra, India": the country is usually last.
            var parts = text.Split(new[] { ',', '|', '/', '-' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .Where(p => p.Length > 0)
                .Reverse()
                .ToList();

            foreach (var part in parts)
            {
                if (Aliases.TryGetValue(part, out var alias))
                    return alias;

                var exact = names.FirstOrDefault(n =>
                    string.Equals(n.Name, part, StringComparison.OrdinalIgnoreCase) ||
                    (part.Length == 2 && string.Equals(n.Iso2, part, StringComparison.OrdinalIgnoreCase)));

                if (exact.Iso2 != null)
                    return exact.Iso2.ToUpperInvariant();
            }

            var lowered = " " + text.ToLowerInvariant() + " ";

            foreach (var (name, iso2) in names.OrderByDescending(n => n.Name.Length))
            {
                if (name.Length >= 4 && lowered.Contains(" " + name.ToLowerInvariant(), StringComparison.Ordinal))
                    return iso2.ToUpperInvariant();
            }

            foreach (var (alias, iso2) in Aliases.Where(a => a.Key.Length >= 3))
            {
                if (lowered.Contains(" " + alias + " ", StringComparison.Ordinal))
                    return iso2;
            }

            return null;
        }

        private static async Task<IReadOnlyList<(string Name, string Iso2)>> LoadAsync(
            AppDbContext db, CancellationToken cancellationToken)
        {
            if (_names != null)
                return _names;

            await Gate.WaitAsync(cancellationToken);

            try
            {
                if (_names != null)
                    return _names;

                var rows = await db.Countriesdropdown.AsNoTracking()
                    .Where(c => c.Name != null && c.Iso2 != null)
                    .Select(c => new { c.Name, c.Iso2 })
                    .ToListAsync(cancellationToken);

                _names = rows.Select(r => (r.Name!.Trim(), r.Iso2!.Trim())).ToList();
                return _names;
            }
            finally
            {
                Gate.Release();
            }
        }

        private static readonly Dictionary<string, string> Groups = BuildGroups();

        private static Dictionary<string, string> BuildGroups()
        {
            var groups = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            void Put(string group, params string[] codes)
            {
                foreach (var code in codes)
                    groups[code] = group;
            }

            Put("south-asia", "IN", "PK", "BD", "LK", "NP", "BT", "MV");
            Put("north-america", "US", "CA");
            Put("uk-ireland", "GB", "IE");
            Put("europe", "DE", "FR", "NL", "BE", "LU", "ES", "PT", "IT", "CH", "AT", "SE", "NO", "DK", "FI",
                "PL", "CZ", "SK", "HU", "RO", "BG", "GR", "HR", "SI", "EE", "LV", "LT", "IS");
            Put("middle-east", "AE", "SA", "QA", "KW", "BH", "OM", "JO", "LB", "IL", "TR", "EG");
            Put("apac", "SG", "MY", "ID", "TH", "PH", "VN", "HK", "TW", "JP", "KR", "CN");
            Put("oceania", "AU", "NZ");
            Put("africa", "ZA", "NG", "KE", "GH", "MA", "TZ", "UG", "ET");
            Put("latam", "MX", "BR", "AR", "CL", "CO", "PE", "UY", "EC", "VE", "CR", "PA");

            return groups;
        }

        public static string? RegionGroupOf(string? iso2) =>
            iso2 != null && Groups.TryGetValue(iso2, out var group) ? group : null;
    }
}
