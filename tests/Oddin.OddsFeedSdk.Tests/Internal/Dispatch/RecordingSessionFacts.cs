using System.Globalization;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>Records the facts the recovery actor would get, as Java's test records them.</summary>
internal sealed class RecordingSessionFacts : ISessionFacts
{
    private readonly object _gate = new();
    private readonly List<string> _facts = new();
    private readonly List<Stamp> _taken = new();
    private readonly List<long> _marks = new();
    private readonly List<long> _epochs = new();
    private readonly List<long> _done = new();
    private readonly List<int> _threads = new();
    private readonly List<(int Count, TaskCompletionSource Signal)> _waiters = new();

    /// <summary>Runs as a fact is posted, before it is recorded.</summary>
    internal Action? BeforePost { get; set; }

    /// <summary>A fact name that throws when posted, for a test that makes the facts fail.</summary>
    internal string? ThrowingFact { get; set; }

    internal IReadOnlyList<string> Facts
    {
        get
        {
            lock (_gate)
            {
                return [.. _facts];
            }
        }
    }

    internal IReadOnlyList<Stamp> Taken
    {
        get
        {
            lock (_gate)
            {
                return [.. _taken];
            }
        }
    }

    /// <summary>The stamp each fact's checkpoint is taken from, in the order of the facts.</summary>
    internal IReadOnlyList<long> Marks
    {
        get
        {
            lock (_gate)
            {
                return [.. _marks];
            }
        }
    }

    /// <summary>The queue epoch each message, alive and snapshot complete came with, in the order of the facts.</summary>
    internal IReadOnlyList<long> Epochs
    {
        get
        {
            lock (_gate)
            {
                return [.. _epochs];
            }
        }
    }

    /// <summary>When each message's handling ended, on the monotonic clock, in the order of the messages.</summary>
    internal IReadOnlyList<long> Done
    {
        get
        {
            lock (_gate)
            {
                return [.. _done];
            }
        }
    }

    /// <summary>The managed thread of each fact, in the order of the facts.</summary>
    internal IReadOnlyList<int> Threads
    {
        get
        {
            lock (_gate)
            {
                return [.. _threads];
            }
        }
    }

    internal void Clear()
    {
        lock (_gate)
        {
            _facts.Clear();
            _taken.Clear();
            _marks.Clear();
            _epochs.Clear();
            _done.Clear();
            _threads.Clear();
        }
    }

    internal Task WhenFactsAsync(int count)
    {
        lock (_gate)
        {
            if (_facts.Count >= count)
            {
                return Task.CompletedTask;
            }

            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((count, signal));
            return signal.Task;
        }
    }

    public void Processed(
        long producerId,
        long generatedAt,
        long markAt,
        Stamp taken,
        long queueEpoch,
        long requestId,
        long done)
    {
        MaybeThrow("processed");
        BeforePost?.Invoke();
        lock (_gate)
        {
            _marks.Add(markAt);
            _epochs.Add(queueEpoch);
            _done.Add(done);
            _threads.Add(Environment.CurrentManagedThreadId);
            _facts.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"processed {producerId} {generatedAt} request={requestId}"));
            _taken.Add(taken);
        }

        Added();
    }

    public void Alive(
        long producerId,
        long generatedAt,
        long markAt,
        Stamp taken,
        long queueEpoch,
        bool subscribed)
    {
        MaybeThrow("alive");
        BeforePost?.Invoke();
        lock (_gate)
        {
            _marks.Add(markAt);
            _epochs.Add(queueEpoch);
            _threads.Add(Environment.CurrentManagedThreadId);
            _facts.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"alive {producerId} {generatedAt} subscribed={(subscribed ? "true" : "false")}"));
            _taken.Add(taken);
        }

        Added();
    }

    public void SnapshotComplete(long producerId, long requestId, long queueEpoch)
    {
        MaybeThrow("snapshotComplete");
        BeforePost?.Invoke();
        lock (_gate)
        {
            _epochs.Add(queueEpoch);
            _threads.Add(Environment.CurrentManagedThreadId);
            _facts.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"snapshotComplete {producerId} {requestId}"));
        }

        Added();
    }

    public void RecoveryDiscarded(long producerId, long requestId)
    {
        MaybeThrow("recoveryDiscarded");
        BeforePost?.Invoke();
        lock (_gate)
        {
            _threads.Add(Environment.CurrentManagedThreadId);
            _facts.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"recoveryDiscarded {producerId} {requestId}"));
        }

        Added();
    }

    public void ChannelLost(long queueEpoch)
    {
        lock (_gate)
        {
            _threads.Add(Environment.CurrentManagedThreadId);
            _facts.Add("channelLost");
        }

        Added();
    }

    public void ChannelReopened(long queueEpoch)
    {
        lock (_gate)
        {
            _threads.Add(Environment.CurrentManagedThreadId);
            _facts.Add("channelReopened");
        }

        Added();
    }

    public void Closed()
    {
        lock (_gate)
        {
            _threads.Add(Environment.CurrentManagedThreadId);
            _facts.Add("closed");
        }

        Added();
    }

    private void MaybeThrow(string fact)
    {
        if (string.Equals(ThrowingFact, fact, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("the facts' bug");
        }
    }

    private void Added()
    {
        List<TaskCompletionSource>? due = null;
        lock (_gate)
        {
            for (int i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Count <= _facts.Count)
                {
                    due ??= new List<TaskCompletionSource>();
                    due.Add(_waiters[i].Signal);
                    _waiters.RemoveAt(i);
                }
            }
        }

        if (due is not null)
        {
            foreach (TaskCompletionSource signal in due)
            {
                signal.TrySetResult();
            }
        }
    }
}
