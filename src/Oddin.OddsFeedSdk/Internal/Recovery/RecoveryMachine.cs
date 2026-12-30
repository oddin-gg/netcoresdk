using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Clock;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>
/// Every producer's recovery state, and the rules that change it: the state machine the recovery
/// actor runs. Each method is one fact, handled to the end before the next; nothing here blocks or
/// calls the client.
/// </summary>
internal sealed class RecoveryMachine
{
    /// <summary>How much of the stateful recovery window's start the safety net keeps clear of before a reset.</summary>
    private static readonly TimeSpan WindowMargin = TimeSpan.FromMinutes(10);

    /// <summary>How far past the stateful recovery window's start a clamped recovery asks from.</summary>
    internal static readonly TimeSpan WindowEdgeMargin = TimeSpan.FromMinutes(1);

    /// <summary>Rejections in a row after which a producer with a stateful window asks for a full snapshot.</summary>
    private const int RejectionsBeforeFullSnapshot = 2;

    /// <summary>Rejections in a row after which a producer with no stateful window asks for a full snapshot.</summary>
    private const int RejectionsBeforeFullSnapshotWithoutWindow = 1;

    /// <summary>How long an alive's offset counts for the stateful recovery window's start, by the monotonic clock.</summary>
    private const long OffsetMinute = 60_000;

    /// <summary>The most offsets a producer keeps for the window's start.</summary>
    internal const int MaxOffsetsKept = 64;

    /// <summary>A sample's age when the producer's clock offset is not known.</summary>
    private const long UnknownAge = long.MinValue;

    /// <summary>No resume point: no session receives the producer, or none was published yet.</summary>
    private const long NoPoint = -1;

    /// <summary>No disabled start: the lane's producer is not disabled, as far as the machine was told.</summary>
    private const long NotDisabled = long.MaxValue;

    /// <summary>How far past the SDK's clock a stamp may lie and still count as a sample of the producer's clock.</summary>
    private const long FarAhead = 86_400_000;

    /// <summary>No sample of the producer's clock yet.</summary>
    private const long NoProjection = long.MinValue;

    /// <summary>The most event recoveries a client may have outstanding at once.</summary>
    internal const int MaxPendingCompletions = 1024;

    /// <summary>The queue epoch of a session's fact told without one.</summary>
    internal const long NewestQueue = long.MaxValue;

    /// <summary>How many maximum inactivities apart a producer's delay recoveries go out at the most.</summary>
    internal const long DelayRecoveryEvery = 3;

    /// <summary>The most completions' jumps a lane keeps while its session settles nothing.</summary>
    internal const int MaxJumps = 8;

    /// <summary>How many of a producer's recoveries that ended without completing are remembered.</summary>
    private const int EndedRemembered = 8;

    internal readonly ProducersType _producers;
    internal readonly RecoverySettings _settings;
    internal readonly IOutbox _outbox;
    internal readonly IRecoveryEvents _events;
    internal readonly FeedClock _clock;
    internal readonly RecoveryCounters _counters;
    internal readonly EventRecoveryStatuses _statuses;
    internal readonly Random _random;

    internal RecoveryMachine(
        ProducersType producers,
        RecoverySettings settings,
        IOutbox outbox,
        IRecoveryEvents events,
        FeedClock clock,
        RecoveryCounters counters,
        EventRecoveryStatuses statuses,
        Random random)
    {
        _producers = producers;
        _settings = settings;
        _outbox = outbox;
        _events = events;
        _clock = clock;
        _counters = counters;
        _statuses = statuses;
        _random = random;
    }

    internal int CompletionCapacity
    {
        get => throw new NotImplementedException();
        set => throw new NotImplementedException();
    }

    internal Func<long, bool> EnabledView
    {
        get => throw new NotImplementedException();
        set => throw new NotImplementedException();
    }

    // ---- the lifecycle

    internal void SessionOpened(SessionInfo info) => throw new NotImplementedException();

    internal void SessionClosed(int id) => throw new NotImplementedException();

    internal void Start(Stamp at) => throw new NotImplementedException();

    internal void Start() => throw new NotImplementedException();

    internal void Closing() => throw new NotImplementedException();

    internal bool ClosingBegun() => throw new NotImplementedException();

    internal void QuietLanesAtClose() => throw new NotImplementedException();

    internal void SampleAtClose(
        int id, long producerId, long generatedAt, Stamp taken, long queueEpoch, long requestId)
        => throw new NotImplementedException();

    internal void QuietStartsWithAlive(long producerId, long received, IDictionary<long, long> backTo)
        => throw new NotImplementedException();

    internal void LostAtClose(int id, IDictionary<long, long> backTo) => throw new NotImplementedException();

    internal void ConnectionLostAtClose(IDictionary<long, long> backTo) => throw new NotImplementedException();

    internal void UnhandledAtClose(IDictionary<long, long> backTo) => throw new NotImplementedException();

    internal void Close() => throw new NotImplementedException();

    // ---- the transport

    internal void ConnectionDown() => throw new NotImplementedException();

    internal void ConnectionUp() => throw new NotImplementedException();

    internal void ChannelLost(int id, long queueEpoch) => throw new NotImplementedException();

    internal void ChannelLost(int id) => throw new NotImplementedException();

    internal void ChannelReopened(int id, long queueEpoch) => throw new NotImplementedException();

    internal void ChannelReopened(int id) => throw new NotImplementedException();

    internal void ResetDone(int id, long number, bool replaced, long ended, long queueEpoch)
        => throw new NotImplementedException();

    internal void ResetDone(int id, long number, bool replaced) => throw new NotImplementedException();

    // ---- alives and the clock

    internal void Alive(long producerId, long generatedAt, long markAt, Stamp received, bool subscribed, long epoch)
        => throw new NotImplementedException();

    internal void Alive(long producerId, long generatedAt, long markAt, Stamp received, bool subscribed)
        => throw new NotImplementedException();

    internal void OffsetSeen(long producerId, long generatedAt, Stamp received)
        => throw new NotImplementedException();

    internal void Alive(long producerId, long generatedAt, Stamp received, bool subscribed)
        => throw new NotImplementedException();

    internal void ClockSeen(long producerId, long generatedAt, long markAt, Stamp received, long epoch)
        => throw new NotImplementedException();

    // ---- session facts

    internal void Processed(
        int id, long producerId, long generatedAt, long markAt, Stamp taken, long queueEpoch, long requestId,
        long done)
        => throw new NotImplementedException();

    internal void Processed(
        int id, long producerId, long generatedAt, long markAt, Stamp taken, long queueEpoch, long requestId)
        => throw new NotImplementedException();

    internal void Processed(
        int id, long producerId, long generatedAt, long markAt, Stamp taken, long requestId)
        => throw new NotImplementedException();

    internal void Processed(int id, long producerId, long generatedAt, Stamp taken, long requestId)
        => throw new NotImplementedException();

    internal void SessionAlive(
        int id, long producerId, long generatedAt, long markAt, Stamp taken, long queueEpoch, bool subscribed)
        => throw new NotImplementedException();

    internal void SessionAlive(
        int id, long producerId, long generatedAt, long markAt, Stamp taken, bool subscribed)
        => throw new NotImplementedException();

    internal void SessionAlive(int id, long producerId, long generatedAt, Stamp taken, bool subscribed)
        => throw new NotImplementedException();

    internal void SnapshotComplete(int id, long producerId, long requestId, long queueEpoch)
        => throw new NotImplementedException();

    internal void SnapshotComplete(int id, long producerId, long requestId) => throw new NotImplementedException();

    internal void RecoveryDiscarded(int id, long producerId, long requestId, bool eventRecovery)
        => throw new NotImplementedException();

    internal void RecoveryDiscarded(int id, long producerId, long requestId)
        => throw new NotImplementedException();

    internal void DiscardedAtClose(long producerId, long requestId) => throw new NotImplementedException();

    // ---- producer state and answers

    internal void ProducerDisabled(long producerId, long epoch, Stamp at) => throw new NotImplementedException();

    internal void ProducerEnabled(long producerId, long epoch, Stamp at) => throw new NotImplementedException();

    internal long StateEpoch(long producerId) => throw new NotImplementedException();

    internal void ProducerDisabled(long producerId) => throw new NotImplementedException();

    internal void ProducerEnabled(long producerId) => throw new NotImplementedException();

    internal void Answered(long requestId, RequestOutcome outcome) => throw new NotImplementedException();

    internal void RecoverEvent(long producerId, URN eventId, bool stateful, TaskCompletionSource<long?> reply)
        => throw new NotImplementedException();

    internal int PendingCompletions() => throw new NotImplementedException();

    internal void Tick() => throw new NotImplementedException();

    internal static long Edge(long window) => throw new NotImplementedException();

    internal void PublishResumePoints() => throw new NotImplementedException();

    // ---- what is read for tests and for health

    internal bool InFlight(long requestId) => throw new NotImplementedException();

    internal bool Lagging(int id) => throw new NotImplementedException();

    internal long ResetBackoffLeft(int id) => throw new NotImplementedException();

    internal long InFlightRecovery(long producerId) => throw new NotImplementedException();

    internal long Checkpoint(int id, long producerId) => throw new NotImplementedException();

    internal bool Refused(long producerId) => throw new NotImplementedException();

    internal int OffsetsKept(long producerId) => throw new NotImplementedException();

    internal long GapFrom(int id, long producerId) => throw new NotImplementedException();

    internal long GapRepeat(int id, long producerId) => throw new NotImplementedException();

    internal bool GapDropped(int id, long producerId) => throw new NotImplementedException();

    internal long? LateFrom(int id, long producerId) => throw new NotImplementedException();

    internal long? LateRepeat(int id, long producerId) => throw new NotImplementedException();

    internal bool GenuinelyLate(int id, long producerId) => throw new NotImplementedException();

    internal bool DelayGapOnly(int id, long producerId) => throw new NotImplementedException();

    internal bool DelayGap(int id, long producerId) => throw new NotImplementedException();

    internal bool Delayed(long producerId) => throw new NotImplementedException();

    internal long DelayNotBefore(long producerId) => throw new NotImplementedException();

    internal int ReplayEpisodes(int id) => throw new NotImplementedException();

    /// <summary>What recoveries asked from, each on its own, ascending.</summary>
    internal sealed class Starts
    {
        /// <summary>More than a lane's queue holds the recoveries of, but for a flood.</summary>
        private const int Kept = 8;

        internal static readonly Starts None = new();

        private Starts()
        {
        }

        internal static Starts Of(long start) => throw new NotImplementedException();

        internal Starts With(long start) => throw new NotImplementedException();

        internal Starts With(Starts more) => throw new NotImplementedException();

        /// <summary>Whether one of them is a full snapshot, 0.</summary>
        internal bool FullSnapshot() => throw new NotImplementedException();

        /// <summary>The earliest at or after <paramref name="floor"/>; <see cref="long.MaxValue"/> for none.</summary>
        internal long EarliestFrom(long floor) => throw new NotImplementedException();
    }
}
