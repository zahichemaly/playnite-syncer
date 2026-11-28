using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SaveSync.Core.Sync
{
    /// <summary>
    /// Cloud writes that keep running after a sync has returned: writing the "playing now" marker while the game
    /// starts, and removing it and deleting old versions after an upload. A game's writes run one after another, in
    /// the order they were started, so a marker removed after one session can't remove the next session's marker.
    /// The next quit sync of the same game waits for them first. Share one instance between all the engines of a
    /// process.
    /// </summary>
    public sealed class BackgroundWrites
    {
        private readonly object gate = new object();
        private readonly Dictionary<string, Task> pending = new Dictionary<string, Task>(StringComparer.Ordinal);

        /// <summary>Longest wait for a game's writes; after that the sync goes on without them.</summary>
        public TimeSpan MaxWait { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>Starts the write once this game's earlier writes have finished (at once if there are none).</summary>
        /// <param name="write">Best effort: it should swallow its own errors.</param>
        public void Run(string syncId, Func<Task> write)
        {
            lock (gate)
            {
                pending.TryGetValue(syncId, out var earlier);
                pending[syncId] = earlier == null || earlier.IsCompleted
                    ? Start(write)
                    : earlier.ContinueWith(_ => Start(write), TaskScheduler.Default).Unwrap();
            }
        }

        /// <summary>Waits for this game's background writes (up to <see cref="MaxWait"/>). True if they finished.</summary>
        public Task<bool> WaitAsync(string syncId)
        {
            Task writes;
            lock (gate)
            {
                if (!pending.TryGetValue(syncId, out writes))
                {
                    return Task.FromResult(true);
                }

                pending.Remove(syncId);
            }

            return WithinAsync(writes, MaxWait);
        }

        /// <summary>Waits for every game's background writes, e.g. when Playnite closes. True if they all finished in time.</summary>
        public Task<bool> WaitAllAsync(TimeSpan timeout)
        {
            Task[] writes;
            lock (gate)
            {
                writes = pending.Values.Where(t => !t.IsCompleted).ToArray();
            }

            return writes.Length == 0 ? Task.FromResult(true) : WithinAsync(Task.WhenAll(writes), timeout);
        }

        private static Task Start(Func<Task> write)
        {
            try
            {
                return write() ?? Task.FromResult(0);
            }
            catch (Exception e)
            {
                var failed = new TaskCompletionSource<int>();
                failed.SetException(e);
                return failed.Task;
            }
        }

        private static async Task<bool> WithinAsync(Task writes, TimeSpan timeout)
        {
            var finished = await Task.WhenAny(writes, Task.Delay(timeout)).ConfigureAwait(false) == writes;
            if (finished && writes.IsFaulted)
            {
                // Observe the error; background writes are best effort.
                _ = writes.Exception;
            }

            return finished;
        }
    }
}
