using System.Collections.Concurrent;
using System.Reflection;
using System.Threading.Channels;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Internal.Rest;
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
    private readonly ConcurrentQueue<RecordedRequest> _recorded = new();
    private readonly Channel<CancellationToken> _checks = Channel.CreateUnbounded<CancellationToken>();
    private readonly List<RecordedRequest> _passedOver = new();
    private int _count;
    private int _checkCount;
    private long _lastSuccessAt;

    internal Func<IOutbox.Call, CancellationToken, Task<RequestOutcome>>? OnSend { get; set; }

    /// <summary>Run on the worker of each check of the credentials; its task is the call's result.</summary>
    internal Func<CancellationToken, Task>? OnCheck { get; set; }

    internal int Count => Volatile.Read(ref _count);

    /// <summary>Every request recorded so far, oldest first.</summary>
    internal IReadOnlyList<RecordedRequest> Recorded => _recorded.ToArray();

    internal int CheckCount => Volatile.Read(ref _checkCount);

    /// <summary>When set, the last success is read from here, as the feed's one record of it.</summary>
    internal LastSuccess? LastSuccess { get; set; }

    public long LastSuccessAt
    {
        get => LastSuccess?.AtMono ?? Interlocked.Read(ref _lastSuccessAt);
        set => Interlocked.Exchange(ref _lastSuccessAt, value);
    }

    public Task<RequestOutcome> SendAsync(IOutbox.Call call, CancellationToken cancellation)
    {
        Interlocked.Increment(ref _count);
        var recorded = new RecordedRequest(call, Thread.CurrentThread.Name);
        _recorded.Enqueue(recorded);
        _calls.Writer.TryWrite(recorded);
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

/// <summary>A session's channel that counts its resets and lets a test fail, delay or break a look at it.</summary>
internal sealed class FakeTransport : ISessionTransport
{
    private readonly TaskCompletionSource _resetCalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _epoch;
    private long _dropped;
    private int _resets;
    private int _resetAttempts;
    private int _lookCalls;
    private volatile bool _open = true;

    /// <summary>How many deliveries the queue holds when a reset drops them.</summary>
    internal long DroppedMessages { get; set; } = 3;

    /// <summary>The dropped count the transport starts with, which only grows.</summary>
    internal long DroppedValue
    {
        get => Interlocked.Read(ref _dropped);
        set => Interlocked.Exchange(ref _dropped, value);
    }

    /// <summary>The epoch the channel reads; each reset adds one.</summary>
    internal long EpochValue
    {
        get => Interlocked.Read(ref _epoch);
        set => Interlocked.Exchange(ref _epoch, value);
    }

    /// <summary>The channel's open state, which a test sets to open it later.</summary>
    internal bool Open
    {
        get => _open;
        set => _open = value;
    }

    /// <summary>What the next reset fails with before it replaces anything; null for nothing.</summary>
    internal Exception? FailWith { get; set; }

    /// <summary>What a reset fails with once it has moved the epoch; null for nothing.</summary>
    internal Exception? FailAfterMoving { get; set; }

    /// <summary>Whether a reset leaves the channel closed, for the transport to open later.</summary>
    internal bool ReopenLater { get; set; }

    /// <summary>How many resets moved the epoch.</summary>
    internal int ResetCount => Volatile.Read(ref _resets);

    /// <summary>How many resets were called, also those that failed.</summary>
    internal int ResetAttempts => Volatile.Read(ref _resetAttempts);

    /// <summary>The name of the thread that ran the last reset.</summary>
    internal string? ResetThread { get; private set; }

    /// <summary>Completes when a reset moves the epoch.</summary>
    internal Task ResetCalled => _resetCalled.Task;

    /// <summary>How many looks at the channel there were.</summary>
    internal int LookCalls => Volatile.Read(ref _lookCalls);

    /// <summary>Returns an exception to throw for a look at the named member ("Epoch", "Dropped", "IsOpen"); null for none.</summary>
    internal Func<string, Exception?>? FailLook { get; set; }

    /// <summary>Called by each look that finds the channel open, before it says so; null for nothing.</summary>
    internal Action? SeenOpen { get; set; }

    public void Reset()
    {
        Interlocked.Increment(ref _resetAttempts);
        Exception? failure = FailWith;
        if (failure != null)
        {
            throw failure;
        }

        ResetThread = Thread.CurrentThread.Name;
        if (ReopenLater)
        {
            _open = false;
        }

        Interlocked.Increment(ref _epoch);
        Interlocked.Add(ref _dropped, DroppedMessages);
        Interlocked.Increment(ref _resets);
        _resetCalled.TrySetResult();
        Exception? late = FailAfterMoving;
        if (late != null)
        {
            throw late;
        }
    }

    public bool IsOpen()
    {
        bool open = _open;
        Look(nameof(IsOpen));
        if (open)
        {
            SeenOpen?.Invoke();
        }

        return open;
    }

    public long Epoch()
    {
        Look(nameof(Epoch));
        return Interlocked.Read(ref _epoch);
    }

    public long Dropped()
    {
        Look(nameof(Dropped));
        return Interlocked.Read(ref _dropped);
    }

    private void Look(string which)
    {
        Interlocked.Increment(ref _lookCalls);
        Exception? failure = FailLook?.Invoke(which);
        if (failure != null)
        {
            throw failure;
        }
    }
}

/// <summary>Every event the actor tells, with the order of the causes and the public statuses.</summary>
internal sealed class Told : IRecoveryEvents
{
    private readonly Channel<ProducerStatusChange> _causes = Channel.CreateUnbounded<ProducerStatusChange>();
    private readonly Channel<string> _others = Channel.CreateUnbounded<string>();
    private readonly ConcurrentQueue<ProducerStatusChange> _causeHistory = new();
    private readonly ConcurrentQueue<ProducerStatusChange> _statusHistory = new();
    private readonly ConcurrentQueue<string> _otherHistory = new();
    private readonly Lock _waitLock = new();
    private readonly Dictionary<(long ProducerId, bool Down), List<TaskCompletionSource<ProducerStatusChange>>> _waiters = new();
    private int _undelivered;
    private Exception? _undeliveredFails;

    /// <summary>What the events sink says it has not delivered of the event recoveries' completions.</summary>
    internal int Undelivered
    {
        get => Volatile.Read(ref _undelivered);
        set => Volatile.Write(ref _undelivered, value);
    }

    /// <summary>What the events sink throws instead of the count, when set.</summary>
    internal Exception? UndeliveredFails
    {
        get => Volatile.Read(ref _undeliveredFails);
        set => Volatile.Write(ref _undeliveredFails, value);
    }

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

    public int UndeliveredCompletions()
    {
        Exception? failure = UndeliveredFails;
        if (failure != null)
        {
            throw failure;
        }

        return Undelivered;
    }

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

    /// <summary>The next event other than a status change, as it is told.</summary>
    internal Task<string> NextOtherAsync() => _others.Reader.ReadAsync().AsTask();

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

    private void AddOther(string text)
    {
        _otherHistory.Enqueue(text);
        _others.Writer.TryWrite(text);
    }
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

    private RecoveryMachine? _machine;

    /// <summary>The machine the actor drives, for a test that reads its state.</summary>
    internal RecoveryMachine Machine => _machine ??= (RecoveryMachine)typeof(RecoveryActor)
        .GetField("_machine", BindingFlags.NonPublic | BindingFlags.Instance)!
        .GetValue(Actor)!;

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

    internal ISessionFacts Open(int session, MessageInterest interest, ISessionTransport transport, bool takesSnapshotComplete = true)
        => Actor.OpenSession(new SessionInfo(session, interest, takesSnapshotComplete), transport);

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
    private int _served;

    internal FailingTimeProvider(TimeProvider inner) => _inner = inner;

    internal volatile bool Broken;

    internal TaskCompletionSource Thrown { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal void FailNextOnCurrentThread() => FailAfterOnCurrentThread(0);

    /// <summary>The read after <paramref name="served"/> more readings of the current thread fails once.</summary>
    internal void FailAfterOnCurrentThread(int served)
    {
        _served = served;
        Volatile.Write(ref _armedThreadId, Environment.CurrentManagedThreadId);
    }

    public override DateTimeOffset GetUtcNow()
    {
        if (Broken)
        {
            Thrown.TrySetResult();
            throw new InvalidOperationException("a broken ticker");
        }

        int armed = Volatile.Read(ref _armedThreadId);
        if (armed == Environment.CurrentManagedThreadId)
        {
            if (_served > 0)
            {
                _served--;
            }
            else if (Interlocked.CompareExchange(ref _armedThreadId, -1, armed) == armed)
            {
                throw new InvalidOperationException("a clock that fails once");
            }
        }

        return _inner.GetUtcNow();
    }

    public override long GetTimestamp() => _inner.GetTimestamp();

    public override long TimestampFrequency => _inner.TimestampFrequency;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        => _inner.CreateTimer(callback, state, dueTime, period);
}

/// <summary>Runs a continuation on the thread that completes the task, as Java's CompletableFuture does.</summary>
internal sealed class InlineScheduler : TaskScheduler
{
    internal static readonly InlineScheduler Instance = new();

    protected override void QueueTask(Task task) => TryExecuteTask(task);

    protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued)
        => TryExecuteTask(task);

    protected override IEnumerable<Task> GetScheduledTasks() => Array.Empty<Task>();
}
