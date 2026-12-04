namespace PitchGenApi.Model
{
    /// <summary>
    /// The four stages an email search runs through, in order.
    ///
    /// These are not new behaviour: <see cref="Services.EmailUnlockService"/>
    /// has always run cache, then Prospeo, then an AI web search, then Hunter,
    /// stopping at the first that produces an address. What is new is that a
    /// preset may switch some of them off — "primary sources only", or "don't
    /// reuse a recently found address" — so the names the stages already had
    /// internally are written down here where a preset, a run and the panel can
    /// all agree on them.
    ///
    /// The keys are stored in presets and in run rows, so they are part of the
    /// data: rename a label freely, never a key.
    /// </summary>
    public static class EmailEnrichmentStages
    {
        /// <summary>An address already found for this LinkedIn URL in the last 30 days.</summary>
        public const string RecentlyFound = "recently_found";

        /// <summary>Prospeo: the paid, verified-address source.</summary>
        public const string PrimarySources = "primary_sources";

        /// <summary>The AI web search.</summary>
        public const string OnlineSources = "online_sources";

        /// <summary>Hunter, behind the AI search.</summary>
        public const string HigherSources = "higher_sources";

        /// <summary>Every stage, in the order they run. The order is fixed.</summary>
        public static readonly string[] InOrder =
        {
            RecentlyFound,
            PrimarySources,
            OnlineSources,
            HigherSources
        };

        public static bool IsKnown(string? key) =>
            !string.IsNullOrWhiteSpace(key) && InOrder.Contains(key);

        /// <summary>
        /// The stages a run should use, given what a preset asked for.
        ///
        /// An empty or unrecognised selection means all four, which is both the
        /// behaviour every caller had before presets existed and the only safe
        /// reading of "nothing was chosen" — a search with no stages enabled
        /// would charge for a run that could never find anything.
        /// </summary>
        public static List<string> Normalize(IEnumerable<string>? requested)
        {
            var wanted = (requested ?? Enumerable.Empty<string>())
                .Where(IsKnown)
                .Distinct()
                .ToHashSet();

            if (wanted.Count == 0)
                return InOrder.ToList();

            // Returned in run order rather than in the order they were ticked:
            // the stages are a pipeline, not a preference list.
            return InOrder.Where(wanted.Contains).ToList();
        }

        /// <summary>The 1-based position a stage runs at, for display.</summary>
        public static int NumberOf(string key) => Array.IndexOf(InOrder, key) + 1;
    }
}
