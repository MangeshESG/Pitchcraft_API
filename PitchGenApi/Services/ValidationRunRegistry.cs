using System.Collections.Concurrent;

namespace PitchGenApi.Services
{
    /// <summary>
    /// The runs happening in this process, so a stop request can reach one.
    ///
    /// A validation run is started and then left alone — the request that
    /// queued it is long since answered, and the work happens on a background
    /// task. Stopping it therefore has to travel out of band: the stop endpoint
    /// cancels the token the run is already threading through every batch,
    /// every provider call and every save.
    ///
    /// In-process by design. A run claimed by a different instance, or one that
    /// has not been claimed yet, is stopped by the "cancelling" status written
    /// to the row instead — this registry only shortens the wait for the common
    /// case, where the run is here.
    /// </summary>
    public sealed class ValidationRunRegistry
    {
        private readonly ConcurrentDictionary<int, CancellationTokenSource> _running = new();

        /// <summary>
        /// Records the source a run can be stopped by. Returns an
        /// <see cref="IDisposable"/> that removes it again, so a run cannot
        /// leave its entry behind however it ends.
        /// </summary>
        public IDisposable Register(int jobId, CancellationTokenSource source)
        {
            _running[jobId] = source;
            return new Registration(this, jobId);
        }

        /// <summary>
        /// Stops the run if it is happening here. False means it is not — which
        /// is not a failure: the row has been marked, and the run will stop
        /// when it reads it.
        /// </summary>
        public bool TryCancel(int jobId)
        {
            if (!_running.TryGetValue(jobId, out var source))
                return false;

            try
            {
                source.Cancel();
                return true;
            }
            catch (ObjectDisposedException)
            {
                // The run finished between the lookup and the cancel. Nothing
                // to stop, and nothing wrong.
                return false;
            }
        }

        private void Remove(int jobId) => _running.TryRemove(jobId, out _);

        private sealed class Registration : IDisposable
        {
            private readonly ValidationRunRegistry _registry;
            private readonly int _jobId;

            public Registration(ValidationRunRegistry registry, int jobId)
            {
                _registry = registry;
                _jobId = jobId;
            }

            public void Dispose() => _registry.Remove(_jobId);
        }
    }
}
