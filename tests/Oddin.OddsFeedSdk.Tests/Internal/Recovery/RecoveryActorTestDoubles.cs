using System.Collections.Concurrent;
using System.Threading.Channels;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>One request the fake API got.</summary>
internal sealed record RecordedRequest(IOutbox.Call Call, string? Thread)
{
    internal long ProducerId => Call.ProducerId;

    internal string Producer => Call.Producer;

    internal long RequestId => Call.RequestId;

    internal DateTimeOffset? After => (Call as IOutbox.Call.Snapshot)?.After;

    internal string Path => Call switch
    {
        IOutbox.Call.Snapshot => "recovery",
        IOutbox.Call.Event e => (e.Stateful ? "stateful " : "odds ") + e.EventId,
        _ => "unknown"
    };
}

/// <summary>
/// An API that records each request, accepts it at once, or lets the test decide when and how it ends.
/// </summary>
internal sealed class FakeRequests : IRecoveryRequests
{
    private readonly Channel<RecordedRequest> _calls = Channel.CreateUnbounded<RecordedRequest>();
    private readonly Channel<CancellationToken> _checks = Channel.CreateUnbounded<CancellationToken>();
    private readonly List<RecordedRequest> _passedOver = new();
    private int _count;
    private int _checkCount;
    private long _lastSuccessAt;

    internal Func<IOutbox.Call, CancellationToken, Task<RequestOutcome>>? OnSend { get; set; }

    /// <summary>Run on the worker of each check of the credentials; its task is the call's result.</summary>
    internal Func<CancellationToken, Task>? OnCheck { get; set; }

    internal int Count => Volatile.Read(ref _count);

    internal int CheckCount => Volatile.Read(ref _checkCount);

    public long LastSuccessAt
    {
        get => Interlocked.Read(ref _lastSuccessAt);
        set => Interlocked.Exchange(ref _lastSuccessAt, value);
    }

    public Task<RequestOutcome> SendAsync(IOutbox.Call call, CancellationToken cancellation)
    {
        Interlocked.Increment(ref _count);
        _calls.Writer.TryWrite(new RecordedRequest(call, Thread.CurrentThread.Name));
        if (OnSend != null)
        {
            return OnSend(call, cancellation);
        }

        return Task.FromResult<RequestOutcome>(new RequestOutcome.Accepted(null));
    }

    public Task CheckCredentialsAsync(CancellationToken cancellation)
    {
        Interlocked.Increment(ref _checkCount);
        _checks.Writer.TryWrite(cancellation);
        if (OnCheck != null)
        {
            return OnCheck(cancellation);
        }

        return Task.CompletedTask;
    }

    /// <summary>Completes with the token of the next check of the credentials, as it starts.</summary>
    internal Task<CancellationToken> NextCheckAsync() => _checks.Reader.ReadAsync().AsTask();

    internal Task<RecordedRequest> NextAsync() => _calls.Reader.ReadAsync().AsTask();

    /// <summary>
    /// The producer's next request. Those of the others that came first are kept for their own calls of
    /// this method: the requests of two producers go out on two workers, in any order.
    /// </summary>
    internal async Task<RecordedRequest> NextForAsync(long producerId)
    {
        int kept = _passedOver.FindIndex(request => request.ProducerId == producerId);
        if (kept >= 0)
        {
            RecordedRequest request = _passedOver[kept];
            _passedOver.RemoveAt(kept);
            return request;
        }

        while (true)
        {
            RecordedRequest request = await _calls.Reader.ReadAsync();
            if (request.ProducerId == producerId)
            {
                return request;
            }

            _passedOver.Add(request);
        }
    }
}

/// <summary>A session's channel that counts its resets.</summary>
internal sealed class FakeTransport : ISessionTransport
{
    private long _epoch;
    private volatile bool _open = true;

    public void Reset()
    {
        Interlocked.Increment(ref _epoch);
        _open = false;
    }

    public bool IsOpen() => _open;

    public long Epoch() => Interlocked.Read(ref _epoch);
}

/// <summary>Every event the actor tells, with the order of the causes and the public statuses.</summary>
internal sealed class Told : IRecoveryEvents
{
    private readonly Channel<ProducerStatusChange> _causes = Channel.CreateUnbounded<ProducerStatusChange>();
    private readonly ConcurrentQueue<ProducerStatusChange> _causeHistory = new();
    private readonly ConcurrentQueue<ProducerStatusChange> _statusHistory = new();
    private readonly ConcurrentQueue<string> _otherHistory = new();
    private readonly Lock _waitLock = new();
    private readonly Dictionary<(long ProducerId, bool Down), List<TaskCompletionSource<ProducerStatusChange>>> _waiters = new();

    /// <summary>Run on the actor's thread after a cause is recorded, for a test that wedges or throws.</summary>
    internal Action<ProducerStatusChange>? OnCause { get; set; }

    /// <summary>Run on the actor's thread after a public status is recorded.</summary>
    internal Action<ProducerStatusChange>? OnStatus { get; set; }

    internal IReadOnlyList<ProducerStatusChange> Causes => _causeHistory.ToArray();

    internal IReadOnlyList<ProducerStatusChange> Statuses => _statusHistory.ToArray();

    internal IReadOnlyList<string> Others => _otherHistory.ToArray();

    public void ProducerStatus(ProducerStatusChange change)
    {
        _statusHistory.Enqueue(change);
        OnStatus?.Invoke(change);
    }

    public void ProducerCause(ProducerStatusChange change)
    {
        _causeHistory.Enqueue(change);
        _causes.Writer.TryWrite(change);
        List<TaskCompletionSource<ProducerStatusChange>>? waiting = null;
        lock (_waitLock)
        {
            if (_waiters.TryGetValue((change.ProducerId, change.Down), out waiting))
            {
                _waiters.Remove((change.ProducerId, change.Down));
            }
        }

        if (waiting != null)
        {
            foreach (var tcs in waiting)
            {
                tcs.TrySetResult(change);
            }
        }

        OnCause?.Invoke(change);
    }

    public void EventRecoveryCompleted(long producerId, URN eventId, long requestId)
        => AddOther($"event recovery {requestId} completed");

    public int UndeliveredCompletions() => 0;

    public void SafetyNetReset(int session, long producerId, long ageMillis)
        => AddOther($"session {session} reset for producer {producerId}");

    public void SafetyNetRequestFailed(int session, long producerId, string reason)
        => AddOther($"session {session} not reset for producer {producerId}: {reason}");

    public void Lagging(int session, bool lagging)
        => AddOther($"session {session}{(lagging ? " lagging" : " caught up")}");

    /// <summary>Drops the causes told so far, so the next one read is one told from now on.</summary>
    internal void ForgetCauses()
    {
        while (_causes.Reader.TryRead(out _))
        {
        }
    }

    internal Task<ProducerStatusChange> NextCauseAsync() => _causes.Reader.ReadAsync().AsTask();

    /// <summary>Completes with the producer's cause once its last cause is the given down flag.</summary>
    internal Task<ProducerStatusChange> WaitForCauseAsync(long producerId, bool down)
    {
        lock (_waitLock)
        {
            ProducerStatusChange? last = null;
            foreach (var change in _causeHistory)
            {
                if (change.ProducerId == producerId)
                {
                    last = change;
                }
            }

            if (last != null && last.Down == down)
            {
                return Task.FromResult(last);
            }

            var tcs = new TaskCompletionSource<ProducerStatusChange>(TaskCreationOptions.RunContinuationsAsynchronously);
            var key = (producerId, down);
            if (!_waiters.TryGetValue(key, out var list))
            {
                list = new List<TaskCompletionSource<ProducerStatusChange>>();
                _waiters[key] = list;
            }

            list.Add(tcs);
            return tcs.Task;
        }
    }

    private void AddOther(string text) => _otherHistory.Enqueue(text);
}

/// <summary>An actor with a clock the test moves, a fake API, the told events and a capturing log.</summary>
internal sealed class ActorHarness : IAsyncDisposable
{
    internal readonly TimeProvider Clock;
    internal readonly FeedClock FeedClock;
    internal readonly ProducersType Producers;
    internal readonly FakeRequests Requests = new();
    internal readonly Told Told = new();
    internal readonly CapturingLogger Log = new();
    internal readonly RecoveryActor Actor;

    internal ActorHarness(
        RecoverySettings? settings = null,
        IReadOnlyList<ProducerDescription>? producerList = null,
        TimeProvider? clock = null,
        int controlCapacity = RecoveryActor.ControlCapacity,
        int sampleCapacity = RecoveryActor.SampleCapacity,
        int issuedKept = RecoveryActor.IssuedKept,
        int requestsPerTurn = RecoveryActor.RequestsPerTurn,
        int samplesPerTurn = RecoveryActor.SamplesPerTurn,
        bool split = false,
        ProducersType? producers = null)
    {
        Clock = clock ?? new HarnessClock(split);
        // split: the monotonic side reads another number than the wall
        FeedClock = split ? FeedClock.Of(Clock) : FeedClock.Following(Clock);
        Producers = producers ?? new ProducersType(producerList ?? Harness.List(4320), Clock);
        Actor = new RecoveryActor(
            Producers,
            settings ?? Harness.Settings(),
            Requests,
            Told,
            FeedClock,
            Log,
            new Random(1),
            controlCapacity,
            sampleCapacity,
            issuedKept,
            requestsPerTurn,
            samplesPerTurn);
    }

    internal long Now() => Clock.GetUtcNow().ToUnixTimeMilliseconds();

    internal ISessionFacts Open(int session, MessageInterest interest, bool takesSnapshotComplete = true)
        => Actor.OpenSession(new SessionInfo(session, interest, takesSnapshotComplete), new FakeTransport());

    internal ISessionFacts Open(SessionInfo info) => Actor.OpenSession(info, new FakeTransport());

    internal void StartUp()
    {
        Actor.Start();
        Actor.Up();
    }

    /// <summary>
    /// Both producers brought up, each by its first recovery, on a session that takes snapshot completes.
    /// The answers of both calls are handled too, which a worker may post late, and nothing waits.
    /// </summary>
    internal async Task BothUpAsync(ISessionFacts session, long behind = 0)
    {
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int answers = 0;
        Action<Fact> hook = Actor.BeforeHandle;
        Actor.BeforeHandle = fact =>
        {
            hook(fact);
            if (fact is Fact.Answered && ++answers == 2)
            {
                answered.TrySetResult();
            }
        };
        long now = Now();
        Actor.Alive(Harness.Pre, now - behind, Stamp.Of(now), true);
        Actor.Alive(Harness.Live, now - behind, Stamp.Of(now), true);
        RecordedRequest first = await Requests.NextAsync().OrHang("a request");
        RecordedRequest second = await Requests.NextAsync().OrHang("a request");
        session.SnapshotComplete(first.ProducerId, first.RequestId);
        session.SnapshotComplete(second.ProducerId, second.RequestId);
        await Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
        await Told.WaitForCauseAsync(Harness.Live, false).OrHang("producer live up");
        await answered.Task.OrHang("both calls answered");
        Actor.BeforeHandle = hook;
        await Actor.Barrier().OrHang("everything handled");
    }

    /// <summary>Posts while the actor is held in a fact of its own, so it finds all of it at once.</summary>
    internal async Task PostedTogetherAsync(Action posts)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        bool held = false;
        Action<Fact> hook = Actor.BeforeHandle;
        Actor.BeforeHandle = fact =>
        {
            if (!held)
            {
                held = true;
                entered.TrySetResult();
                release.Wait(cancellation);
            }

            hook(fact);
        };
        Actor.Up();
        await entered.Task.OrHang("the actor held");
        try
        {
            posts();
        }
        finally
        {
            release.Set();
        }

        await Actor.Barrier().OrHang("everything handled");
        Actor.BeforeHandle = hook;
    }

    public async ValueTask DisposeAsync()
    {
        await Actor.Close().OrHang("the actor's close");
    }
}

/// <summary>A clock that can fail on the next read of the current thread, or on every read once broken.</summary>
internal sealed class FailingTimeProvider : TimeProvider
{
    private readonly TimeProvider _inner;
    private int _armedThreadId = -1;

    internal FailingTimeProvider(TimeProvider inner) => _inner = inner;

    internal volatile bool Broken;

    internal TaskCompletionSource Thrown { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void FailNextOnCurrentThread()
        => Volatile.Write(ref _armedThreadId, Environment.CurrentManagedThreadId);

    public override DateTimeOffset GetUtcNow()
    {
        if (Broken)
        {
            Thrown.TrySetResult();
            throw new InvalidOperationException("a broken ticker");
        }

        int armed = Volatile.Read(ref _armedThreadId);
        if (armed == Environment.CurrentManagedThreadId
            && Interlocked.CompareExchange(ref _armedThreadId, -1, armed) == armed)
        {
            throw new InvalidOperationException("a clock that fails once");
        }

        return _inner.GetUtcNow();
    }

    public override long GetTimestamp() => _inner.GetTimestamp();

    public override long TimestampFrequency => _inner.TimestampFrequency;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        => _inner.CreateTimer(callback, state, dueTime, period);
}
