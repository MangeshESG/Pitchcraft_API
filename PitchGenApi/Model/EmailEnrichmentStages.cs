namespace PitchGenApi.Model
{
    /// <summary>
    /// What a stage does with the address the search is carrying.
    ///
    /// The distinction exists because the two kinds answer different
    /// questions, and the run loop has to treat them differently: a finder is
    /// asked "do you know an address for this person?" and is pointless once
    /// somebody has answered confidently, while a verifier is asked "is this
    /// address any good?" and is pointless until somebody has.
    /// </summary>
    public enum EmailStageKind
    {
        /// <summary>Produces an address. Skipped once an earlier finder has answered confidently.</summary>
        Finder,

        /// <summary>
        /// Judges an address rather than producing one. Runs on whatever the
        /// finders in front of it turned up, or — when it is first in the
        /// pipeline — on the address already on the contact.
        /// </summary>
        Verifier
    }

    /// <summary>
    /// One stage of the email search, as the registry describes it.
    ///
    /// A record rather than four parallel switch expressions scattered across
    /// the controller, the service and the panel: adding a sixth stage should
    /// be one entry in <see cref="EmailEnrichmentStages.Definitions"/> and a
    /// branch in the run loop, with the preset editor, the stage endpoint and
    /// the run pipeline all picking it up on their own.
    ///
    /// <c>SentenceName</c> is the stage named inside a sentence, lower case:
    /// "Email found in <em>primary sources</em>". It exists because the people
    /// reading those sentences are not buying our suppliers, they are buying
    /// this product — naming Prospeo, Hunter or ZeroBounce in a contact's
    /// comments tells a customer nothing they can act on, and quietly commits
    /// us to never changing supplier. Every customer-facing sentence about a
    /// stage is built from this; the suppliers are named only in the admin
    /// trace, where knowing which one failed is the entire point.
    ///
    /// <c>TraceName</c> is the short name the stage goes by in that trace and
    /// in a run's stage trail. Stored data in all but name: the browser
    /// extension's trace panel reads these strings and a past run's saved
    /// figures are matched on them, so they are not free to change.
    /// </summary>
    public sealed record EmailStageDefinition(
        string Key,
        string Label,
        string Description,
        EmailStageKind Kind,
        bool NeedsLinkedInUrl,
        bool NeedsEmail,
        string SentenceName,
        string TraceName);

    /// <summary>
    /// The stages an email search can run through, and the order they run in
    /// when nothing says otherwise.
    ///
    /// Originally four fixed stages: cache, then Prospeo, then an AI web
    /// search, then Hunter, stopping at the first that produced an address.
    /// Two things have changed since.
    ///
    /// First, a preset no longer only switches stages off — it decides the
    /// order they run in. The list a preset saves is therefore a sequence, not
    /// a set, and <see cref="Normalize"/> keeps the order it is given instead
    /// of sorting it back into a canonical one. Stage numbers are consequently
    /// a property of a run, not of a stage: see <see cref="NumberIn"/>.
    ///
    /// Second, not every stage finds an address. ZeroBounce verifies one, which
    /// is why <see cref="EmailStageKind"/> exists and why
    /// <see cref="EmailVerification"/> sits last in the default order: a
    /// verifier placed in front of every finder has nothing to work on but the
    /// address already on the contact.
    ///
    /// The keys are stored in presets and in run rows, so they are part of the
    /// data: rename a label freely, never a key.
    /// </summary>
    public static class EmailEnrichmentStages
    {
        /// <summary>An address already found for this LinkedIn URL in the last 30 days.</summary>
        public const string RecentlyFound = "recently_found";

        /// <summary>
        /// The known email pattern: builds the address from the format already
        /// confirmed at this company's mail domain. Free to run.
        ///
        /// It never settles a search by itself — it offers its address below
        /// the threshold, so only a verification stage placed after it can turn
        /// the guess into an answer. A preset that wants the saving runs
        /// email verification straight after this; one that does not still
        /// gets the guess as a fallback if every paid stage comes up empty.
        /// </summary>
        public const string KnownPattern = "known_pattern";

        /// <summary>Prospeo: the paid, verified-address source.</summary>
        public const string PrimarySources = "primary_sources";

        /// <summary>The AI web search.</summary>
        public const string OnlineSources = "online_sources";

        /// <summary>Hunter, behind the AI search.</summary>
        public const string HigherSources = "higher_sources";

        /// <summary>
        /// ZeroBounce: deliverability verification of whatever address the
        /// search is holding.
        ///
        /// The key reads the same as
        /// <see cref="ValidationCheckTypes.EmailVerification"/> and is a
        /// different thing in a different column — that is the whole Audience
        /// Assurance check, this is one stage inside it. Neither is ever read
        /// from the other's column.
        /// </summary>
        public const string EmailVerification = "email_verification";

        /// <summary>
        /// Every stage, in the order they run when a preset does not say.
        ///
        /// The verifier is last because that is the only position where it has
        /// a found address to judge. A preset may move it, and the run loop
        /// handles it wherever it lands — it will just have less to go on.
        /// </summary>
        public static readonly IReadOnlyList<EmailStageDefinition> Definitions = new[]
        {
            new EmailStageDefinition(
                RecentlyFound,
                "Recently found email",
                "Reuses an address already found for this person in the last 30 days. Costs nothing to look up.",
                EmailStageKind.Finder,
                NeedsLinkedInUrl: true,
                NeedsEmail: false,
                SentenceName: "recently found email",
                TraceName: "cache"),

            new EmailStageDefinition(
                KnownPattern,
                "Known email pattern",
                "Builds the address from the email format already confirmed at this company. Costs nothing. Put Email verification straight after it so a verified address can stop the search before the paid stages run.",
                EmailStageKind.Finder,
                NeedsLinkedInUrl: false,
                NeedsEmail: false,
                SentenceName: "known email pattern",
                TraceName: "pattern"),

            new EmailStageDefinition(
                PrimarySources,
                "Search primary sources",
                "Asks the paid verified-address source. The most reliable answer when it has one.",
                EmailStageKind.Finder,
                NeedsLinkedInUrl: true,
                NeedsEmail: false,
                SentenceName: "primary sources",
                TraceName: "prospeo"),

            new EmailStageDefinition(
                OnlineSources,
                "Search online sources",
                "Researches the person on the web and proposes the most likely address.",
                EmailStageKind.Finder,
                NeedsLinkedInUrl: false,
                NeedsEmail: false,
                SentenceName: "online sources",
                TraceName: "ai"),

            new EmailStageDefinition(
                HigherSources,
                "Search higher sources",
                "A second opinion on the address, strongest when an online search has already named the employer.",
                EmailStageKind.Finder,
                NeedsLinkedInUrl: false,
                NeedsEmail: false,
                SentenceName: "higher sources",
                TraceName: "hunter"),

            new EmailStageDefinition(
                EmailVerification,
                "Email verification",
                "Checks whether the address is real and deliverable, and reports why it is not. Judges whatever the stages in front of it found, or the address already on the contact when it runs first.",
                EmailStageKind.Verifier,
                NeedsLinkedInUrl: false,
                NeedsEmail: true,
                SentenceName: "email verification",
                TraceName: "zerobounce")
        };

        /// <summary>The stage keys in default order.</summary>
        public static readonly string[] DefaultOrder =
            Definitions.Select(stage => stage.Key).ToArray();

        /// <summary>
        /// The default order, under the name the older call sites use. Kept
        /// because "every stage" and "the default sequence" are the same list,
        /// and a row saved before presets existed means exactly that.
        /// </summary>
        public static readonly string[] InOrder = DefaultOrder;

        public static EmailStageDefinition? Find(string? key) =>
            string.IsNullOrWhiteSpace(key)
                ? null
                : Definitions.FirstOrDefault(stage => stage.Key == key);

        public static bool IsKnown(string? key) => Find(key) != null;

        /// <summary>What kind of stage a key names, or Finder for one we no longer have.</summary>
        public static EmailStageKind KindOf(string? key) =>
            Find(key)?.Kind ?? EmailStageKind.Finder;

        public static bool IsVerifier(string? key) => KindOf(key) == EmailStageKind.Verifier;

        /// <summary>
        /// The stage's name as it reads inside a sentence shown to a customer.
        /// Falls back to the key, which is at least ours rather than a
        /// supplier's.
        /// </summary>
        public static string SentenceNameOf(string? key) =>
            Find(key)?.SentenceName ?? key ?? "the email search";

        /// <summary>The stage's display label, as the preset editor shows it.</summary>
        public static string LabelOf(string? key) => Find(key)?.Label ?? key ?? "";

        /// <summary>The short name this stage goes by in a trace and a stage trail.</summary>
        public static string TraceNameOf(string? key) => Find(key)?.TraceName ?? key ?? "";

        /// <summary>
        /// The stage a trail entry belongs to. The trail stores the short name
        /// rather than the key, so anything reading a past run's figures has to
        /// come back through here.
        /// </summary>
        public static EmailStageDefinition? FindByTraceName(string? traceName) =>
            string.IsNullOrWhiteSpace(traceName)
                ? null
                : Definitions.FirstOrDefault(stage => stage.TraceName == traceName);

        /// <summary>
        /// The stages a run should use, in the order it should use them.
        ///
        /// Unlike the first version of this method, the caller's order is kept:
        /// a preset that puts the verifier first, or Hunter before the AI
        /// search, meant it. Unknown keys are dropped rather than refused, so a
        /// preset saved against a stage that has since been removed runs the
        /// rest; duplicates collapse to their first appearance.
        ///
        /// An empty or wholly unrecognised selection means the default order,
        /// which is both the behaviour every caller had before presets existed
        /// and the only safe reading of "nothing was chosen" — a search with no
        /// stages enabled would charge for a run that could never find
        /// anything.
        /// </summary>
        public static List<string> Normalize(IEnumerable<string>? requested)
        {
            var ordered = new List<string>();

            foreach (var key in requested ?? Enumerable.Empty<string>())
            {
                if (IsKnown(key) && !ordered.Contains(key))
                    ordered.Add(key);
            }

            return ordered.Count == 0 ? DefaultOrder.ToList() : ordered;
        }

        /// <summary>
        /// The 1-based position a stage runs at in the default order, for
        /// describing the stage itself rather than a run.
        /// </summary>
        public static int NumberOf(string key) => Array.IndexOf(DefaultOrder, key) + 1;

        /// <summary>
        /// The 1-based position a stage runs at in one particular run.
        ///
        /// This is the number worth showing: with presets able to reorder, the
        /// online search is stage 3 in one run and stage 1 in the next, and
        /// labelling both "stage 3" would describe the registry rather than
        /// what happened. Zero when the stage is not in that run at all.
        /// </summary>
        public static int NumberIn(IEnumerable<string> order, string key)
        {
            var index = 0;

            foreach (var candidate in order)
            {
                index++;

                if (candidate == key)
                    return index;
            }

            return 0;
        }

        /// <summary>
        /// Whether any stage that can produce an address runs before this one.
        ///
        /// Asked about the verifier: with a finder in front of it, it judges
        /// what the search found, and without one it can only judge the address
        /// already on the contact — which the panel warns about and the run
        /// reports plainly rather than failing over.
        /// </summary>
        public static bool HasFinderBefore(IEnumerable<string> order, string key)
        {
            foreach (var candidate in order)
            {
                if (candidate == key)
                    return false;

                if (KindOf(candidate) == EmailStageKind.Finder)
                    return true;
            }

            return false;
        }

        /// <summary>True when the run has at least one stage that can find an address.</summary>
        public static bool HasAnyFinder(IEnumerable<string> order) =>
            order.Any(key => KindOf(key) == EmailStageKind.Finder);
    }
}
