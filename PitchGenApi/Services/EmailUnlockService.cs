﻿namespace PitchGenApi.Services
{
    using Newtonsoft.Json;
    using Newtonsoft.Json.Linq;
    using PitchGenApi.Helpers;
    using PitchGenApi.Interfaces;
    using PitchGenApi.Model;
    using PitchGenApi.Model.DTOs;

    public sealed record AiEmailSearchOutcome(
        PitchResult SearchResult,
        string ModelName,
        string FinalPrompt,
        JArray Results,
        AiCompanyDetails? Company);

    /// <summary>
    /// The employer facts the email instruction asks for alongside the
    /// addresses. Each is null when the model could not source it.
    /// </summary>
    public sealed record AiCompanyDetails(
        string? Website,
        string? Industry,
        string? Size);

    /// <summary>
    /// The email unlock: one pass through whichever stages a preset asked for,
    /// in the order the preset put them in.
    ///
    /// This used to live in ExtensionController, which made it reachable only
    /// over HTTP by a signed-in extension. It is a service now because the
    /// Audience Assurance email check runs the same stages over a whole list,
    /// in a background job that has no HttpContext to read a claim from and no
    /// controller to call.
    ///
    /// It also used to be a fixed cascade of nested calls — cache, then
    /// Prospeo, then an AI web search, then Hunter inside it — which is why a
    /// preset could switch a stage off but never move one. It is now a loop
    /// over <see cref="EmailEnrichmentStages"/>, with every stage reading what
    /// the ones before it found out of a shared context. The pipeline it runs
    /// by default is the same one in the same order, and stops at the first
    /// stage to produce a confident address exactly as before — the difference
    /// is that "first" is now a property of the preset rather than of this
    /// file.
    ///
    /// One stage, verification, judges an address instead of finding one. It
    /// cannot settle a search and never deducts a credit; what it does is
    /// restate the winning candidate's confidence, which is why it sits last by
    /// default.
    ///
    /// Credit is deducted per contact, inside CompleteProspeoUnlockAsync and
    /// only once an address has actually been produced. A run that finds
    /// nothing costs nothing.
    /// </summary>
    public class EmailUnlockService : IEmailUnlockService
    {
        private readonly IExtensionRepository _extensionRepository;
        private readonly ContactRepository _contactRepository;
        private readonly IPitchService _pitchService;
        private readonly DeepSeekPitchService _deepSeekService;
        private readonly QwenPitchService _qwenService;
        private readonly IAiModelSettingsService _aiModelSettings;
        private readonly IPromptSettingsService _promptSettings;
        private readonly IHunterEmailService _hunterService;
        private readonly IProspeoEmailService _prospeoService;

        /// <summary>
        /// Verification, the one stage that judges an address rather than
        /// looking for one. Injected like the rest even though it can never be
        /// the stage that answers: a preset decides whether it runs, and that
        /// is not a decision this class gets to pre-empt by not holding it.
        /// </summary>
        private readonly IZeroBounceEmailService _zeroBounceService;

        /// <summary>
        /// The known email pattern stage's memory. Read by that stage, and fed
        /// by every other one: each winner, each verdict and each AI pattern
        /// block is evidence for the next contact at the same company.
        /// </summary>
        private readonly IEmailPatternService _patterns;

        public EmailUnlockService(
            IExtensionRepository extensionRepository,
            ContactRepository contactRepository,
            IPitchService pitchService,
            DeepSeekPitchService deepSeekService,
            QwenPitchService qwenService,
            IAiModelSettingsService aiModelSettings,
            IPromptSettingsService promptSettings,
            IHunterEmailService hunterService,
            IProspeoEmailService prospeoService,
            IZeroBounceEmailService zeroBounceService,
            IEmailPatternService patterns)
        {
            _extensionRepository = extensionRepository;
            _contactRepository = contactRepository;
            _pitchService = pitchService;
            _deepSeekService = deepSeekService;
            _qwenService = qwenService;
            _aiModelSettings = aiModelSettings;
            _promptSettings = promptSettings;
            _hunterService = hunterService;
            _prospeoService = prospeoService;
            _zeroBounceService = zeroBounceService;
            _patterns = patterns;
        }

        /// <summary>
        /// One address a stage produced, with how sure that stage was of it.
        ///
        /// A list of these replaces the two local variables the AI and Hunter
        /// stages used to compare against each other. The comparison was always
        /// "whichever of you scores higher wins"; with the pipeline reorderable
        /// there can be more than two of them and they can arrive in any order,
        /// so it has to be a collection rather than a pair.
        /// </summary>
        private sealed class EmailCandidate
        {
            public string Email { get; init; } = "";

            /// <summary>0-100, on the one scale every stage reports on.</summary>
            public int Confidence { get; set; }

            /// <summary>A key from <see cref="EmailEnrichmentStages"/>.</summary>
            public string StageKey { get; init; } = "";

            /// <summary>The short name this stage goes by in the trail: "cache", "prospeo", "ai", "hunter".</summary>
            public string TraceName { get; init; } = "";

            /// <summary>
            /// True once the verification stage has restated this candidate's
            /// confidence. Reported so the trace can say where a figure came
            /// from.
            /// </summary>
            public bool Verified { get; set; }

            /// <summary>
            /// Whether the stage that produced this address scored it itself.
            ///
            /// The cache and Prospeo do not: they either hold a verified
            /// address or they hold nothing, and the figure they are offered at
            /// here is this file's reading of "verified", not theirs. That
            /// distinction has to survive, because the result's Confidence has
            /// always been null for those two and the extension reads null as
            /// "no score to show" rather than as zero.
            /// </summary>
            public bool SelfScored { get; init; }
        }

        /// <summary>
        /// What the stages of one search have learned so far, and the only
        /// thing they share.
        ///
        /// The pipeline used to be a chain of nested calls, each handing the
        /// next the two or three facts it happened to need: Hunter was reached
        /// only from inside the AI stage and read its website and its best
        /// guess straight off the local variables there. That is exactly what
        /// made the order unchangeable. With this, every stage reads what
        /// earlier stages found and none of them knows which stage that was —
        /// so Hunter still gets the AI search's website when the AI search ran
        /// first, and falls back to the request's own domain when it did not.
        /// </summary>
        private sealed class EmailSearchContext
        {
            public EmailSearchContext(
                ProspeoUnlockRequestDto request,
                UnlockDiagnostics diagnostics,
                int threshold)
            {
                Request = request;
                Diagnostics = diagnostics;
                Threshold = threshold;
            }

            public ProspeoUnlockRequestDto Request { get; }

            public UnlockDiagnostics Diagnostics { get; }

            /// <summary>
            /// The score at or above which an answer is taken as settled, so
            /// the finders behind it are not asked. Hunter's configured
            /// threshold, which is where this number has always come from.
            /// </summary>
            public int Threshold { get; }

            public List<EmailCandidate> Candidates { get; } = new();

            /// <summary>
            /// The address a forced refresh is telling us is wrong. Read by the
            /// AI stage's ranking and by the tie-break below, so "try again"
            /// cannot hand back the same answer while some other stage has
            /// something else to offer.
            /// </summary>
            public string? RejectedEmail { get; set; }

            public UnlockCompanyDetails? Company { get; set; }

            /// <summary>
            /// The AI search's own outcome, kept because Hunter asks it for a
            /// website. Null until — or unless — that stage runs.
            /// </summary>
            public AiEmailSearchOutcome? AiSearch { get; set; }

            /// <summary>The AI stage's trace section, so a later stage can add to its reasoning.</summary>
            public UnlockAiDiagnostics? Ai { get; set; }

            public UnlockVerificationDetails? Verification { get; set; }

            /// <summary>
            /// The best answer so far: anything but the address a forced
            /// refresh rejected, then the highest confidence, then the stage
            /// that spoke first.
            ///
            /// That last rule is what keeps the old behaviour of a tie going to
            /// the AI search rather than to Hunter — in the default order the
            /// AI search is added first — without naming either of them.
            /// </summary>
            public EmailCandidate? Best => Candidates
                .OrderBy(candidate => SameAddress(candidate.Email, RejectedEmail))
                .ThenByDescending(candidate => candidate.Confidence)
                .FirstOrDefault();

            /// <summary>
            /// Whether the search can stop asking. A candidate at or above the
            /// threshold settles it; one below is kept but does not stop the
            /// stages behind it from trying to beat it.
            ///
            /// This reads the candidate's <em>current</em> confidence, which
            /// the verification stage may have lowered. A preset that puts
            /// verification in the middle therefore gets a useful consequence
            /// for free: an address verification has called undeliverable stops
            /// blocking the finders behind it, and the search carries on
            /// looking for a better one.
            /// </summary>
            public bool IsSettled => Best is { } best && best.Confidence >= Threshold;

            /// <summary>
            /// True when the preset is a branching flow. The arrows then
            /// decide what runs next, so nothing is skipped for being
            /// "settled", and verification judges the address the path just
            /// found rather than the best one overall.
            /// </summary>
            public bool FlowMode { get; set; }

            /// <summary>
            /// The most recent address no verification has looked at yet:
            /// what a verification box in a flow is checking.
            /// </summary>
            public EmailCandidate? LatestUnverified =>
                Candidates.LastOrDefault(candidate => !candidate.Verified);

            public void Offer(
                string? email,
                int confidence,
                string stageKey,
                string traceName,
                bool selfScored)
            {
                if (string.IsNullOrWhiteSpace(email))
                    return;

                Candidates.Add(new EmailCandidate
                {
                    Email = email.Trim(),
                    Confidence = confidence,
                    StageKey = stageKey,
                    TraceName = traceName,
                    SelfScored = selfScored
                });
            }
        }

        /// <summary>
        /// The name a stage goes by in the trail and in the admin trace.
        ///
        /// Deliberately not the registry key. These strings are read by the
        /// browser extension's trace panel and matched when a run counts what
        /// each stage achieved, so they are stored data in all but name. It
        /// lives on the registry entry now rather than in a switch here,
        /// because the run that reads those figures back has to agree with the
        /// run that wrote them.
        /// </summary>
        private static string TraceNameOf(string stageKey) =>
            EmailEnrichmentStages.TraceNameOf(stageKey);

        public async Task<UnlockEmailResult> UnlockAsync(
            ProspeoUnlockRequestDto request,
            bool isAdmin,
            CancellationToken cancellationToken,
            Action<string>? onStageStart = null)
        {
            if (request == null || request.ClientID <= 0)
            {
                return UnlockEmailResult.Failed(
                    request?.ContactID,
                    "A valid ClientID is required.");
            }

            // The trace below carries the raw prompt and the raw model reply, so
            // it is built for everyone but handed only to an admin. Whether the
            // caller is one is decided by the caller: this runs both behind an
            // authenticated endpoint and inside a background validation run,
            // and only the former has a User to read a claim from.
            var diagnostics = new UnlockDiagnostics();
            var totalTimer = System.Diagnostics.Stopwatch.StartNew();

            // Which stages this caller asked for, and in which order. An absent
            // list means every stage in its default order, so the extension —
            // which has never sent one — runs exactly as it always has.
            var stages = EmailEnrichmentStages.Normalize(request.Stages);

            var context = new EmailSearchContext(
                request, diagnostics, _hunterService.ConfidenceThreshold);

            void Stage(string name, string outcome, string detail, long elapsedMs) =>
                diagnostics.Stages.Add(new UnlockStageDiagnostics
                {
                    Name = name,
                    Outcome = outcome,
                    Detail = detail,
                    ElapsedMs = (int)elapsedMs
                });

            UnlockEmailResult Finish(UnlockEmailResult result, string mode, string reason)
            {
                if (string.IsNullOrEmpty(diagnostics.Mode))
                {
                    diagnostics.Mode = mode;
                    diagnostics.ModeReason = reason;
                }

                diagnostics.ElapsedMs = (int)totalTimer.ElapsedMilliseconds;
                result.Diagnostics = isAdmin ? diagnostics : null;

                // Out of the trace and onto the result, because this one figure
                // is needed by callers who must never see the trace. Every exit
                // from the chain goes through here, so a failed or found-nothing
                // search reports its cost too - it was billed either way.
                result.AiUsage = diagnostics.Ai?.Usage;
                result.PreviousEmail = context.RejectedEmail;

                // Contact data, not a trace: what the search learned about the
                // employer, and what it made of the address. Both go to every
                // caller. Nothing found at all is reported as nothing, not as
                // an empty shape the extension has to test three fields of.
                result.Company = context.Company?.HasAny == true ? context.Company : null;
                result.Verification = context.Verification;

                // The stage names and outcomes only — no prompt, no raw reply.
                // Unlike the trace above this goes to every caller, because a
                // bulk run counts stages without being entitled to read them.
                result.StageTrail = diagnostics.Stages
                    .Select(stage => new UnlockStageOutcome
                    {
                        Name = stage.Name,
                        Outcome = stage.Outcome,
                        Node = stage.Node,
                        Health = stage.Health,
                        Tool = stage.Tool,
                        Verdict = stage.Verdict,
                        Detail = stage.Detail
                    })
                    .ToList();

                // A supplier account problem is said once per stage, in words a
                // user can act on, with the supplier named only to an admin.
                result.HealthWarnings = diagnostics.Stages
                    .Where(stage => stage.Health != null)
                    .Select(stage => (Key: EmailEnrichmentStages.FindByTraceName(stage.Name)?.Key, stage.Tool))
                    .Where(entry => entry.Key != null)
                    .GroupBy(entry => entry.Key)
                    .Select(group => StageHealthIssues.Message(group.Key, group.First().Tool, isAdmin))
                    .ToList();

                return result;
            }

            // Announced as each stage begins, for a caller counting where its
            // contacts are. Wrapped because a progress callback must never be
            // the reason a paid lookup fails.
            void Beginning(string stageKey)
            {
                try
                {
                    onStageStart?.Invoke(stageKey);
                }
                catch
                {
                    // Reporting is not worth a run.
                }
            }

            if (!await _contactRepository.HasAvailableCreditAsync(request.ClientID))
            {
                Stage("credit", "error", "No unlock credit available.", 0);
                return Finish(
                    UnlockEmailResult.NoCredit(
                        request.ContactID,
                        "No unlock credit is available. Please buy credits to unlock this email."),
                    "none",
                    "Stopped before any lookup: the client has no unlock credit.");
            }

            // ----------------------------------------------------- the pipeline
            // One stage, and whether it found (or, for verification, passed)
            // an address. Each stage decides for itself whether it has
            // anything to work with, and adds exactly one entry to the trail
            // either way: "asked and it had nothing" and "never asked" are
            // different facts, and the run's figures are counted from the
            // difference. Its outcome is read back off that entry, so "found"
            // means exactly what the trail calls a hit.
            async Task<bool> RunStageAsync(
                string stageKey, List<string> ranSoFar, bool skipWhenSettled, string? nodeId = null)
            {
                var definition = EmailEnrichmentStages.Find(stageKey);

                if (definition == null)
                    return false;

                var traceName = TraceNameOf(stageKey);

                // A finder has nothing to add once an earlier one has answered
                // confidently. This is the old cascade's "stop at the first
                // stage that produces an address", stated as a rule instead of
                // as a return statement — which is what lets the stages be
                // reordered at all. A flow does not use it: there the arrows
                // say what runs next.
                if (skipWhenSettled && definition.Kind == EmailStageKind.Finder && context.IsSettled)
                {
                    Stage(traceName, "skipped",
                        "An earlier stage already found " + context.Best!.Email +
                        " at " + context.Best.Confidence + "%, at or above the " +
                        context.Threshold + "% threshold, so this stage was not asked.", 0);

                    return false;
                }

                if (definition.NeedsLinkedInUrl && string.IsNullOrWhiteSpace(request.LinkedInUrl))
                {
                    // The cache is keyed on the LinkedIn URL and Prospeo matches
                    // on one, so neither can say anything about a contact that
                    // has none. The extension always has one; a bulk list is
                    // full of contacts that do not, and turning those away would
                    // fail them for a field the check was never about.
                    Stage(traceName, "skipped",
                        "This contact has no LinkedIn URL, which is the only thing this stage can look up.", 0);

                    return false;
                }

                // A flow run reports the box, so its progress can say which of
                // two verification boxes a contact is sitting in.
                Beginning(nodeId ?? stageKey);

                var trailBefore = diagnostics.Stages.Count;

                switch (stageKey)
                {
                    case EmailEnrichmentStages.RecentlyFound:
                        await RunRecentlyFoundStageAsync(context, Stage);
                        break;

                    case EmailEnrichmentStages.KnownPattern:
                        await RunKnownPatternStageAsync(context, Stage, cancellationToken);
                        break;

                    case EmailEnrichmentStages.PrimarySources:
                        await RunPrimarySourcesStageAsync(context, Stage, cancellationToken);
                        break;

                    case EmailEnrichmentStages.OnlineSources:
                        await RunOnlineSourcesStageAsync(context, Stage, cancellationToken);
                        break;

                    case EmailEnrichmentStages.HigherSources:
                        await RunHigherSourcesStageAsync(context, Stage);
                        break;

                    case EmailEnrichmentStages.EmailVerification:
                        await RunEmailVerificationStageAsync(context, ranSoFar, Stage, cancellationToken);
                        break;
                }

                var entry = diagnostics.Stages
                    .Skip(trailBefore)
                    .LastOrDefault(e => e.Name == traceName);

                return entry?.Outcome == "hit";
            }

            // Which ending a flow reached. A list preset, and a flow exit left
            // unconnected, both end the ordinary way: with the best address.
            var flow = request.Flow != null && EmailEnrichmentFlows.Validate(request.Flow).Count == 0
                ? request.Flow
                : null;

            var endedWithNoEmail = false;

            if (flow == null)
            {
                // One pass, in the preset's order.
                foreach (var stageKey in stages)
                    await RunStageAsync(stageKey, stages, skipWhenSettled: true);
            }
            else
            {
                // Follow the arrows: each stage's found / not found picks the
                // next box. The flow was checked for loops, and the step limit
                // is only a second guard against a flow that got past that.
                context.FlowMode = true;
                diagnostics.FlowPath = new List<string>();

                var byId = flow.Nodes
                    .GroupBy(node => node.Id)
                    .ToDictionary(group => group.Key, group => group.First());

                var ranSoFar = new List<string>();
                var currentId = flow.Start;

                for (var step = 0; step < EmailEnrichmentFlows.MaxNodes && currentId != null; step++)
                {
                    if (!byId.TryGetValue(currentId, out var node))
                        break;

                    if (node.Type == EmailFlowNodeTypes.EndFound)
                    {
                        diagnostics.FlowPath.Add("end: use this address");
                        currentId = null;
                        break;
                    }

                    if (node.Type == EmailFlowNodeTypes.EndNone)
                    {
                        diagnostics.FlowPath.Add("end: no email found");
                        endedWithNoEmail = true;
                        currentId = null;
                        break;
                    }

                    var stageKey = node.Stage ?? "";
                    ranSoFar.Add(stageKey);

                    var stepStart = diagnostics.Stages.Count;
                    var found = await RunStageAsync(stageKey, ranSoFar, skipWhenSettled: false, nodeId: node.Id);

                    // Every trail entry this box wrote is labelled with it.
                    for (var i = stepStart; i < diagnostics.Stages.Count; i++)
                        diagnostics.Stages[i].Node = node.Id;

                    diagnostics.FlowPath.Add(TraceNameOf(stageKey) + ": " + (found ? "yes" : "no"));

                    currentId = found ? node.OnYes : node.OnNo;

                    if (string.IsNullOrEmpty(currentId))
                        diagnostics.FlowPath.Add("end: exit not connected, used the best address so far");
                }
            }

            // ------------------------------------------------------- the answer
            // The "No email found" ending discards whatever the path picked up
            // on the way - an address verification turned down, say - and
            // charges nothing.
            var discarded = endedWithNoEmail ? context.Best : null;
            var winner = endedWithNoEmail ? null : context.Best;

            // Nothing found at all. The verification stage may still have had
            // something to say — about the address already on the contact — and
            // saying it is the only value this run produced, so it goes in the
            // status rather than onto the floor.
            if (winner == null)
            {
                await ForgetRejectedCacheEntryAsync(request, context.RejectedEmail, diagnostics);

                var verifiedOnFile =
                    context.Verification is { Checked: true, AddressFrom: "contact" };

                // Verification ran with nothing to look at: no stage found an
                // address and the contact had none. Worth saying plainly,
                // because unlike "we looked and found nothing" it is a preset
                // the user can change.
                var nothingToVerify =
                    context.Verification is { Checked: false, Address: null };

                var failureStatus =
                    discarded != null
                        ? "This preset's flow ended at \"No email found\", so " + discarded.Email +
                          " was not used" +
                          (context.Verification is { Checked: true } discardedVerdict &&
                           SameAddress(discardedVerdict.Address, discarded.Email)
                              ? ": " + discardedVerdict.Summary
                              : ".") +
                          " No credit was deducted."
                    : verifiedOnFile
                        ? "No new address was found. The address already on this contact was " +
                          "checked — " + context.Verification!.Summary + " No credit was deducted."
                    : nothingToVerify
                        // The summary is already a whole explanation of both
                        // halves - nothing found, and nothing to check - so it
                        // stands on its own rather than being bolted onto the
                        // general sentence.
                        ? context.Verification!.Summary + " No credit was deducted."
                        : "No email address was found by any of the stages this preset runs. " +
                          "No credit was deducted.";

                return Finish(
                    UnlockEmailResult.Failed(request.ContactID, failureStatus),
                    "none",
                    discarded != null
                        ? "The flow reached its No email found ending, so the address it held was dropped."
                    : verifiedOnFile
                        ? "No stage produced an address, so verification fell back to the one on file."
                        : "Every stage this preset runs was asked and none had an address.");
            }

            // How sure the winning stage is of its own answer, on the 0-100
            // scale every stage uses. Reported to the caller rather than acted
            // on: an address the search is only half sure of is still worth
            // showing, as long as the person deciding what to do with it is
            // told as much.
            if (winner.Confidence < context.Threshold)
            {
                Stage("confidence", "miss",
                    "The best address found was " + winner.Email + " at " + winner.Confidence +
                    "%, below the " + context.Threshold + "% mark, so it is returned with its " +
                    "confidence shown rather than presented as confirmed.",
                    0);
            }

            var repeatedRejected = SameAddress(winner.Email, context.RejectedEmail);

            if (repeatedRejected &&
                context.Ai != null &&
                winner.StageKey == EmailEnrichmentStages.OnlineSources)
            {
                context.Ai.ChoiceReason +=
                    " This is the same address the cache held; the fresh lookup found nothing else.";
            }

            if (diagnostics.Hunter is { } hunterTrace)
            {
                hunterTrace.Preferred = winner.StageKey == EmailEnrichmentStages.HigherSources;
                hunterTrace.ComparisonReason = DescribeComparison(context, winner);
            }

            var completed = await CompleteUnlockAsync(request, winner.Email);

            if (!completed)
            {
                var noCredit = UnlockEmailResult.NoCredit(
                    request.ContactID,
                    "Email was found, but unlock could not complete because credit was unavailable.");

                noCredit.Confidence = ReportedConfidence(winner);
                noCredit.ConfidenceThreshold = context.Threshold;

                return Finish(noCredit, winner.TraceName,
                    "An address was found but the credit could not be deducted.");
            }

            await LearnFromWinnerAsync(context, winner, cancellationToken);

            var status = DescribeSuccess(winner, repeatedRejected);

            // The verdict rides on the status because that is what a bulk run
            // stores as the contact's comment and what the extension shows. An
            // address this stage called undeliverable is still returned: the run
            // paid to find it, and whether to keep it is the user's call rather
            // than this method's.
            //
            // Only when the verdict was about this address. With the stages
            // reorderable, verification can run in the middle of a pipeline on
            // a candidate a later stage then beats, and quoting that verdict
            // against the winner would describe the wrong address.
            if (context.Verification is { Checked: true } verdict &&
                SameAddress(verdict.Address, winner.Email))
            {
                status += " " + verdict.Summary;
            }

            var result = UnlockEmailResult.Succeeded(
                request.ContactID,
                winner.Email,
                status,
                winner.TraceName);

            result.Confidence = ReportedConfidence(winner);
            result.ConfidenceThreshold = context.Threshold;

            // Only a cache answer is worth retrying: every other stage has
            // already been asked everything it knows.
            result.CanRetryFromOtherSources =
                winner.StageKey == EmailEnrichmentStages.RecentlyFound;

            return Finish(result, winner.TraceName, DescribeMode(context, winner));
        }

        /// <summary>
        /// The confidence to report to the caller: null from a stage that does
        /// not score itself, because that is what the field has always meant
        /// and the extension renders null as "no score to show".
        ///
        /// A verdict from the verification stage counts as a score, whichever
        /// stage found the address — it is an answer from a mail server rather
        /// than this file's reading of "verified".
        /// </summary>
        private static int? ReportedConfidence(EmailCandidate winner) =>
            winner.SelfScored || winner.Verified ? winner.Confidence : null;

        /// <summary>Which stage won, and how, for the trace's one-line summary.</summary>
        private static string DescribeMode(EmailSearchContext context, EmailCandidate winner)
        {
            var others = context.Candidates.Count - 1;

            var how = winner.Verified
                ? "verification put it at " + winner.Confidence + "%"
                : "it scored " + winner.Confidence + "%";

            return others <= 0
                ? "The " + winner.TraceName + " stage was the only one to produce an address, and " + how + "."
                : "The " + winner.TraceName + " stage's address won against " + others +
                  " other candidate(s): " + how + ".";
        }

        /// <summary>
        /// Hunter's section of the trace says how it fared against the model.
        /// Kept because the extension's trace panel reads it, and restated here
        /// in terms of the candidate list rather than the two local variables it
        /// used to be computed from.
        /// </summary>
        private static string DescribeComparison(EmailSearchContext context, EmailCandidate winner)
        {
            var hunter = context.Candidates
                .FirstOrDefault(candidate => candidate.StageKey == EmailEnrichmentStages.HigherSources);

            var model = context.Candidates
                .FirstOrDefault(candidate => candidate.StageKey == EmailEnrichmentStages.OnlineSources);

            if (hunter == null && model == null)
                return "Neither stage produced an address.";

            if (hunter == null)
                return "Hunter had nothing to compare, so the model's answer stands.";

            if (model == null)
                return "The model had no candidate, so Hunter's answer is the only one.";

            return winner.StageKey == EmailEnrichmentStages.HigherSources
                ? "Hunter scored " + hunter.Confidence + " against the model's " +
                  model.Confidence + ", so Hunter's address was used."
                : "The model's " + model.Confidence + " was not beaten by Hunter's " +
                  hunter.Confidence + ", so the model's address was used.";
        }

        /// <summary>
        /// The sentence the caller shows the user.
        ///
        /// Built from the stage's own name, never from the supplier behind it.
        /// This string ends up in a contact's comments column, where "Email
        /// found by AI fallback" and "Email found by Hunter" told a customer
        /// which company we had bought the answer from and nothing about the
        /// answer. A new stage gets the general wording for free.
        /// </summary>
        private static string DescribeSuccess(EmailCandidate winner, bool repeatedRejected)
        {
            if (repeatedRejected)
            {
                return "The fresh search returned the same address that was already on file, " +
                       "and one credit was deducted.";
            }

            var stage = EmailEnrichmentStages.SentenceNameOf(winner.StageKey);

            return winner.StageKey switch
            {
                // Two stages get their own wording because what they did is not
                // "found it here": one reused an address an earlier search had
                // already paid for, and one returned an address it had verified
                // itself.
                EmailEnrichmentStages.RecentlyFound =>
                    "Email reused from a search for this person in the last 30 days, " +
                    "and one credit deducted.",

                EmailEnrichmentStages.PrimarySources =>
                    "Verified email found in primary sources and one credit deducted.",

                EmailEnrichmentStages.KnownPattern =>
                    "Email built from the format already confirmed at this company, " +
                    "and one credit deducted.",

                _ =>
                    "Email found in " + stage +
                    ", unlock history saved and one credit deducted."
            };
        }

        // -------------------------------------------------------------- stages

        /// <summary>
        /// The 30-day unlock cache: an address already found for this LinkedIn
        /// URL, reused rather than paid for again.
        ///
        /// Offered at 100% so nothing behind it is asked, which is what the old
        /// chain achieved by returning on the spot. A forced refresh reads the
        /// cache but refuses to serve it, and what it was holding becomes the
        /// address every later stage is told not to repeat.
        /// </summary>
        private async Task RunRecentlyFoundStageAsync(
            EmailSearchContext context,
            Action<string, string, string, long> stage)
        {
            var request = context.Request;
            var timer = System.Diagnostics.Stopwatch.StartNew();

            var cachedEmail = await _extensionRepository
                .GetProspeoUnlockedEmailAsync(request.LinkedInUrl);

            timer.Stop();

            if (request.ForceRefresh)
            {
                // The caller ticked "look it up again from other sources", so
                // the cached address is read but never served - the stages
                // behind it answer instead, and whatever they return overwrites
                // the cache row.
                context.RejectedEmail = string.IsNullOrWhiteSpace(cachedEmail)
                    ? null
                    : cachedEmail.Trim();

                stage("cache", "skipped",
                    context.RejectedEmail == null
                        ? "A fresh lookup was requested; the cache held nothing for this URL anyway."
                        : "A fresh lookup was requested, so the cached address '" +
                          context.RejectedEmail + "' was not served.",
                    timer.ElapsedMilliseconds);

                return;
            }

            if (string.IsNullOrWhiteSpace(cachedEmail))
            {
                stage("cache", "miss",
                    "No unlock for this LinkedIn URL in the last 30 days.",
                    timer.ElapsedMilliseconds);

                return;
            }

            stage("cache", "hit",
                "This LinkedIn URL was unlocked in the last 30 days; no external call was made.",
                timer.ElapsedMilliseconds);

            // 98 rather than null: the cache does not score itself, and the one
            // scale every stage reports on has no room for "did not say". The
            // figure is the same 98 the validation row has always stored for a
            // stage that answers yes or no, so nothing downstream sees a
            // different number than it used to; selfScored false is what keeps
            // it out of the result's own Confidence.
            context.Offer(
                cachedEmail, 98, EmailEnrichmentStages.RecentlyFound, "cache", selfScored: false);
        }

        /// <summary>
        /// Prospeo, the paid verified-address source. The call itself lives in
        /// IProspeoEmailService, shared with the extension; the trace and the
        /// candidate are this stage's business.
        /// </summary>
        private async Task RunPrimarySourcesStageAsync(
            EmailSearchContext context,
            Action<string, string, string, long> stage,
            CancellationToken cancellationToken)
        {
            var lookup = await _prospeoService.FindEmailAsync(
                context.Request.LinkedInUrl,
                cancellationToken);

            context.Diagnostics.Prospeo = new UnlockProspeoDiagnostics
            {
                ApiKeyConfigured = lookup.ApiKeyConfigured,
                Endpoint = lookup.Endpoint,
                RequestBody = lookup.RequestBody ?? "",
                HttpStatus = lookup.HttpStatus,
                RawResponse = lookup.RawResponse,
                Revealed = lookup.Revealed,
                EmailStatus = lookup.EmailStatus,
                RejectedBecause = lookup.RejectedBecause
            };

            if (!lookup.Found)
            {
                // "Never asked", "asked and it errored" and "asked and it had
                // nothing" are three different things to whoever reads the
                // trace, so they stay three different stage outcomes. Prospeo
                // answers "nobody matched" with a 400, so a 400 alone is a miss:
                // only an account problem or a request that never got an
                // answer is an error.
                var outcome =
                    !lookup.ApiKeyConfigured ? "skipped"
                    : lookup.HealthIssue != null ? "error"
                    : string.IsNullOrEmpty(lookup.RequestBody) ? "skipped"
                    : lookup.HttpStatus is null or >= 500 ? "error"
                    : "miss";

                stage("prospeo", outcome,
                    lookup.RejectedBecause ?? "Prospeo returned no usable address.",
                    lookup.ElapsedMs);

                MarkHealth(context, lookup.HealthIssue, "Prospeo");

                return;
            }

            stage("prospeo", "hit", "Prospeo returned a verified address.", lookup.ElapsedMs);

            // only_verified_email is set on every Prospeo request, so there is
            // no middle confidence to interpret: it either verified the address
            // or returned nothing. Offered at the same 98 as the cache, and for
            // the same reason.
            context.Offer(
                lookup.Email, 98, EmailEnrichmentStages.PrimarySources, "prospeo", selfScored: false);
        }

        /// <summary>
        /// The AI web search. Also the only stage that learns anything about the
        /// employer, which is why it writes to the shared company details even
        /// on the runs where it finds no address.
        /// </summary>
        private async Task RunOnlineSourcesStageAsync(
            EmailSearchContext context,
            Action<string, string, string, long> stage,
            CancellationToken cancellationToken)
        {
            var request = context.Request;

            var aiRequest = new FindEmailAiRequestDto
            {
                ClientId = request.ClientID,
                FullName = request.Name,
                JobTitle = request.JobTitle,
                Company = request.CompanyName,
                Location = request.Location,
                ProfileUrl = request.LinkedInUrl,
                CompanyUrl = request.CompanyUrl ?? request.Domain
            };

            var timer = System.Diagnostics.Stopwatch.StartNew();

            // Zero prevents the model service from deducting. Completion
            // elsewhere atomically deducts once, and only after a usable email
            // has actually been returned.
            var aiSearch = await FindEmailWithAiCoreAsync(aiRequest, 0);

            timer.Stop();

            context.AiSearch = aiSearch;

            // Contact data rather than a trace, so it survives onto results that
            // found no address: a search that found nobody's email still learned
            // who the person works for, and that is worth saving.
            if (aiSearch.Company != null)
            {
                context.Company ??= new UnlockCompanyDetails();
                context.Company.Website ??= aiSearch.Company.Website;
                context.Company.Industry ??= aiSearch.Company.Industry;
                context.Company.Size ??= aiSearch.Company.Size;
            }

            var ai = new UnlockAiDiagnostics
            {
                Provider = ProviderLabel(aiSearch.ModelName),
                Model = aiSearch.ModelName ?? "",
                Prompt = aiSearch.FinalPrompt ?? "",
                Raw = aiSearch.SearchResult?.Content ?? "",
                Results = ToJsonNode(aiSearch.Results),

                // Its own instance, not the shared one: that one can pick up a
                // website from Hunter, and this section reports what the model
                // itself said.
                Company = aiSearch.Company == null ? null : new UnlockCompanyDetails
                {
                    Website = aiSearch.Company.Website,
                    Industry = aiSearch.Company.Industry,
                    Size = aiSearch.Company.Size
                },
                IsSuccess = aiSearch.SearchResult?.IsSuccess ?? false,
                Usage = aiSearch.SearchResult == null ? null : new UnlockAiUsage
                {
                    PromptTokens = aiSearch.SearchResult.PromptTokens,
                    CompletionTokens = aiSearch.SearchResult.CompletionTokens,
                    SearchTokens = aiSearch.SearchResult.SearchTokens,
                    TotalTokens = aiSearch.SearchResult.TotalTokens,
                    CurrentCost = aiSearch.SearchResult.CurrentCost,
                    CachedTokens = aiSearch.SearchResult.CachedTokens,
                    WebSearchCalls = aiSearch.SearchResult.WebSearchCalls
                }
            };

            context.Diagnostics.Ai = ai;
            context.Ai = ai;

            if (!aiSearch.SearchResult.IsSuccess)
            {
                // The model failing is not the end of the road: the stages
                // behind it are still worth asking, so this records the failure
                // and the loop carries on.
                ai.ChoiceReason = "The model call itself failed.";

                stage("ai", "error",
                    "The " + ai.Provider + " call failed (" + ai.Model + ").",
                    timer.ElapsedMilliseconds);

                // The model call failing outright is the provider account or
                // service, not the contact: worth the same "check health".
                MarkHealth(context, StageHealthIssues.Unavailable,
                    string.IsNullOrWhiteSpace(ai.Provider) ? "AI model" : ai.Provider + " " + ai.Model);

                return;
            }

            await LearnFromAiPatternBlockAsync(context, aiSearch, cancellationToken);

            // On a forced refresh the cached address is the one the caller is
            // telling us is wrong, so it sorts last - it is still kept, because
            // a wrong-looking address beats returning nothing at all. After that
            // a direct address beats a guessed pattern, then the model's own
            // confidence decides, and ties keep the order the model returned.
            var ranked = aiSearch.Results
                .OfType<JObject>()
                .Select((item, index) => new
                {
                    Email = item["email"]?.Value<string>()?.Trim(),
                    Type = item["type"]?.Value<string>() ?? "",
                    Confidence = item["confidence"]?.Value<int>() ?? 0,
                    Index = index
                })
                .Where(item => !string.IsNullOrWhiteSpace(item.Email) &&
                    System.Net.Mail.MailAddress.TryCreate(item.Email, out _))
                .OrderBy(item => SameAddress(item.Email, context.RejectedEmail))
                .ThenByDescending(item =>
                    string.Equals(item.Type, "direct", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(item => item.Confidence)
                .ThenBy(item => item.Index)
                .ToList();

            var chosen = ranked.FirstOrDefault();

            if (chosen == null || string.IsNullOrWhiteSpace(chosen.Email))
            {
                ai.ChoiceReason = aiSearch.Results.Count == 0
                    ? "The model returned no candidates."
                    : "The model returned " + aiSearch.Results.Count +
                        " candidate(s), none of them a valid address.";

                stage("ai", "miss", ai.ChoiceReason, timer.ElapsedMilliseconds);

                return;
            }

            ai.ChosenEmail = chosen.Email;
            ai.ChoiceReason = "Picked from " + ranked.Count +
                " valid candidate(s): type '" + chosen.Type +
                "', confidence " + chosen.Confidence + ".";

            stage("ai", "hit", ai.ChoiceReason, timer.ElapsedMilliseconds);

            context.Offer(
                chosen.Email, chosen.Confidence, EmailEnrichmentStages.OnlineSources, "ai",
                selfScored: true);
        }

        /// <summary>
        /// Hunter.io. It used to be reachable only from inside the AI stage and
        /// read that stage's website and best guess off its local variables; now
        /// it reads the same two facts out of the shared context, which is what
        /// lets a preset run it first.
        ///
        /// Run first it has no AI website to work from and falls back to the
        /// request's own domain — which is exactly what it does today on a
        /// search where the model reported no website.
        /// </summary>
        private async Task RunHigherSourcesStageAsync(
            EmailSearchContext context,
            Action<string, string, string, long> stage)
        {
            var request = context.Request;
            var best = context.Best;

            var triggerReason = best == null
                ? "No stage in front of this one produced a usable address."
                : "The best address so far was only " + best.Confidence + "% confident, below the " +
                  context.Threshold + "% threshold.";

            var lookup = await _hunterService.FindEmailAsync(new HunterLookupRequest
            {
                FullName = request.Name,

                // Whichever stage researched this person is the one to trust on
                // the website. What the extension scraped comes last: on a
                // profile with no website on the page it is the company's
                // LinkedIn URL, and Hunter cannot find anybody at linkedin.com.
                AiWebsite = context.Company?.Website,

                // A low-confidence guess is still usually right about the
                // employer, so its domain stands in when nothing reported a
                // website.
                EmailHint = best?.Email,
                Domain = request.Domain,
                CompanyUrl = request.CompanyUrl,
                Company = request.CompanyName
            });

            var hunterDiagnostics = new UnlockHunterDiagnostics
            {
                ApiKeyConfigured = lookup.ApiKeyConfigured,
                Endpoint = lookup.Endpoint,
                RequestUrl = lookup.RequestUrl,
                HttpStatus = lookup.HttpStatus,
                RawResponse = lookup.RawResponse,
                TriggeredAtConfidence = best?.Confidence ?? 0,
                ConfidenceThreshold = context.Threshold,
                TriggerReason = triggerReason,
                Email = lookup.Email,
                Score = lookup.Score,
                VerificationStatus = lookup.VerificationStatus,
                Domain = lookup.Domain,
                DomainSource = lookup.DomainSource,
                Position = lookup.Position,
                SourceCount = lookup.SourceCount,
                RejectedBecause = lookup.RejectedBecause
            };

            context.Diagnostics.Hunter = hunterDiagnostics;

            // Hunter is asked about a domain, so a lookup that got that far
            // knows the company website even when nothing else reported one.
            // Only ever fills a gap - a homepage from the model is a better
            // answer than a bare mail domain.
            if (!string.IsNullOrWhiteSpace(lookup.Domain) &&
                string.IsNullOrWhiteSpace(context.Company?.Website))
            {
                context.Company ??= new UnlockCompanyDetails();
                context.Company.Website = lookup.Domain;
            }

            // "skipped" is for the stage never reaching Hunter at all - no key,
            // or nothing to search with. Once a request went out, an answer
            // without an address is a miss and a bad response is an error. An
            // address Hunter scores below the threshold is a miss too: it is
            // kept as a candidate but cannot settle the search on its own.
            var outcome =
                lookup.Found && lookup.Score >= context.Threshold ? "hit"
                : lookup.Found ? "miss"
                : !lookup.ApiKeyConfigured ? "skipped"
                : lookup.HealthIssue != null ? "error"
                : string.IsNullOrEmpty(lookup.RequestUrl) ? "skipped"
                : lookup.HttpStatus is >= 200 and < 300 ? "miss"
                : "error";

            stage("hunter", outcome,
                triggerReason + " " +
                (!lookup.Found
                    ? lookup.RejectedBecause ?? "Hunter returned nothing usable."
                    : lookup.Score >= context.Threshold
                        ? "Hunter returned " + lookup.Email + " with a score of " + lookup.Score + "."
                        : "Hunter returned " + lookup.Email + " but scored it " + lookup.Score +
                          "%, below the " + context.Threshold +
                          "% threshold, so it cannot settle the search on its own."),
                lookup.ElapsedMs);

            MarkHealth(context, lookup.HealthIssue, "Hunter");

            if (lookup.Found)
            {
                context.Offer(
                    lookup.Email, lookup.Score, EmailEnrichmentStages.HigherSources, "hunter",
                    selfScored: true);
            }
        }

        /// <summary>
        /// ZeroBounce: is the address real and deliverable?
        ///
        /// The one stage that produces no address. It judges the best address
        /// the stages in front of it found and restates that candidate's
        /// confidence as the verdict — a model that was 70% sure of an address
        /// ZeroBounce says does not exist was not 70% right.
        ///
        /// Placed first in a preset it has nothing found to judge, so it falls
        /// back to the address already on the contact. With neither it has
        /// nothing to do and says so, naming the preset as the thing to change:
        /// that is a pipeline that needs a search stage in front of it, not a
        /// run that should fail.
        /// </summary>
        private async Task RunEmailVerificationStageAsync(
            EmailSearchContext context,
            List<string> stages,
            Action<string, string, string, long> stage,
            CancellationToken cancellationToken)
        {
            // In a flow the box checks what its own path just found; in a list
            // it checks the best answer so far, as it always has.
            var candidate = context.FlowMode ? context.LatestUnverified : context.Best;
            var onFile = context.Request.Email?.Trim();

            var subject = candidate?.Email
                ?? (string.IsNullOrWhiteSpace(onFile) ? null : onFile);

            var subjectFrom = candidate?.StageKey ?? "contact";

            if (subject == null)
            {
                // Said in terms of the preset, because the preset is what has to
                // change: a verifier with no finder in front of it, on a contact
                // with no address, is a pipeline that cannot do anything, and
                // the user is the only one who can fix it.
                var detail = EmailEnrichmentStages.HasFinderBefore(
                        stages, EmailEnrichmentStages.EmailVerification)
                    ? "Nothing in front of this stage found an address and this contact has none on " +
                      "file, so there was nothing to verify."
                    : "Email verification needs an address: it runs first in this preset and this " +
                      "contact has none on file. Move a search stage in front of it, or run it on " +
                      "contacts that already have an address.";

                stage("zerobounce", "error", detail, 0);

                context.Diagnostics.ZeroBounce = new UnlockZeroBounceDiagnostics
                {
                    ApiKeyConfigured = _zeroBounceService.IsConfigured,
                    RejectedBecause = detail
                };

                // Recorded on the result, not only in the trace. This is the
                // one failing stage the user can actually fix, and the trace is
                // admin-only — leaving it there would mean a run that could
                // never do anything reported nothing but "no email found".
                context.Verification = new UnlockVerificationDetails
                {
                    Checked = false,
                    Verdict = "not_checked",
                    Summary = detail
                };

                return;
            }

            if (!_zeroBounceService.IsConfigured)
            {
                stage("zerobounce", "skipped",
                    "No ZeroBounce API key is configured, so " + subject + " was not verified.", 0);

                context.Diagnostics.ZeroBounce = new UnlockZeroBounceDiagnostics
                {
                    ApiKeyConfigured = false,
                    Address = subject,
                    AddressFrom = subjectFrom,
                    RejectedBecause = "No ZeroBounce:ApiKey is configured."
                };

                return;
            }

            var lookup = await _zeroBounceService.VerifyAsync(
                subject, signupIp: null, cancellationToken: cancellationToken);

            var verdict = lookup.Verdict switch
            {
                EmailVerificationVerdict.Deliverable => "deliverable",
                EmailVerificationVerdict.Risky => "risky",
                EmailVerificationVerdict.Undeliverable => "undeliverable",
                EmailVerificationVerdict.Unknown => "unknown",
                _ => "not_checked"
            };

            context.Diagnostics.ZeroBounce = new UnlockZeroBounceDiagnostics
            {
                ApiKeyConfigured = true,
                Endpoint = lookup.Endpoint,
                RequestUrl = lookup.RequestUrl,
                HttpStatus = lookup.HttpStatus,
                RawResponse = lookup.RawResponse,
                Address = subject,
                AddressFrom = subjectFrom,
                Status = lookup.Status,
                SubStatus = lookup.SubStatus,
                Verdict = verdict,
                Confidence = lookup.Confidence,
                RejectedBecause = lookup.RejectedBecause
            };

            context.Verification = new UnlockVerificationDetails
            {
                Address = subject,
                AddressFrom = subjectFrom,
                Checked = lookup.Answered,
                Verdict = verdict,
                Status = lookup.Status,
                SubStatus = lookup.SubStatus,
                Confidence = lookup.Confidence,
                FreeEmail = lookup.FreeEmail,
                CatchAllDomain = lookup.CatchAllDomain,
                MxFound = lookup.MxFound,
                DidYouMean = lookup.DidYouMean,
                Domain = lookup.Domain,
                DomainAgeDays = lookup.DomainAgeDays,
                SmtpProvider = lookup.SmtpProvider,
                Summary = lookup.Explain()
            };

            // A verdict is a hit when the address is deliverable, a miss when it
            // answered and the answer was anything else, and an error only when
            // it could not answer at all. A bulk run counts its figures off
            // these, so "we checked and it is bad" has to read as a check that
            // happened.
            // A 200 can still be a refusal (bad key, no credits): that is an
            // account error, never "not deliverable".
            var outcome =
                lookup.HealthIssue != null ? "error"
                : !lookup.Answered
                    ? (lookup.ApiKeyConfigured && lookup.HttpStatus is >= 200 and < 300 ? "miss" : "error")
                : lookup.Verdict == EmailVerificationVerdict.Deliverable ? "hit"
                : "miss";

            stage("zerobounce", outcome,
                subjectFrom == "contact"
                    ? "Verified the address already on this contact. " + lookup.Explain()
                    : "Verified the address the " +
                      EmailEnrichmentStages.SentenceNameOf(candidate!.StageKey) +
                      " stage found. " + lookup.Explain(),
                lookup.ElapsedMs);

            // Kept on the step so a bulk run can say why addresses were "not
            // deliverable": a catch-all domain and a mailbox that does not
            // exist are very different answers.
            context.Diagnostics.Stages[^1].Verdict = verdict;

            if (!lookup.Answered && lookup.HealthIssue == null && !string.IsNullOrWhiteSpace(lookup.RejectedBecause))
                context.Diagnostics.Stages[^1].Detail += " " + lookup.RejectedBecause;

            if (lookup.HealthIssue != null)
            {
                // ZeroBounce never looked at the address, so there is no
                // verdict to apply and nothing to learn from.
                MarkHealth(context, lookup.HealthIssue, "ZeroBounce");
                return;
            }

            // The verdict is now the candidate's confidence. ZeroBounce has
            // actually asked the mail server; the stage that found the address
            // was reading a web page.
            if (candidate != null && lookup.Confidence is { } score)
            {
                candidate.Confidence = score;
                candidate.Verified = true;
            }

            await LearnFromVerdictAsync(context, subject, lookup, cancellationToken);
        }

        /// <summary>
        /// Tags the step just recorded as a supplier account problem, so it is
        /// reported as "check health of this stage" and not as a miss.
        /// </summary>
        private static void MarkHealth(EmailSearchContext context, string? issue, string tool)
        {
            if (issue == null || context.Diagnostics.Stages.Count == 0)
                return;

            var step = context.Diagnostics.Stages[^1];
            step.Health = issue;
            step.Tool = tool;
            step.Detail = (step.Detail + " Account problem: " + StageHealthIssues.Describe(issue) + ".").Trim();
        }

        // ------------------------------------------------------ known pattern

        /// <summary>What the pattern stage is told about this person and their employer.</summary>
        private static EmailPatternLookup PatternLookupFor(EmailSearchContext context)
        {
            var request = context.Request;

            return new EmailPatternLookup
            {
                FirstName = request.FirstName,
                LastName = request.LastName,
                FullName = request.Name,
                CompanyName = request.CompanyName,
                CompanyLinkedInUrl = request.CompanyLinkedInUrl,
                Domain = request.Domain,
                CompanyUrl = request.CompanyUrl,

                // Whatever an earlier stage learned about the website; empty
                // when this stage runs first, which is where it is meant to.
                AiWebsite = context.Company?.Website,
                ContactEmail = request.Email,
                Location = request.Location,
                RejectedEmail = context.RejectedEmail
            };
        }

        /// <summary>
        /// The known email pattern: the address built from the format already
        /// confirmed at this person's company, at no cost.
        ///
        /// It is offered below the settle threshold on purpose, whatever the
        /// evidence says. Verification is a separate stage, and the preset's
        /// order is what makes a guess safe: with email verification straight
        /// after this stage, a mailbox the verifier confirms becomes a 98% answer
        /// and every paid stage behind it is skipped; one it rejects drops away
        /// and the paid stages run as before. Without a verifier after it, the
        /// guess can never stop a paid lookup — at most it is what the contact
        /// gets when every paid stage finds nothing.
        /// </summary>
        private async Task RunKnownPatternStageAsync(
            EmailSearchContext context,
            Action<string, string, string, long> stage,
            CancellationToken cancellationToken)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            EmailPatternResolution resolution;

            try
            {
                resolution = await _patterns.ResolveAsync(PatternLookupFor(context), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A pattern lookup is a free shortcut; failing it must never
                // cost the contact the paid stages behind it.
                stage("pattern", "error", "The pattern lookup failed: " + ex.Message, timer.ElapsedMilliseconds);
                return;
            }

            timer.Stop();
            context.Diagnostics.Pattern = resolution;

            if (!resolution.HasAnswer)
            {
                stage("pattern", "miss", resolution.Reason, timer.ElapsedMilliseconds);
                return;
            }

            stage("pattern", "hit",
                "Built " + resolution.Email + " from the format " + resolution.Template + " at " +
                resolution.Domain + " (" + resolution.Tier + " evidence). " + resolution.Reason +
                " Offered at " + resolution.Confidence + "%, below the " + context.Threshold +
                "% threshold, so only a verification after this stage can make it the answer.",
                timer.ElapsedMilliseconds);

            context.Offer(
                resolution.Email, resolution.Confidence, EmailEnrichmentStages.KnownPattern, "pattern",
                selfScored: true);
        }

        /// <summary>
        /// Teaches the pattern tables what this run proved, once its answer has
        /// been paid for.
        ///
        /// A verified-deliverable address is evidence whichever stage found it.
        /// An unverified one counts at the weight of the stage that found it —
        /// Prospeo only returns verified addresses, Hunter brings its own score,
        /// the AI's pick is a researched guess. A pattern stage answer that was
        /// not verified teaches nothing: learning from our own guesses is how
        /// one lucky guess would turn into several confirmations. The 30-day
        /// cache teaches nothing new either; it was learned when first found.
        ///
        /// Every answer, whatever its source, is also queued to be judged later
        /// by what happens when the client mails it.
        /// </summary>
        private async Task LearnFromWinnerAsync(
            EmailSearchContext context,
            EmailCandidate winner,
            CancellationToken cancellationToken)
        {
            if (winner.StageKey == EmailEnrichmentStages.RecentlyFound)
                return;

            var request = context.Request;

            var verifiedDeliverable =
                winner.Verified &&
                context.Verification is { Checked: true, Verdict: "deliverable" } verdict &&
                SameAddress(verdict.Address, winner.Email);

            string? source = null;
            byte? weight = null;

            switch (winner.StageKey)
            {
                case EmailEnrichmentStages.PrimarySources:
                    source = EmailPatternSources.Prospeo;
                    break;

                case EmailEnrichmentStages.HigherSources when !winner.Verified && winner.Confidence >= context.Threshold:
                    source = EmailPatternSources.Hunter;
                    weight = (byte)Math.Clamp(winner.Confidence, 0, 100);
                    break;

                case EmailEnrichmentStages.OnlineSources when !winner.Verified:
                    source = EmailPatternSources.AiExample;
                    break;
            }

            if (verifiedDeliverable && source != EmailPatternSources.Prospeo)
            {
                source = EmailPatternSources.ZeroBounce;
                weight = null;
            }

            if (source != null)
            {
                await _patterns.LearnAsync(new EmailPatternEvidence
                {
                    Email = winner.Email,
                    FirstName = request.FirstName,
                    LastName = request.LastName,
                    FullName = request.Name,
                    Location = request.Location,
                    CompanyName = request.CompanyName,
                    CompanyLinkedInUrl = request.CompanyLinkedInUrl,
                    Website = context.Company?.Website ?? request.CompanyUrl,
                    Source = source,
                    Weight = weight
                }, cancellationToken);
            }

            await _patterns.AddPendingAsync(
                request.ClientID, request.ContactID, winner.Email, winner.TraceName, request.Location,
                cancellationToken);
        }

        /// <summary>
        /// What a verification taught us beyond the address itself: whether the
        /// domain accepts everything (which decides how much a delivery there
        /// is worth), who hosts its mail, and — when the mailbox does not exist
        /// — that this address is wrong and must never be built again.
        /// </summary>
        private async Task LearnFromVerdictAsync(
            EmailSearchContext context,
            string subject,
            ZeroBounceLookupResult lookup,
            CancellationToken cancellationToken)
        {
            if (!lookup.Answered)
                return;

            var status = (lookup.Status ?? "").Trim().ToLowerInvariant();

            var catchAll = lookup.CatchAllDomain ??
                (status is "catch-all" or "catchall" ? true
                 : status == "valid" ? false
                 : (bool?)null);

            await _patterns.NoteDomainFactsAsync(subject, catchAll, lookup.SmtpProvider, cancellationToken);

            var mailboxMissing =
                status == "invalid" &&
                string.Equals(lookup.SubStatus?.Trim(), "mailbox_not_found", StringComparison.OrdinalIgnoreCase);

            if (!mailboxMissing)
                return;

            var request = context.Request;

            await _patterns.LearnAsync(new EmailPatternEvidence
            {
                Email = subject,
                FirstName = request.FirstName,
                LastName = request.LastName,
                FullName = request.Name,
                Location = request.Location,
                CompanyName = request.CompanyName,
                CompanyLinkedInUrl = request.CompanyLinkedInUrl,
                Website = context.Company?.Website ?? request.CompanyUrl,
                Source = EmailPatternSources.ZeroBounce,
                Weight = EmailPatternSources.ZeroBounceInvalid,
                Confirmed = false,
                Reason = "The verifier found no such mailbox."
            }, cancellationToken);
        }

        /// <summary>
        /// The "email_pattern" block the email research prompt asks for:
        /// <code>
        /// "email_pattern": {
        ///   "mail_domain": "acme.in",
        ///   "pattern": "{first}.{last}",
        ///   "examples": [ { "name": "Rahul Mehta", "email": "rahul.mehta@acme.in", "source_url": "..." } ],
        ///   "confidence": 70
        /// }
        /// </code>
        ///
        /// A model asked for a format will happily invent one, so the block is
        /// read sceptically. The examples are the useful part: each is a real
        /// person's address the model says it saw, and our own Detect reads its
        /// format from the name — the model's opinion of the format plays no
        /// part. The bare claim is only stored when an example or the address
        /// it found for this contact actually follows it, and even then at a
        /// weight that can reorder the formats tried but never make one trusted.
        /// </summary>
        private async Task LearnFromAiPatternBlockAsync(
            EmailSearchContext context,
            AiEmailSearchOutcome aiSearch,
            CancellationToken cancellationToken)
        {
            try
            {
                if (ExtractJsonObject(aiSearch.SearchResult?.Content ?? "")?["email_pattern"] is not JObject block)
                    return;

                var request = context.Request;
                var claimed = EmailPatternTemplates.NormaliseTemplate(Text(block["pattern"]));
                var mailDomain = DomainNames.NormaliseDomain(Text(block["mail_domain"]) ?? Text(block["domain"]));
                var agreed = false;

                if (block["examples"] is JArray examples)
                {
                    foreach (var example in examples.OfType<JObject>().Take(10))
                    {
                        var email = Text(example["email"]);
                        var exampleName = Text(example["name"]);

                        if (email == null || exampleName == null || !System.Net.Mail.MailAddress.TryCreate(email, out _))
                            continue;

                        var person = PersonNameNormaliser.Parse(null, null, exampleName);

                        if (person == null)
                            continue;

                        var detected = EmailPatternTemplates.Detect(person, DomainNames.LocalPartOf(email));

                        if (detected.Count == 0)
                            continue;

                        if (claimed != null && detected.Contains(claimed))
                            agreed = true;

                        await _patterns.LearnAsync(new EmailPatternEvidence
                        {
                            Email = email,
                            FullName = exampleName,
                            CompanyName = request.CompanyName,
                            CompanyLinkedInUrl = request.CompanyLinkedInUrl,
                            Website = aiSearch.Company?.Website ?? request.CompanyUrl,
                            Source = EmailPatternSources.AiExample
                        }, cancellationToken);
                    }
                }

                if (!agreed && claimed != null)
                {
                    var self = PersonNameNormaliser.Parse(request.FirstName, request.LastName, request.Name);

                    agreed = self != null && aiSearch.Results
                        .OfType<JObject>()
                        .Select(item => item["email"]?.Value<string>())
                        .Any(email => EmailPatternTemplates.Detect(self, DomainNames.LocalPartOf(email)).Contains(claimed));
                }

                if (agreed && claimed != null && mailDomain != null)
                    await _patterns.LearnClaimAsync(mailDomain, claimed, request.Location, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The block is a bonus; a malformed one must not touch the search.
                System.Diagnostics.Debug.WriteLine("Ignoring an unreadable email_pattern block: " + ex.Message);
            }

            static string? Text(JToken? token)
            {
                var text = token == null || token.Type == JTokenType.Null ? null : token.ToString().Trim();

                return string.IsNullOrWhiteSpace(text) ||
                       text.Equals("null", StringComparison.OrdinalIgnoreCase) ||
                       text.Equals(FindEmailPrompt.MissingValue, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : text;
            }
        }

        public async Task<AiEmailSearchOutcome> FindEmailWithAiCoreAsync(
            FindEmailAiRequestDto request,
            int billingClientId)
        {
            // The instruction lives only in app_prompt_settings (Settings >
            // Admin > Prompts). Nothing is compiled in, so an unsaved prompt
            // ends the search here rather than sending a blank instruction to
            // the model and paying for the reply.
            var template = await _promptSettings.GetPromptAsync(PromptKeys.FindEmail);

            if (string.IsNullOrWhiteSpace(template))
            {
                return new AiEmailSearchOutcome(
                    new PitchResult
                    {
                        IsSuccess = false,
                        Content = "No email research prompt is configured. Add one in Settings > Admin > Prompts."
                    },
                    await _aiModelSettings.GetModelAsync(AiModelPurposes.FindEmail),
                    "",
                    new JArray(),
                    null);
            }

            var finalPrompt = FindEmailPrompt.Build(
                template,
                request.FullName,
                request.JobTitle,
                request.Company,
                request.Location,
                request.ProfileUrl,
                request.CompanyUrl);
            var modelName = await _aiModelSettings.GetModelAsync(AiModelPurposes.FindEmail);
            var enquiryRequest = new EnquiryRequest
            {
                Prompt = finalPrompt,
                ScrappedData = "",
                ModelName = modelName
            };
            var searchResult = IsDeepSeekModel(modelName)
                ? await _deepSeekService.GenerateWebSearchAsync(enquiryRequest, billingClientId)
                : IsQwenModel(modelName)
                    ? await _qwenService.GenerateWebSearchAsync(enquiryRequest, billingClientId)
                    : await _pitchService.GenerateWebSearchAsync(enquiryRequest, billingClientId);
            var results = searchResult.IsSuccess
                ? ParseFindEmailResults(searchResult.Content ?? "")
                : new JArray();
            var company = searchResult.IsSuccess
                ? ParseFindEmailCompany(searchResult.Content ?? "")
                : null;

            return new AiEmailSearchOutcome(
                searchResult,
                modelName,
                finalPrompt,
                results,
                company);
        }

        /// <summary>
        /// Deducts the credit and records the unlock.
        ///
        /// The unlock ledger is keyed on the LinkedIn URL, so a contact without
        /// one cannot have a row: writing one would key every such contact to
        /// the same empty string, and the next lookup would be handed somebody
        /// else's address. Those deduct the credit on its own and leave no cache
        /// entry behind, which also means they are researched again next time.
        /// </summary>
        private async Task<bool> CompleteUnlockAsync(ProspeoUnlockRequestDto request, string email)
        {
            if (string.IsNullOrWhiteSpace(request.LinkedInUrl))
                return await _contactRepository.CreditDeduction(request.ClientID);

            return await _extensionRepository.CompleteProspeoUnlockAsync(
                request.ContactID,
                request.ClientID,
                request.LinkedInUrl,
                email);
        }

        /// <summary>Two addresses being the same one, case aside.</summary>
        private static bool SameAddress(string? left, string? right) =>
            !string.IsNullOrWhiteSpace(left) &&
            !string.IsNullOrWhiteSpace(right) &&
            string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// A forced refresh that found nothing leaves the cache holding the very
        /// address the caller called wrong, and the next plain unlock would serve
        /// it straight back. Blank it instead - the unlock row stays for the
        /// history, only the address goes.
        /// </summary>
        private async Task ForgetRejectedCacheEntryAsync(
            ProspeoUnlockRequestDto request,
            string? rejectedEmail,
            UnlockDiagnostics diagnostics)
        {
            if (string.IsNullOrWhiteSpace(rejectedEmail))
                return;

            var cleared = await _extensionRepository.ClearProspeoUnlockedEmailAsync(
                request.LinkedInUrl,
                rejectedEmail);

            diagnostics.Stages.Add(new UnlockStageDiagnostics
            {
                Name = "cache",
                Outcome = cleared ? "cleared" : "skipped",
                Detail = cleared
                    ? "The fresh lookup found nothing, so the rejected address '" +
                      rejectedEmail + "' was dropped from the cache."
                    : "The rejected address was no longer in the cache.",
                ElapsedMs = 0
            });
        }

        private static bool IsDeepSeekModel(string? modelName)
            => modelName?.StartsWith("deepseek-", StringComparison.OrdinalIgnoreCase) == true;

        private static bool IsQwenModel(string? modelName)
            => modelName?.StartsWith("qwen", StringComparison.OrdinalIgnoreCase) == true;

        /// <summary>
        /// The provider label reported in the unlock diagnostics. Derived from
        /// the model name rather than stored, so it stays correct whichever
        /// model an admin picks for the purpose.
        /// </summary>
        public static string ProviderLabel(string? modelName) =>
            IsDeepSeekModel(modelName) ? "DeepSeek"
            : IsQwenModel(modelName) ? "Qwen"
            : "OpenAI";

        /// <summary>
        /// The instruction asks for bare JSON, but models still wrap it in a
        /// ```json fence or add a sentence around it, so pull out the object and
        /// return its "results" array. Returns an empty array when the answer
        /// cannot be parsed — the raw text is always returned alongside.
        /// </summary>
        private static JArray ParseFindEmailResults(string content)
            => ExtractJsonObject(content)?["results"] as JArray ?? new JArray();

        /// <summary>
        /// The "company" block the same instruction asks for: the employer's
        /// website, industry and headcount band. Every field is null when the
        /// model could not source it, and the whole thing is null when the reply
        /// carried no company block at all.
        /// </summary>
        private static AiCompanyDetails? ParseFindEmailCompany(string content)
        {
            if (ExtractJsonObject(content)?["company"] is not JObject company)
                return null;

            return new AiCompanyDetails(
                Value(company["website"]),
                Value(company["industry"]),
                Value(company["size"]));

            // A model that has nothing to report writes JSON null, but "null"
            // and "Not provided" as strings both turn up too.
            static string? Value(JToken? token)
            {
                var text = token?.Type == JTokenType.Null
                    ? null
                    : token?.Value<string>()?.Trim();

                return string.IsNullOrWhiteSpace(text) ||
                       text.Equals("null", StringComparison.OrdinalIgnoreCase) ||
                       text.Equals(FindEmailPrompt.MissingValue, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : text;
            }
        }

        /// <summary>
        /// Pulls the JSON object out of a model reply, whether it arrived bare,
        /// inside a ```json fence, or surrounded by a sentence of prose. Returns
        /// null when there is nothing parseable — the raw text is always
        /// returned to the caller alongside.
        /// </summary>
        private static JObject? ExtractJsonObject(string content)
        {
            if (string.IsNullOrWhiteSpace(content))
                return null;

            var text = content.Trim();

            // Strip a leading ```json / ``` fence and its closing fence.
            if (text.StartsWith("```", StringComparison.Ordinal))
            {
                int firstLineBreak = text.IndexOf('\n');
                if (firstLineBreak >= 0)
                    text = text[(firstLineBreak + 1)..];

                int closingFence = text.LastIndexOf("```", StringComparison.Ordinal);
                if (closingFence >= 0)
                    text = text[..closingFence];

                text = text.Trim();
            }

            // Fall back to the outermost { ... } when prose surrounds the JSON.
            if (!text.StartsWith("{", StringComparison.Ordinal))
            {
                int start = text.IndexOf('{');
                int end = text.LastIndexOf('}');
                if (start < 0 || end <= start)
                    return null;

                text = text[start..(end + 1)];
            }

            try
            {
                return JsonConvert.DeserializeObject<JObject>(text);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// Re-parses a Newtonsoft array through System.Text.Json so the response
        /// serialiser renders it as a real array rather than JToken internals.
        /// </summary>
        private static System.Text.Json.Nodes.JsonNode? ToJsonNode(JArray? value)
        {
            if (value == null)
                return null;

            try
            {
                return System.Text.Json.Nodes.JsonNode.Parse(value.ToString(Formatting.None));
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
        }
    }
}
