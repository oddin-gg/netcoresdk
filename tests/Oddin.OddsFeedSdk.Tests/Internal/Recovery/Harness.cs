using System.Globalization;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;
using ClockType = Oddin.OddsFeedSdk.Internal.Clock.FeedClock;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// The state machine with a clock the test moves and every output captured: the requests, the
/// resets and the events. The producer list has producer 1, prematch, and producer 2, live, each
/// with a stateful recovery window of three days.
/// </summary>
internal sealed class Harness
{
    internal static readonly DateTimeOffset StartAt = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);
    internal const long Pre = 1;
    internal const long Live = 2;
    internal const int Node = 7;
    internal static readonly URN Match = new("od:match:1");

    private static readonly long[] BothProducerIds = { Pre, Live };

    /// <summary>The wall side; with <see cref="FeedClock"/> it moves together with the monotonic one unless split.</summary>
    internal readonly HarnessClock Clock;

    internal readonly ClockType FeedClock;
    internal readonly RecoverySettings ConfiguredSettings;
    internal readonly ProducersType Producers;
    internal readonly RecoveryCounters Counters = new();
    internal readonly CapturingLogger Log = new();
    internal readonly EventRecoveryStatuses RecoveryStatuses;
    internal readonly List<IOutbox.Call> Calls = new();

    /// <summary>The request ids the machine told the outbox it no longer tracks, in order.</summary>
    internal readonly List<long> Cancelled = new();

    /// <summary>When the API last answered a call with success, monotonic millis; 0 for never.</summary>
    internal long LastSuccessAt { get; set; }

    /// <summary>Whether the outbox takes no request any more, as the actor's once it closes.</summary>
    internal bool OutboxClosed { get; set; }

    /// <summary>How many times the machine asked the outbox to check the credentials.</summary>
    internal int Checks { get; private set; }

    /// <summary>When each check of the credentials was asked for, monotonic millis, in order.</summary>
    internal readonly List<long> CheckTimes = new();

    internal readonly List<int> Resets = new();
    internal readonly List<long> ResetNumbers = new();

    /// <summary>The callers' sources the machine handed to the outbox, answered, in that order.</summary>
    internal readonly List<TaskCompletionSource<EventRecoveryReply>> Replied = new();

    /// <summary>Every status change, with its cause.</summary>
    internal readonly List<ProducerStatusChange> Statuses = new();

    /// <summary>The status changes the public callback fires for: the down flag or the public reason changed.</summary>
    internal readonly List<ProducerStatusChange> PublicStatuses = new();

    internal readonly List<string> Events = new();

    /// <summary>
    /// The event recoveries' completions told so far, and how many of them the test counts as delivered
    /// to the client: what is left is what the events dispatcher still queues.
    /// </summary>
    internal int CompletionsTold { get; set; }

    internal int CompletionsDelivered { get; set; }

    /// <summary>The reasons of the safety net's failed requests, in order: which check cancelled a reset.</summary>
    internal readonly List<string> FailureReasons = new();

    /// <summary>The age each reset made was reported with, millis.</summary>
    internal readonly List<long> ResetAges = new();

    /// <summary>How long the net waits before it resets again, millis, as each of those cancels left it.</summary>
    internal readonly List<long> FailureBackoffs = new();

    /// <summary>The sessions opened, for the alives in their queues.</summary>
    internal readonly List<int> Sessions = new();

    /// <summary>Called with each request as it goes out, before the machine goes on: a test's way to act in between.</summary>
    internal Action<IOutbox.Call> OnRequest = _ => { };

    /// <summary>Called as the machine hands a reset to the outbox, before it goes on: what the machine's state is then.</summary>
    internal Action OnReset = () => { };

    /// <summary>Called as the machine hands an answer to the outbox, before it goes on.</summary>
    internal Action OnReply = () => { };

    internal readonly RecoveryMachine Machine;
    internal readonly IOutbox Outbox;

    private readonly List<Change> _held = new();

    internal Harness()
        : this(Settings())
    {
    }

    internal Harness(RecoverySettings settings)
        : this(settings, false)
    {
    }

    /// <summary>
    /// <paramref name="split"/> whether the monotonic side is a source of its own, starting at another
    /// number than the wall: <see cref="Advance"/> moves both, <see cref="StepWall"/> the wall only and
    /// <see cref="AdvanceMono"/> the monotonic side only. Otherwise the two sides move together and read
    /// the same number.
    /// </summary>
    internal Harness(RecoverySettings settings, bool split)
        : this(settings, split, 4320)
    {
    }

    /// <summary>The default harness, with the outbox the machine gets wrapped by <paramref name="wrapOutbox"/>.</summary>
    internal Harness(Func<IOutbox, IOutbox> wrapOutbox)
        : this(Settings(), false, 4320, wrapOutbox)
    {
    }

    /// <summary>As above, with producers whose stateful recovery window is this many minutes; 0 for none.</summary>
    internal Harness(
        RecoverySettings settings,
        bool split,
        int statefulWindowMinutes,
        Func<IOutbox, IOutbox>? wrapOutbox = null,
        IRecoveryEvents? events = null)
    {
        ConfiguredSettings = settings;
        Clock = new HarnessClock(split);
        FeedClock = split ? ClockType.Of(Clock) : ClockType.Following(Clock);
        Producers = new ProducersType(List(statefulWindowMinutes), Clock);
        RecoveryStatuses = new EventRecoveryStatuses(FeedClock, Counters, new RecoveryLog(Log));
        IOutbox outbox = new HarnessOutbox(this);
        Outbox = wrapOutbox == null ? outbox : wrapOutbox(outbox);
        IRecoveryEvents recorded = events ?? new HarnessEvents(this);
        Machine = new RecoveryMachine(
            Producers,
            settings,
            Outbox,
            recorded,
            FeedClock,
            Counters,
            RecoveryStatuses,
            new Random(42),
            new RecoveryLog(Log));
        // As the actor hands the changes over, but at once: the client's call is the fact.
        Producers.Listen((id, enabled) => Heard(id, enabled, Changed));
    }

    /// <summary>The default harness, reporting its events to <paramref name="events"/>.</summary>
    internal Harness(IRecoveryEvents events)
        : this(Settings(), false, 4320, null, events)
    {
    }

    /// <summary>
    /// A change of a producer's enabled state, as the actor hands it to the machine: the moment it was
    /// made, read before it is, and, once it is, the epoch it raised.
    /// </summary>
    private Action Heard(long id, bool enabled, Action<Change> to)
    {
        var at = FeedClock.Stamp();
        return () => to(new Change(id, enabled, Producers.EnableEpoch(id), at));
    }

    private void Changed(Change change)
    {
        if (change.Enabled)
        {
            Machine.ProducerEnabled(change.Id, change.Epoch, change.At);
        }
        else
        {
            Machine.ProducerDisabled(change.Id, change.Epoch, change.At);
        }
    }

    /// <summary>A change of a producer's enabled state the client made, which the machine has not been told of yet.</summary>
    private sealed record Change(long Id, bool Enabled, long Epoch, Stamp At);

    /// <summary>
    /// From now on the client's changes of a producer's state wait, as their facts wait in the actor's
    /// queue behind the facts posted before them, until <see cref="HandOverChanges"/>.
    /// </summary>
    internal void HoldChanges() => Producers.Listen((id, enabled) => Heard(id, enabled, _held.Add));

    /// <summary>The changes held tells the machine, in the order they were made, and the next ones at once again.</summary>
    internal void HandOverChanges()
    {
        Producers.Listen((id, enabled) => Heard(id, enabled, Changed));
        foreach (var change in _held)
        {
            Changed(change);
        }

        _held.Clear();
    }

    /// <summary>The design's numbers, with the previous SDK's defaults for what the configuration sets.</summary>
    internal static RecoverySettings Settings()
        => new(
            TimeSpan.FromSeconds(20),
            TimeSpan.FromMinutes(360),
            TimeSpan.FromMinutes(5),
            null,
            Node,
            3,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMinutes(10),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromMinutes(2),
            TimeSpan.FromMinutes(1),
            3,
            TimeSpan.FromMinutes(1),
            128,
            TimeSpan.FromSeconds(1));

    /// <summary>The design's numbers, with another maximum inactivity.</summary>
    internal static RecoverySettings Settings(TimeSpan maxInactivity)
        => Settings() with { MaxInactivity = maxInactivity };

    /// <summary>The design's numbers, with other deadlines for a recovery.</summary>
    internal static RecoverySettings Settings(TimeSpan maxRecoveryTime, TimeSpan snapshotCompleteTimeout)
        => Settings() with { MaxRecoveryTime = maxRecoveryTime, SnapshotCompleteTimeout = snapshotCompleteTimeout };

    /// <summary>The design's numbers, with an initial snapshot interval, or null for none.</summary>
    internal static RecoverySettings WithInitialSnapshotInterval(TimeSpan? interval)
        => Settings() with { InitialSnapshotInterval = interval };

    /// <summary>Producer 1, prematch, and producer 2, live, each with this stateful recovery window, in minutes.</summary>
    internal static IReadOnlyList<ProducerDescription> List(int statefulWindowMinutes)
        => new[]
        {
            Producer(Pre, "pre", "prematch", statefulWindowMinutes),
            Producer(Live, "live", "live", statefulWindowMinutes)
        };

    private static ProducerDescription Producer(long id, string name, string scope, int statefulWindowMinutes)
        => new(id, name, name + " feed", "https://api.example.invalid/v1/" + name, true, scope, statefulWindowMinutes);

    internal long Now() => Clock.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>Moves the clock, and ticks the machine once at the end, as the actor does at least once a second.</summary>
    internal void Advance(TimeSpan by)
    {
        MoveClocks(by);
        Machine.Tick();
    }

    /// <summary>Moves the wall clock only, as a step of the system's clock does, and ticks the machine.</summary>
    internal void StepWall(TimeSpan by)
    {
        Clock.StepWall(by);
        Machine.Tick();
    }

    /// <summary>Moves the monotonic clock only, and ticks the machine.</summary>
    internal void AdvanceMono(TimeSpan by)
    {
        Clock.AdvanceMono(by);
        Machine.Tick();
    }

    private void MoveClocks(TimeSpan by) => Clock.Advance(by);

    /// <summary>
    /// Moves the clock second by second, ticking each time, with an alive from both producers every ten
    /// seconds of the clock, on the alive channel and in every session's queue.
    /// </summary>
    internal void RunWithAlives(TimeSpan total)
    {
        var seconds = total.Ticks / TimeSpan.TicksPerSecond;
        for (long second = 1; second <= seconds; second++)
        {
            MoveClocks(TimeSpan.FromSeconds(1));
            if (((Clock.GetUtcNow() - StartAt).Ticks / TimeSpan.TicksPerSecond) % 10 == 0)
            {
                foreach (var producer in BothProducerIds)
                {
                    Alive(producer);
                    foreach (var session in Sessions)
                    {
                        SessionAlive(session, producer);
                    }
                }
            }

            Machine.Tick();
        }
    }

    /// <summary>The feed open, and the transport up with every session's channel bound.</summary>
    internal void Start()
    {
        Machine.Start();
        Machine.ConnectionUp();
    }

    internal void Open(int session, MessageInterest interest) => Open(new SessionInfo(session, interest, true));

    internal void Open(SessionInfo session)
    {
        Sessions.Add(session.Id());
        Machine.SessionOpened(session);
    }

    internal void Close(int session)
    {
        Sessions.Remove(session);
        Machine.SessionClosed(session);
    }

    /// <summary>A subscribed alive generated now, as the alive channel sees it.</summary>
    internal void Alive(long producer) => Machine.Alive(producer, Now(), FeedClock.Stamp(), true);

    internal void Unsubscribed(long producer) => Machine.Alive(producer, Now(), FeedClock.Stamp(), false);

    /// <summary>A session took a live message generated <paramref name="agedBy"/> ago, now.</summary>
    internal void LiveMessage(int session, long producer, TimeSpan agedBy)
        => Machine.Processed(
            session,
            producer,
            Now() - agedBy.Ticks / TimeSpan.TicksPerMillisecond,
            FeedClock.Stamp(),
            0);

    internal void SessionAlive(int session, long producer)
        => Machine.SessionAlive(session, producer, Now(), FeedClock.Stamp(), true);

    /// <summary>
    /// What the producer reports for recovery, once the facts so far have been published, as the actor
    /// publishes them after each.
    /// </summary>
    internal DateTimeOffset? TimestampForRecovery(long producer)
    {
        Machine.PublishResumePoints();
        return Producers.GetProducer(producer)!.GetTimestampForRecovery();
    }

    /// <summary>The producer's snapshot requests so far.</summary>
    internal List<IOutbox.Call.Snapshot> Snapshots(long producer)
        => Calls.OfType<IOutbox.Call.Snapshot>().Where(call => call.ProducerId == producer).ToList();

    internal IOutbox.Call.Snapshot LastSnapshot(long producer)
    {
        var snapshots = Snapshots(producer);
        if (snapshots.Count == 0)
        {
            throw new InvalidOperationException(string.Create(
                CultureInfo.InvariantCulture,
                $"no recovery of producer {producer} was asked for"));
        }

        return snapshots[^1];
    }

    /// <summary>The transport reports the last reset done.</summary>
    internal void ResetDone() => Machine.ResetDone(Resets[^1], ResetNumbers[^1], true);

    /// <summary>The transport reports it could not take the last reset at all.</summary>
    internal void ResetRefused() => Machine.ResetDone(Resets[^1], ResetNumbers[^1], false);

    internal void Accept(IOutbox.Call call) => Accept(call, null);

    internal void Accept(IOutbox.Call call, int? status)
    {
        var outcome = new RequestOutcome.Accepted(status);
        long now = FeedClock.MonoMillis();
        if (call is IOutbox.Call.Event)
        {
            Machine.EventAnswered(call.RequestId, outcome);
        }
        else
        {
            Machine.Answered(call.ProducerId, call.RequestId, outcome, now);
        }
    }

    /// <summary>The request failed with no answer the API gave a status with.</summary>
    internal void Refuse(IOutbox.Call call)
    {
        var outcome = new RequestOutcome.Failed(null, "503");
        long now = FeedClock.MonoMillis();
        if (call is IOutbox.Call.Event)
        {
            Machine.EventAnswered(call.RequestId, outcome);
        }
        else
        {
            Machine.Answered(call.ProducerId, call.RequestId, outcome, now);
        }
    }

    /// <summary>The API answered the request with <paramref name="status"/>, as the transport reports it: a 404 with its range answer.</summary>
    internal void Refuse(IOutbox.Call call, int status) => Refuse(call, status, status == 404);

    /// <summary>
    /// The API limited the pace: no request of the producer before <paramref name="fromNow"/> millis from
    /// now, on the monotonic clock.
    /// </summary>
    internal void RateLimit(IOutbox.Call call, long fromNow)
    {
        long now = FeedClock.MonoMillis();
        long notBefore = fromNow > long.MaxValue - now ? long.MaxValue : now + fromNow;
        var outcome = new RequestOutcome.RateLimited(429, "answered 429", notBefore);
        if (call is IOutbox.Call.Event)
        {
            Machine.EventAnswered(call.RequestId, outcome);
        }
        else
        {
            Machine.Answered(call.ProducerId, call.RequestId, outcome, now);
        }
    }

    /// <summary>The API answered the request with <paramref name="status"/>, and a body that is its range answer when <paramref name="range"/>.</summary>
    internal void Refuse(IOutbox.Call call, int status, bool range)
    {
        long now = FeedClock.MonoMillis();
        RequestOutcome outcome = Refusal(status, range, now);
        if (call is IOutbox.Call.Event)
        {
            Machine.EventAnswered(call.RequestId, outcome);
        }
        else
        {
            Machine.Answered(call.ProducerId, call.RequestId, outcome, now);
        }
    }

    /// <summary>
    /// The outcome a failed request with this status and range answer reaches; a refusal of the
    /// credentials carries <paramref name="atMono"/> as the time the client saw it.
    /// </summary>
    internal static RequestOutcome Refusal(int status, bool range, long atMono)
    {
        var message = string.Create(CultureInfo.InvariantCulture, $"answered {status}");
        if (status == 404 && range)
        {
            return new RequestOutcome.StartRejected(status, message);
        }

        if (status is 401 or 403)
        {
            return new RequestOutcome.CredentialsRejected(status, message, atMono);
        }

        return new RequestOutcome.Failed(status, message);
    }

    /// <summary>The recovery accepted, and its snapshot complete seen by these sessions.</summary>
    internal void Complete(IOutbox.Call call, params int[] sessions)
    {
        Accept(call);
        foreach (var session in sessions)
        {
            Machine.SnapshotComplete(session, call.ProducerId, call.RequestId);
        }
    }

    /// <summary>The producer's status changes so far.</summary>
    internal List<ProducerStatusChange> StatusesOf(long producer)
        => Statuses.Where(change => change.ProducerId == producer).ToList();

    internal ProducerStatusChange? LastStatus(long producer)
    {
        var changes = StatusesOf(producer);
        return changes.Count == 0 ? null : changes[^1];
    }

    /// <summary>One session of <paramref name="interest"/>, started, with the producers' first recoveries complete.</summary>
    internal static Harness UpWith(MessageInterest interest)
    {
        var harness = new Harness();
        harness.Open(1, interest);
        harness.Start();
        harness.BothUp(1);
        return harness;
    }

    /// <summary>Both producers brought up by their first recovery, seen by these sessions.</summary>
    internal void BothUp(params int[] sessions)
    {
        Alive(Pre);
        Alive(Live);
        Complete(LastSnapshot(Pre), sessions);
        Complete(LastSnapshot(Live), sessions);
    }

    internal TaskCompletionSource<EventRecoveryReply> RecoverEvent(long producer) => RecoverEvent(producer, Match);

    internal TaskCompletionSource<EventRecoveryReply> RecoverEvent(long producer, URN eventId)
    {
        var reply = NewReply();
        Machine.RecoverEvent(producer, eventId, false, reply);
        return reply;
    }

    /// <summary>
    /// A continuation with ExecuteSynchronously runs before the completing call returns, as in Java: it reads the
    /// state at the moment the caller is told.
    /// </summary>
    internal static TaskCompletionSource<EventRecoveryReply> NewReply() => new();

    /// <summary>The answer of a reply that must be complete by now: the machine answers on its own thread.</summary>
    internal static EventRecoveryReply Done(TaskCompletionSource<EventRecoveryReply> reply)
    {
        Assert.True(reply.Task.IsCompleted, "answered");
#pragma warning disable VSTHRD002 // The outbox answers the caller at once, on this thread.
        return reply.Task.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
    }

    private sealed class HarnessOutbox : IOutbox
    {
        private readonly Harness _harness;

        internal HarnessOutbox(Harness harness) => _harness = harness;

        public long LastSuccessAt => _harness.LastSuccessAt;

        public void CheckCredentials()
        {
            _harness.Checks++;
            _harness.CheckTimes.Add(_harness.FeedClock.MonoMillis());
        }

        public bool Request(IOutbox.Call call)
        {
            if (_harness.OutboxClosed)
            {
                return false;
            }

            _harness.Calls.Add(call);
            _harness.OnRequest(call);
            return true;
        }

        public void Cancel(long requestId) => _harness.Cancelled.Add(requestId);

        public void Reset(int session, long number)
        {
            _harness.OnReset();
            _harness.Resets.Add(session);
            _harness.ResetNumbers.Add(number);
        }

        public void Reply(TaskCompletionSource<EventRecoveryReply> reply, EventRecoveryReply answer)
        {
            _harness.Replied.Add(reply);
            _harness.OnReply();
            reply.TrySetResult(answer);
        }
    }

    private sealed class HarnessEvents : IRecoveryEvents
    {
        private readonly Harness _harness;

        internal HarnessEvents(Harness harness) => _harness = harness;

        public void ProducerStatus(ProducerStatusChange change) => _harness.PublicStatuses.Add(change);

        public void ProducerCause(ProducerStatusChange change) => _harness.Statuses.Add(change);

        public void EventRecoveryCompleted(long producerId, URN eventId, long requestId)
        {
            _harness.CompletionsTold++;
            _harness.Events.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"event recovery {requestId} of {eventId} completed"));
        }

        public int UndeliveredCompletions() => _harness.CompletionsTold - _harness.CompletionsDelivered;

        public void SafetyNetReset(int session, long producerId, long ageMillis)
        {
            _harness.Events.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"session {session} reset for producer {producerId}"));
            _harness.ResetAges.Add(ageMillis);
        }

        public void SafetyNetRequestFailed(int session, long producerId, string reason)
        {
            _harness.Events.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"session {session} not reset for producer {producerId}"));
            _harness.FailureReasons.Add(reason);
            _harness.FailureBackoffs.Add(_harness.Machine.ResetBackoffLeft(session));
        }

        public void Lagging(int session, bool lagging)
            => _harness.Events.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"session {session}{(lagging ? " lagging" : " caught up")}"));
    }
}
