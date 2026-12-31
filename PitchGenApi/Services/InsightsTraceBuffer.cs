using System.Collections.Concurrent;

namespace PitchGenApi.Services
{
    /// <summary>
    /// What recent Insights batches sent and received, kept in memory for an
    /// admin to look at once and not kept after that.
    ///
    /// Deliberately not a table. The queries and the pages behind one run are
    /// tens of kilobytes a batch, they are worth reading in the minutes after
    /// a run and almost never again, and a table of them would grow for every
    /// client forever to serve a screen that opens a few times a week. The
    /// cost of this choice is plain: a restart or a deployment empties it, and
    /// an older run's detail is gone. The panel says so rather than showing an
    /// empty page.
    ///
    /// In-process, like <see cref="ValidationRunRegistry"/>. A run that
    /// happened on the other instance has no detail here, which is the same
    /// answer as a run that happened yesterday.
    /// </summary>
    public sealed class InsightsTraceBuffer
    {
        /// <summary>
        /// Batches remembered per run. A thousand-contact run is a hundred of
        /// them and nobody reads the hundredth; the first few are where a
        /// systematic problem shows itself.
        /// </summary>
        private const int MaxBatchesPerJob = 10;

        /// <summary>
        /// Runs remembered at once, oldest dropped first. Twenty runs of ten
        /// batches is single-digit megabytes, which is worth it for being able
        /// to answer "why did it say that" without a schema.
        /// </summary>
        private const int MaxJobs = 20;

        /// <summary>One batch, as it happened.</summary>
        public sealed class Batch
        {
            public int BatchIndex { get; init; }
            public DateTime CreatedAt { get; init; } = DateTime.UtcNow;
            public IReadOnlyList<int> ContactIds { get; init; } = Array.Empty<int>();

            /// <summary>The evidence block as the Qwen step was given it.</summary>
            public string? SearchesJson { get; init; }

            /// <summary>Qwen's reply, verbatim and unparsed.</summary>
            public string? AnalysisText { get; init; }

            public string? Error { get; init; }
        }

        private sealed class Run
        {
            public int ClientId { get; init; }
            public long Sequence { get; set; }
            public List<Batch> Batches { get; } = new();

            /// <summary>Batches this run produced, including any already dropped.</summary>
            public int Total { get; set; }
        }

        private readonly ConcurrentDictionary<int, Run> _runs = new();
        private long _sequence;

        /// <summary>
        /// Remembers one batch. Never throws: this is a diagnostic, and a
        /// diagnostic that can break the run it describes is worse than none.
        /// </summary>
        public void Add(int jobId, int clientId, Batch batch)
        {
            try
            {
                var run = _runs.GetOrAdd(jobId, _ => new Run { ClientId = clientId });

                lock (run)
                {
                    run.Sequence = Interlocked.Increment(ref _sequence);
                    run.Total++;

                    if (run.Batches.Count < MaxBatchesPerJob)
                        run.Batches.Add(batch);
                }

                Evict();
            }
            catch
            {
                // Nothing to report to and nothing worth failing a run over.
            }
        }

        /// <summary>
        /// A run's remembered batches, in the order they finished, or an empty
        /// list when it is not held any more. Scoped to the client: a job id
        /// alone must not reach another account's research.
        /// </summary>
        public (IReadOnlyList<Batch> Batches, int Total) Read(int jobId, int clientId)
        {
            if (!_runs.TryGetValue(jobId, out var run) || run.ClientId != clientId)
                return (Array.Empty<Batch>(), 0);

            lock (run)
            {
                return (run.Batches.OrderBy(batch => batch.BatchIndex).ToList(), run.Total);
            }
        }

        /// <summary>Drops the least recently written runs once there are too many.</summary>
        private void Evict()
        {
            while (_runs.Count > MaxJobs)
            {
                var oldest = _runs.OrderBy(entry => entry.Value.Sequence).FirstOrDefault();

                // Another thread got there first; the count will be re-checked.
                if (oldest.Value is null) return;

                _runs.TryRemove(oldest.Key, out _);
            }
        }
    }
}
