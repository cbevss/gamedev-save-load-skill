// Target: .NET Standard 2.1, C# 9. Status: tested by tests/dotnet (coalescing, ordering, failure, shutdown).
// Use: build an immutable snapshot on the game thread, hand it to Request, and keep playing. Encoding, compression,
// hashing and all file I/O run on one dedicated thread. Not for Unity Web, where managed threads do not exist.
#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace SaveKit
{
    public sealed class SaveOutcome
    {
        public bool Succeeded => Result != null;
        public SaveResult? Result { get; }
        public Exception? Error { get; }

        public SaveOutcome(SaveResult? result, Exception? error)
        {
            Result = result;
            Error = error;
        }
    }

    /// <summary>
    /// One worker, latest request per slot wins. Requests that arrive while a slot is being written replace any
    /// earlier request still waiting, so a burst of checkpoints costs one write, not a growing queue.
    /// The snapshot passed to Request must not be mutated afterwards: the worker reads it later.
    /// </summary>
    public sealed class AsyncSaveWriter<TState> : IDisposable where TState : class
    {
        sealed class Pending
        {
            public TState Snapshot = null!;
            public long PlayTimeMs;
            public readonly List<TaskCompletionSource<SaveOutcome>> Waiters = new List<TaskCompletionSource<SaveOutcome>>();
        }

        readonly SaveStore<TState> store;
        readonly Dictionary<string, Pending> pending = new Dictionary<string, Pending>();
        readonly List<string> order = new List<string>();
        readonly object gate = new object();
        readonly Thread worker;
        bool busy, closing;
        List<TaskCompletionSource<bool>> idleWaiters = new List<TaskCompletionSource<bool>>();

        public AsyncSaveWriter(SaveStore<TState> store)
        {
            this.store = store;
            worker = new Thread(Run) { IsBackground = true, Name = "SaveWriter" };
            worker.Start();
        }

        /// <summary>The task completes when this snapshot, or a newer one for the same slot that replaced it, has been written or has failed.</summary>
        public Task<SaveOutcome> Request(string slot, TState snapshot, long playTimeMs = 0)
        {
            var waiter = new TaskCompletionSource<SaveOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                if (closing) throw new ObjectDisposedException(nameof(AsyncSaveWriter<TState>));
                if (!pending.TryGetValue(slot, out Pending? entry))
                {
                    entry = new Pending();
                    pending[slot] = entry;
                    order.Add(slot);
                }
                entry.Snapshot = snapshot;
                entry.PlayTimeMs = playTimeMs;
                entry.Waiters.Add(waiter);
                Monitor.Pulse(gate);
            }
            return waiter.Task;
        }

        /// <summary>Completes when nothing is queued and nothing is being written.</summary>
        public Task WhenIdle()
        {
            lock (gate)
            {
                if (!busy && pending.Count == 0) return Task.CompletedTask;
                var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                idleWaiters.Add(waiter);
                return waiter.Task;
            }
        }

        void Run()
        {
            while (true)
            {
                string slot;
                Pending entry;
                lock (gate)
                {
                    while (order.Count == 0)
                    {
                        if (closing) return;
                        Monitor.Wait(gate);
                    }
                    slot = order[0];
                    order.RemoveAt(0);
                    entry = pending[slot];
                    pending.Remove(slot);
                    busy = true;
                }

                SaveOutcome outcome;
                try
                {
                    outcome = new SaveOutcome(store.Save(slot, entry.Snapshot, entry.PlayTimeMs), null);
                }
                catch (Exception e)
                {
                    outcome = new SaveOutcome(null, e); // reported to the caller; the worker keeps serving later requests
                }
                foreach (var waiter in entry.Waiters) waiter.TrySetResult(outcome);

                List<TaskCompletionSource<bool>>? release = null;
                lock (gate)
                {
                    busy = false;
                    if (order.Count == 0 && idleWaiters.Count > 0)
                    {
                        release = idleWaiters;
                        idleWaiters = new List<TaskCompletionSource<bool>>();
                    }
                }
                if (release != null) foreach (var waiter in release) waiter.TrySetResult(true);
            }
        }

        /// <summary>Refuses new requests, writes what is queued, and waits up to the timeout. Call on quit and on suspend.</summary>
        public bool Shutdown(TimeSpan timeout)
        {
            lock (gate)
            {
                closing = true;
                Monitor.PulseAll(gate);
            }
            return worker.Join(timeout);
        }

        public void Dispose() => Shutdown(TimeSpan.FromSeconds(10));
    }
}
