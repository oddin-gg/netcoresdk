using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Sessions;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>
/// Every producer's recovery state, and the rules that change it: the state machine the recovery
/// actor runs. Each method is one fact, handled to the end before the next; nothing here blocks or
/// calls the client.
/// </summary>
internal sealed partial class RecoveryMachine
{
    /// <summary>How much of the stateful recovery window's start the safety net keeps clear of before a reset.</summary>
    private static readonly TimeSpan WindowMargin = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How far past the stateful recovery window's start a recovery asks from: an alive delayed in transit
    /// makes the earliest clock of the minute read early by its delay, so a start at the window's very edge
    /// by that clock would lie before the API's window, and be refused.
    /// </summary>
    internal static readonly TimeSpan WindowEdgeMargin = TimeSpan.FromMinutes(1);

    /// <summary>The latest start a request can carry, in epoch millis.</summary>
    private static readonly long LatestInstant = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    /// <summary>
    /// The rejections in a row of a request that asks from a start (<see cref="Track.Rejections"/>) after which a producer
    /// with a stateful window asks for a full snapshot: a start further on would be rejected again as often as not, as
    /// the API's range is not known.
    /// </summary>
    private const int RejectionsBeforeFullSnapshot = 2;

    /// <summary>
    /// The rejections in a row after which a producer with no stateful window asks for a full snapshot: the first, as
    /// it has no window to count back from and the API's range is not known.
    /// </summary>
    private const int RejectionsBeforeFullSnapshotWithoutWindow = 1;

    /// <summary>
    /// How long an alive's offset counts for the stateful recovery window's start, by the monotonic clock:
    /// the minute the alive dispatcher keeps the offsets for its marks.
    /// </summary>
    private const long OffsetMinute = 60_000;

    /// <summary>
    /// The most offsets a producer keeps for the window's start, as the alive dispatcher keeps at most; the
    /// actor tells no more of one slot's alives.
    /// </summary>
    internal const int MaxOffsetsKept = 64;

    /// <summary>A sample's age when the producer's clock offset is not known.</summary>
    private const long UnknownAge = long.MinValue;

    /// <summary>No resume point: no session receives the producer, or none was published yet.</summary>
    private const long NoPoint = -1;

    /// <summary>No disabled start: the lane's producer is not disabled, as far as the machine was told.</summary>
    private const long NotDisabled = long.MaxValue;

    /// <summary>
    /// How far past the SDK's clock a stamp may lie and still count as a sample of the producer's clock, or
    /// pass the mark of a completed recovery: a day. Beyond, it is a bad value, not a clock: as a sample it
    /// would lengthen every hold from then on, and passing marks it would release every hold.
    /// </summary>
    private const long FarAhead = 86_400_000;

    /// <summary>No sample of the producer's clock yet: see <see cref="Track.Projection"/>.</summary>
    private const long NoProjection = long.MinValue;

    /// <summary>The most event recoveries a client may have outstanding at once.</summary>
    internal const int MaxPendingCompletions = 1024;

    /// <summary>
    /// The queue epoch of a session's fact told without one: later than any queue, so the fact is always of
    /// the session's current queue, as every fact was before facts carried their queue's epoch.
    /// </summary>
    internal const long NewestQueue = long.MaxValue;

    /// <summary>
    /// How many maximum inactivities apart a producer's recoveries of what lateness may have dropped go out
    /// at the most: one per interval, whatever became of the last.
    /// </summary>
    internal const long DelayRecoveryEvery = 3;

    /// <summary>The most completions' jumps a lane keeps while its session settles nothing.</summary>
    internal const int MaxJumps = 8;

    /// <summary>
    /// How many of a producer's recoveries that ended without completing are remembered: each sends a
    /// snapshot of its own at most, so the traffic that puts off a deadline stays bounded.
    /// </summary>
    private const int EndedRemembered = 8;

    internal readonly ProducersType _producers;
    internal readonly RecoverySettings _settings;
    internal readonly IOutbox _outbox;
    internal readonly IRecoveryEvents _events;
    internal readonly FeedClock _clock;
    internal readonly RecoveryCounters _counters;
    internal readonly EventRecoveryStatuses _statuses;
    internal readonly Random _random;
    private readonly RecoveryLog _log;
    private readonly RequestIds _ids;

    /// <summary>
    /// Whether a producer is enabled, as the client's producer manager says: a client's thread can change it
    /// between two readings. A test's hook, to change it between two.
    /// </summary>
    private Func<long, bool> _enabledView;

    /// <summary>Every producer of the producer list, in its order.</summary>
    private readonly OrderedDictionary<long, Track> _tracks = new();

    private readonly OrderedDictionary<int, SessionState> _sessions = new();

    /// <summary>In the order they were sent, so what ends in one step ends in that order.</summary>
    private readonly OrderedDictionary<long, EventRecovery> _eventRecoveries = new();

    /// <summary>Event recoveries asked for while a session that would receive them was being reset.</summary>
    private readonly List<DeferredEvent> _deferred = new();

    /// <summary>A test's hook: <see cref="MaxPendingCompletions"/>, which a test lowers rather than make a thousand requests.</summary>
    private int _completionCapacity = MaxPendingCompletions;

    /// <summary>The API's refusals of event recoveries.</summary>
    private readonly Throttle _refusedByApi = new();

    /// <summary>The event recoveries refused for want of room for their completions.</summary>
    private readonly Throttle _refusedForCompletions = new();

    /// <summary>The deferred event recoveries that expired while a reset they waited for never ended.</summary>
    private readonly Throttle _expiredDeferred = new();

    /// <summary>The event recoveries refused because no session can receive the event.</summary>
    private readonly Throttle _refusedForNoReceiver = new();

    private bool _started;

    /// <summary>
    /// Whether the feed is closing: from then on a resume point is published only when it goes back,
    /// so sessions closing one by one at shutdown cannot carry it past what one of them had left.
    /// </summary>
    private bool _closing;

    /// <summary>Whether <see cref="Close"/> has run: a second one does nothing more.</summary>
    private bool _closed;

    private long _startedAt;

    /// <summary>Whether the transport has reported its connection up, with every session's channel bound.</summary>
    private bool _connected;

    /// <summary>The number of the last gap opened; a recovery covers the gaps up to the number at its start.</summary>
    private long _gapSeq;

    /// <summary>The number of the last request sent: the order requests were sent in.</summary>
    private long _sentSeq;

    /// <summary>The number of the last reset the safety net set out to make.</summary>
    private long _resetSeq;

    /// <summary>
    /// When a check of the credentials was last asked for, on the monotonic clock; 0 before the first.
    /// The actor skips a check while the last one still runs.
    /// </summary>
    private long _checkedAt;

    internal RecoveryMachine(
        ProducersType producers,
        RecoverySettings settings,
        IOutbox outbox,
        IRecoveryEvents events,
        FeedClock clock,
        RecoveryCounters counters,
        EventRecoveryStatuses statuses,
        Random random,
        RecoveryLog log)
    {
        _producers = producers;
        _enabledView = producers.IsProducerEnabled;
        _settings = settings;
        _outbox = outbox;
        _events = events;
        _clock = clock;
        _counters = counters;
        _statuses = statuses;
        _random = random;
        _log = log;
        _ids = new RequestIds(random);
        foreach (var producer in producers.Descriptions)
        {
            var track = new Track(producer, ProducersType.Scopes(producer.Scopes), Millis(settings.AliveInterval));
            // the changes made before are in it; the actor posts each one made from now on
            track.StateEpoch = producers.EnableEpoch(producer.Id);
            _tracks.Add(producer.Id, track);
        }
    }

    internal int CompletionCapacity
    {
        get => _completionCapacity;
        set => _completionCapacity = value;
    }

    internal Func<long, bool> EnabledView
    {
        get => _enabledView;
        set => _enabledView = value;
    }

    // ---- the lifecycle

    /// <summary>
    /// A session, before or after <see cref="Start()"/>. One that opens later has nothing from before
    /// it opened: it starts from the producer's recovery point now, and asks for a recovery.
    /// </summary>
    internal void SessionOpened(SessionInfo info)
    {
        if (_sessions.ContainsKey(info.Id()))
        {
            _log.SessionOpenedTwice(info.Id());
            return;
        }

        var session = new SessionState(info);
        long mono = Mono();
        // a client's alive-only session receives no producer's messages: no lane, so its channel's
        // loss and its pace take no producer down, and no recovery waits for its snapshot complete
        bool receives = info.Interest().MessageInterestType != MessageInterestType.SystemAlive;
        foreach (Track track in _tracks.Values)
        {
            if (receives && info.Interest().IsProducerInScope(track.Scopes))
            {
                var lane = new Lane();
                if (_started)
                {
                    Gap gap = OpenGap(null, RecoveryPoint(track), false);
                    lane.LaneGap = gap;
                    lane.Checkpoint = gap.From;
                }

                session.Lanes.Add(track.Id, lane);
            }
        }

        _sessions.Add(info.Id(), session);
        if (_started)
        {
            foreach (long producerId in session.Lanes.Keys)
            {
                Track track = TrackOf(producerId);
                MarkDown(track, StatusCause.SessionOpened);
                MaybeRequest(track, mono);
            }
        }
    }

    /// <summary>
    /// A session closed: it leaves the checkpoints and the completions at once, so a recovery that
    /// waited only for it completes. Once the feed is <see cref="Closing()"/>, which is when the sessions
    /// close, it leaves the checkpoints only: a recovery or an event recovery it was waiting for has
    /// not completed - an event recovery fails as the machine closes - and no producer is up for it.
    /// </summary>
    internal void SessionClosed(int id)
    {
        if (!_sessions.Remove(id, out var session) || _closing)
        {
            return;
        }

        long mono = Mono();
        foreach (long producerId in session.Lanes.Keys)
        {
            Track track = TrackOf(producerId);
            Active? active = track.ActiveRecovery;
            if (active != null && active.Awaited.Remove(id))
            {
                bool seenAny = active.Seen.Count > 0;
                active.Seen.Remove(id);
                // a snapshot complete stands for the API's acceptance; with none seen, and none left
                // to wait for, the API's answer decides
                if (active.Seen.IsSupersetOf(active.Awaited) && (active.Accepted || seenAny))
                {
                    Complete(track, active, mono, true);
                }
            }
            else if (active == null)
            {
                UpIfNothingMissing(track);
            }
        }

        ReleaseDeferred();
        foreach (EventRecovery recovery in new List<EventRecovery>(_eventRecoveries.Values))
        {
            bool receiver = recovery.Receivers.Remove(id);
            if (receiver && recovery.Receivers.Count == 0 && !recovery.SawComplete)
            {
                // no session is left that can receive the event, and none took its snapshot complete: nothing will
                // say it arrived. One a session of it took ends as it does when the sessions awaited have left
                ReceiversGone(recovery);
            }
            else if (recovery.Awaited.Remove(id))
            {
                bool seenAny = recovery.Seen.Count > 0;
                recovery.Seen.Remove(id);
                bool answered = recovery.Reply == null;
                if (recovery.Seen.IsSupersetOf(recovery.Awaited) && (answered || seenAny))
                {
                    AwaitsNoMore(recovery);
                }
            }
        }
    }

    /// <summary>
    /// The feed is open: every session misses everything before now, from the recovery point the
    /// client set, or from nothing - a full snapshot. Each producer asks at its first alive, as in
    /// the Java SDK 0.0.x, once the transport has reported its first <see cref="ConnectionUp"/>.
    ///
    /// <para>
    /// A gap a session's lane got before - from a loss told before the start - is replaced, not joined:
    /// nothing was received before the start, so there is nothing more to miss than the seed says, and
    /// joining it at the checkpoint 0 it started from would ask for a full snapshot.
    /// </para>
    /// </summary>
    internal void Start(Stamp at)
    {
        if (_started)
        {
            return;
        }

        _started = true;
        _startedAt = Mono();
        foreach (SessionState session in _sessions.Values)
        {
            foreach (var entry in session.Lanes)
            {
                Lane lane = entry.Value;
                Gap gap = OpenGap(null, Seed(TrackOf(entry.Key)), false);
                lane.LaneGap = gap;
                // the start it got - an initial interval counted back from now, say - is where a
                // later loss starts too, while the session has processed nothing to move it
                lane.Checkpoint = gap.From;
            }
        }

        foreach (Track track in _tracks.Values)
        {
            // counted back from the start's stamp, as GapStart counts from now
            TimeSpan? initial = _settings.InitialSnapshotInterval;
            track.ColdStart = initial == null ? 0 : at.Wall - Millis(initial.Value);
            if (track.LastAliveAt == 0 && !_producers.EnabledIn(track.Id, track.StateEpoch))
            {
                // disabled before the start, as far as the machine was told, or since, with the fact to come: what
                // it sends from the start is dropped until the enable, and its first alive, which comes after,
                // places the start on its clock. The start as the feed made it, before its transport opened, not
                // as the actor handles it: the actor may be far behind, and the sessions dropping meanwhile
                track.DisabledClock = at;
            }
        }
    }

    /// <summary>The feed is open now: see <see cref="Start(Stamp)"/>.</summary>
    internal void Start() => Start(_clock.Stamp());

    /// <summary>
    /// The feed has begun to close: from now on the published resume points only go back. A session
    /// that closes takes its checkpoint out of the point; at shutdown that would move the point past
    /// its unprocessed messages, and the point the client persists would depend on the order the
    /// sessions close in. A gap opened meanwhile still takes the point back.
    ///
    /// <para>
    /// A lane that has turned quiet since the last look at the clock keeps where it was late from, as that look
    /// would have kept it (<see cref="QuietLanesAtClose"/>): the next look comes after the close, and a session's closure
    /// would take the lane, and its late start, with it.
    /// </para>
    /// </summary>
    internal void Closing()
    {
        _closing = true;
        QuietLanesAtClose();
    }

    /// <summary>Whether the feed has begun to close (<see cref="Closing()"/>).</summary>
    internal bool ClosingBegun() => _closing;

    /// <summary>
    /// Once the feed is closing, each lane that has turned quiet - it took nothing for longer than the maximum
    /// inactivity while its producer's alives say it sends - keeps where it was late from, as the tick's look would
    /// (<see cref="CheckDelay"/>). The actor looks again after each essential fact it handles from then on: a fresh alive
    /// among them makes a lane quiet that the stale alives before it did not, and a session's closure after it would
    /// take the lane away. Nothing while the feed runs: the tick looks then.
    /// </summary>
    internal void QuietLanesAtClose()
    {
        if (!_closing)
        {
            return;
        }

        long mono = Mono();
        foreach (Track track in _tracks.Values)
        {
            if (!EnabledAsHeard(track))
            {
                continue;
            }

            foreach (SessionState session in _sessions.Values)
            {
                Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
                if (lane != null && Bound(session) && Quiet(track, lane, mono))
                {
                    LateWhileQuiet(session, track, lane, mono);
                }
            }
        }
    }

    /// <summary>
    /// A sample the actor still held as it closed, not handled: a late live delivery or alive of the session's current
    /// queue is a start of its lane, judged as <see cref="Processed(int, long, long, long, Stamp, long, long, long)"/> and
    /// <see cref="SessionAlive(int, long, long, long, Stamp, long, bool)"/> judge it, so the point
    /// published does not pass what the queue may have dropped before it. It moves no checkpoint; where the lane held
    /// from when it was taken accounts for a completion handled ahead of it. A replayed message says nothing of the
    /// queue's delay.
    ///
    /// <para>
    /// With the producer's clock offset lapsed the sample has no age, and an alive still queued, which the actor
    /// handles after the samples are read, would give it one. It keeps its start all the same: a start kept for a
    /// sample that was on time costs a repeat at the restart, and one not kept for a late one skips what its queue may
    /// have dropped.
    /// </para>
    /// </summary>
    internal void SampleAtClose(
        int id, long producerId, long generatedAt, Stamp taken, long queueEpoch, long requestId)
    {
        SessionState? session = _sessions.GetValueOrDefault(id);
        Track? track = Known(producerId);
        Lane? lane = session == null || track == null ? null : session.Lanes.GetValueOrDefault(producerId);
        if (session != null
            && track != null
            && lane != null
            && requestId == 0
            && generatedAt > 0
            && Current(session, queueEpoch))
        {
            long from = StartAt(lane, taken.Mono);
            long repeat = RepeatAt(lane, taken.Mono);
            Starts asked = HeldAsked(lane);
            if (OffsetFresh(track, Mono()))
            {
                Judge(
                    session,
                    lane,
                    track,
                    taken.Wall - generatedAt - OffsetAt(track, taken),
                    taken.Mono,
                    from,
                    repeat,
                    asked);
            }
            else
            {
                LateFound(track, lane, from, repeat, asked, taken.Mono, false);
            }
        }
    }

    /// <summary>
    /// Where an alive of the producer left unhandled at the close, received at <paramref name="received"/> on the monotonic
    /// clock, would make each of its lanes late from were it handled now: a lane it makes quiet, silent for longer than
    /// the limit since <see cref="SilentFrom"/>, is late from where it held from at its last take (<see
    /// cref="QuietLanesAtClose"/>). The earliest goes into <paramref name="backTo"/>.
    /// </summary>
    internal void QuietStartsWithAlive(long producerId, long received, IDictionary<long, long> backTo)
    {
        Track? track = Known(producerId);
        long mono = Mono();
        long limit = Millis(_settings.MaxInactivity);
        if (track == null || !EnabledAsHeard(track) || mono - received > limit)
        {
            return;
        }

        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(producerId);
            if (lane != null && Bound(session) && lane.LastAt != 0 && mono - SilentFrom(track, lane) > limit)
            {
                MergeInto(backTo, producerId, Math.Min(StartAt(lane, lane.LastAt), RepeatAt(lane, lane.LastAt)));
            }
        }
    }

    /// <summary>
    /// Where a loss of the session's queue left unhandled at the close would open each of its lanes' gaps (<see
    /// cref="LostFrom"/>), into <paramref name="backTo"/>: before the published point when a completion has moved a checkpoint past
    /// a delivery not handled yet, or a lane was late.
    /// </summary>
    internal void LostAtClose(int id, IDictionary<long, long> backTo)
    {
        SessionState? session = _sessions.GetValueOrDefault(id);
        if (session == null)
        {
            return;
        }

        foreach (var entry in session.Lanes)
        {
            MergeInto(backTo, entry.Key, LostFrom(TrackOf(entry.Key), session, entry.Value));
        }
    }

    /// <summary><see cref="LostAtClose"/> for every session: a lost connection left unhandled at the close lost every queue.</summary>
    internal void ConnectionLostAtClose(IDictionary<long, long> backTo)
    {
        foreach (int id in _sessions.Keys)
        {
            LostAtClose(id, backTo);
        }
    }

    /// <summary>
    /// The actor closed with facts still queued, not handled: each published resume point goes back
    /// to its producer's last subscribed alive, or, without one, to the start a cold start asks from: 0,
    /// a full snapshot, with no initial snapshot interval, or that interval counted back from the feed's
    /// start (<see cref="Track.ColdStart"/>). With an interval 0 is not a full snapshot to a restart but a cold
    /// start of its own, the interval back from its now, which would skip what lies between the point the
    /// producer had and that start. It also goes back to where the facts left could have taken it further
    /// (<paramref name="backTo"/>, by producer): a lane an alive left makes quiet (<see cref="QuietStartsWithAlive"/>), and a
    /// lost queue or connection (<see cref="LostAtClose"/>). An unsubscribed alive opens its gap from the last
    /// subscribed alive, or, with none, from the producer's first alive; the actor works that start out with
    /// <see cref="ProducerGapStartsWithAlive"/> and passes it in <paramref name="backTo"/>, so the point goes back to it
    /// even when the producer's clock runs behind by more than the initial snapshot interval and the cold start lies
    /// after the gap's start. A discard of a recovery's
    /// messages the actor hands to <see cref="DiscardedAtClose(long, long)"/> before this. A session
    /// opened among them starts from the point there is or that alive; a reset done opened its lanes' gaps from
    /// where its loss starts already as it was made, and its session took no completion since; the rest move
    /// nothing back. So the point is never
    /// ahead of what a fact left could have needed; and it only goes back, as every point does once the feed
    /// is closing. A producer that owes a full snapshot (<see cref="OwesFullSnapshot"/>) goes back to the
    /// point <see cref="OwedPoint"/> gives: 0, a full snapshot, or, with an initial snapshot interval, the
    /// point itself.
    /// </summary>
    internal void UnhandledAtClose(IDictionary<long, long> backTo)
    {
        foreach (Track track in _tracks.Values)
        {
            // NO_POINT is below any point, so a producer with nothing published - the feed never
            // started, or no session received it, and nothing was processed - keeps the client's start
            long floor = Math.Min(track.Published, track.SafePoint > 0 ? track.SafePoint : track.ColdStart);
            if (backTo.TryGetValue(track.Id, out long back))
            {
                floor = Math.Min(floor, back);
            }

            if (floor != NoPoint && OwesFullSnapshot(track))
            {
                floor = OwedPoint(floor);
            }

            if (floor != track.Published)
            {
                string fromText = floor == 0 ? "a full snapshot" : InstantText(floor);
                _log.UnhandledAtClose(track.Id, fromText);
                track.Published = floor;
                _producers.SetResumePoint(track.Id, floor);
            }
        }
    }

    /// <summary>
    /// The feed is closing: a caller still waiting for an event recovery's API answer hears that it failed, one
    /// waiting for a session's channel hears a refusal, an HTTP success handled during shutdown can still have
    /// returned its request id, and the event recoveries still in flight have failed. The calls of every request still in
    /// flight are cancelled, a producer's recovery too: the client may stay open after the machine.
    /// </summary>
    internal void Close()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        foreach (Track track in _tracks.Values)
        {
            // a producer recovery's call may wait to retry on a worker, and the client may outlive the actor
            Active? active = track.ActiveRecovery;
            if (active != null)
            {
                _outbox.Cancel(active.RequestId);
            }
        }

        var failed = new EventRecoveryReply.Failed(EventRecoveryStatuses.FeedClosed, null);
        var waitingReplies = new List<TaskCompletionSource<EventRecoveryReply>>();
        foreach (EventRecovery recovery in new List<EventRecovery>(_eventRecoveries.Values))
        {
            if (recovery.Reply != null)
            {
                waitingReplies.Add(recovery.Reply);
                recovery.Reply = null;
            }

            End(recovery, EventRecoveryStatus.State.Failed, EventRecoveryStatuses.FeedClosed, failed);
        }

        // only now: who hears of one that failed finds every other one ended too
        foreach (TaskCompletionSource<EventRecoveryReply> reply in waitingReplies)
        {
            _outbox.Reply(reply, failed);
        }

        foreach (DeferredEvent waiting in _deferred)
        {
            _outbox.Reply(waiting.Reply, new EventRecoveryReply.Refused("the recovery actor is closed"));
        }

        _deferred.Clear();
    }

    /// <summary>Puts <paramref name="point"/> into <paramref name="backTo"/>, keeping the earlier of the two.</summary>
    private static void MergeInto(IDictionary<long, long> backTo, long producerId, long point)
    {
        if (backTo.TryGetValue(producerId, out long earlier))
        {
            backTo[producerId] = Math.Min(earlier, point);
        }
        else
        {
            backTo[producerId] = point;
        }
    }

    // ---- the transport

    /// <summary>
    /// The connection is gone, and every queue with what it held: each session misses everything
    /// after its checkpoint, or after where a recovery began it may still have held, and the
    /// recoveries in flight lose their snapshots.
    /// </summary>
    internal void ConnectionDown()
    {
        _connected = false;
        long mono = Mono();
        foreach (Track track in _tracks.Values)
        {
            if (track.ActiveRecovery != null)
            {
                GiveUp(track, mono, "its snapshot went with the connection", true);
            }
        }

        foreach (SessionState session in _sessions.Values)
        {
            session.Pending = null;
            // every queue the session had is gone: the newest the machine was told bound is the last of them
            session.DeadQueueEpoch = Math.Max(session.DeadQueueEpoch, session.QueueEpoch);
            foreach (var entry in session.Lanes)
            {
                Lose(TrackOf(entry.Key), session, entry.Value, session.QueueEpoch);
            }
        }

        GiveUpEvents(null);
        foreach (Track track in _tracks.Values)
        {
            if (Receivers(track) > 0)
            {
                MarkDown(track, StatusCause.ConnectionLost);
            }
        }
    }

    /// <summary>
    /// The connection is up with every channel open, the first time or back after a loss: recoveries
    /// go out now to producers whose last alive is recent, else at their next alives.
    /// </summary>
    internal void ConnectionUp()
    {
        _connected = true;
        long mono = Mono();
        foreach (Track track in _tracks.Values)
        {
            MaybeRequest(track, mono);
            UpIfNothingMissing(track);
        }
    }

    /// <summary>
    /// A session's channel was lost, outside the safety net: its queue lost what it held. A recovery
    /// that waited for this session's snapshot complete loses it too. Nothing is asked for the
    /// session's producers until <see cref="ChannelReopened(int, long)"/> says a new queue is bound:
    /// what the feed sends before then reaches no queue, snapshot complete included.
    /// </summary>
    /// <param name="id">the session whose channel was lost.</param>
    /// <param name="queueEpoch">
    /// the epoch of the queue lost: a delivery of it or of an earlier one is of a queue that is gone,
    /// whenever it is handled; one of a later epoch is of the replacement, also when it is handled
    /// before <see cref="ChannelReopened(int, long)"/>
    /// </param>
    internal void ChannelLost(int id, long queueEpoch)
    {
        SessionState? session = _sessions.GetValueOrDefault(id);
        if (session == null)
        {
            return;
        }

        session.DeadQueueEpoch = Math.Max(session.DeadQueueEpoch, queueEpoch);
        session.Pending = null;
        session.Lost = true;
        long mono = Mono();
        // another session's reset that asked for a producer this one receives: its recovery cannot be asked for
        // again until this queue is back, and a reset now would drop the backlog meanwhile. A loss, so no backoff
        foreach (SessionState other in _sessions.Values)
        {
            if (other != session && other.Pending != null && SharesEnabledProducer(session, other))
            {
                CancelReset(other, mono, false);
            }
        }

        QueueLost(session, StatusCause.ChannelLost, mono, 0, queueEpoch);
    }

    /// <summary>Whether both sessions receive a producer that is enabled.</summary>
    private bool SharesEnabledProducer(SessionState one, SessionState other)
    {
        foreach (long producerId in one.Lanes.Keys)
        {
            if (other.Lanes.ContainsKey(producerId) && Enabled(TrackOf(producerId)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A loss told without the epoch of the queue lost: it changes no epoch.</summary>
    internal void ChannelLost(int id) => ChannelLost(id, 0);

    /// <summary>
    /// A channel's queue is bound: the session's first, a reconnect's, or one that replaced the one
    /// lost, by the transport's reopen, a reconnect or a reset. After a loss, what the session misses
    /// is asked for now, or at the next alives.
    /// </summary>
    /// <param name="id">the session whose channel was bound.</param>
    /// <param name="queueEpoch">the epoch of the queue bound</param>
    internal void ChannelReopened(int id, long queueEpoch)
    {
        SessionState? session = _sessions.GetValueOrDefault(id);
        if (session == null)
        {
            return;
        }

        session.QueueEpoch = Math.Max(session.QueueEpoch, queueEpoch);
        if (!session.Lost)
        {
            return;
        }

        session.Lost = false;
        long mono = Mono();
        foreach (long producerId in session.Lanes.Keys)
        {
            MaybeRequest(TrackOf(producerId), mono);
        }

        ReleaseDeferred();
    }

    /// <summary>A bind told without the epoch of the queue bound: it changes no epoch.</summary>
    internal void ChannelReopened(int id) => ChannelReopened(id, 0);

    /// <summary>
    /// The safety net's reset is made: the session's queue lost what it held, as with a lost
    /// channel. Every recovery still in flight for a producer of the session was asked for before
    /// the reset, so part of what it sent went with the old queue, whether the session waited for its
    /// snapshot complete or not: each is given up, and asked for again in this step.
    ///
    /// <para>A reset with the transport stays one through a lost connection or channel: replacing the
    /// channel late can still drop what the new one holds, so its report counts all the same.</para>
    /// </summary>
    /// <param name="id">the session whose reset is reported.</param>
    /// <param name="number">the reset's own number, so a report of no reset underway changes nothing.</param>
    /// <param name="replaced">whether the channel was replaced; it was not when the transport could not take the reset at all, and then nothing was dropped.</param>
    /// <param name="ended">the epoch of the queue the reset closed.</param>
    /// <param name="queueEpoch">the epoch of the queue the session reads now; <paramref name="ended"/> when nothing was replaced.</param>
    internal void ResetDone(int id, long number, bool replaced, long ended, long queueEpoch)
    {
        SessionState? session = _sessions.GetValueOrDefault(id);
        if (session == null || session.Underway == 0 || session.Underway != number)
        {
            return;
        }

        session.Underway = 0;
        session.QueueEpoch = Math.Max(session.QueueEpoch, queueEpoch);
        long mono = Mono();
        if (replaced)
        {
            session.DeadQueueEpoch = Math.Max(session.DeadQueueEpoch, ended);
            // only a reset made counts against the cap and the backoff
            ResetsWithinCooldown(session, mono);
            session.Resets.AddLast(mono);
            session.NextResetAt = mono + Backoff(_settings.FirstResetBackoff, session.Resets.Count);
            _counters.IncrementResets();
            _events.SafetyNetReset(id, session.UnderwayProducer, session.UnderwayAge);
            if (session.Lagging)
            {
                session.Lagging = false;
                _events.Lagging(id, false);
            }

            QueueLost(session, StatusCause.SafetyNetReset, mono, session.UnderwaySeq, ended);
        }
        else
        {
            // nothing was dropped, so the recoveries in flight stay, but the snapshot completes ignored
            // meanwhile are gone; the net waits as long as after the last reset made, and the backoff does
            // not grow for one not made
            _log.SafetyNetResetNotMadeReport(id);
            foreach (Lane lane in session.Lanes.Values)
            {
                if (lane.LaneGap != null && session.ResetMarked.Contains(lane.LaneGap))
                {
                    // the queue was not replaced: the gap is no gap of this reset, and a producer enabled now is not
                    // down for it; one an earlier reset left open stays that reset's
                    lane.LaneGap.AfterReset = false;
                }
            }

            session.NextResetAt =
                mono + Backoff(_settings.FirstResetBackoff, Math.Max(1, ResetsWithinCooldown(session, mono)));
            NotSeen(session, mono, 0);
        }

        ReleaseDeferred();
    }

    /// <summary>A reset done, told without epochs: it changes none.</summary>
    internal void ResetDone(int id, long number, bool replaced) => ResetDone(id, number, replaced, 0, 0);

    // ---- the time

    /// <summary>
    /// The clock moved on: recoveries time out, producers without alives go down, recoveries waiting
    /// for their backoff go out, and event recoveries expire.
    /// </summary>
    internal void Tick() => Tick(Mono());

    /// <summary>As above, as of <paramref name="mono"/>: an alive received since is ahead of it, and no silence.</summary>
    internal void Tick(long mono)
    {
        CancelResetsWaitingForDisabledProducers(mono);
        foreach (SessionState session in _sessions.Values)
        {
            // an offset that went stale, or a producer disabled, may have taken the last lane that was behind
            StopLaggingIfCaughtUp(session, mono);
        }

        foreach (Track track in _tracks.Values)
        {
            // disabled, or changed by the client with the machine not told so yet, which it is next
            if (!EnabledAsHeard(track))
            {
                ForgetStaleWindows(track);
                continue;
            }

            track.DisabledNoticed = false;
            if (track.ActiveRecovery == null)
            {
                // the gaps went away, with a session that closed or a reset given up, while the producer waited out a
                // backoff, so no answer says so: a gap that opens now, the silence below included, is no step of a
                // ladder that began with the last
                ClearRejectionsIfNothingMissing(track);
            }

            DownWhileResetting(track);
            DownWhileDropped(track);
            Active? active = track.ActiveRecovery;
            if (active != null)
            {
                if (mono - active.IssuedMono > Millis(_settings.MaxRecoveryTime))
                {
                    if (Underway(track))
                    {
                        // the reset gives it up once done, and what it lost with the queue is no fault of the request
                        GiveUp(
                            track,
                            mono,
                            "no snapshot complete within " + JavaDuration(_settings.MaxRecoveryTime) + ", a reset under way",
                            false);
                    }
                    else
                    {
                        _counters.IncrementTimedOut();
                        // a recovery clamped to the window would never ask for what lies between its start and the edge
                        AskedAgainFrom(track, active);
                        Failed(track, active, "no snapshot complete within " + JavaDuration(_settings.MaxRecoveryTime));
                    }
                }
                else if (mono - active.HeardAt > Millis(_settings.SnapshotCompleteTimeout) && !Underway(track))
                {
                    // a reset underway gives it up once done; else its snapshot complete is lost
                    _counters.IncrementTimedOut();
                    AskedAgainFrom(track, active);
                    Failed(
                        track,
                        active,
                        "no snapshot complete, nor anything on its way, within "
                        + JavaDuration(_settings.SnapshotCompleteTimeout));
                }
            }

            if (_started)
            {
                // the alives the machine ignored while the client had the producer disabled say nothing against it
                long last = Math.Max(track.LastAliveAt != 0 ? track.LastAliveAt : _startedAt, track.EnabledAt);
                if (!track.Inactive && mono - last > Millis(_settings.MaxInactivity))
                {
                    track.Inactive = true;
                    Active? silent = track.ActiveRecovery;
                    if (silent != null)
                    {
                        // before the gap is opened, which numbers the producer's own gap anew, past what the
                        // recovery covers
                        AskedAgainFrom(track, silent);
                    }

                    OpenProducerGap(track, track.LastAliveMark);
                    // a producer that went silent while a recovery was in flight may have lost it
                    GiveUp(track, mono, "the producer sent no alive for " + JavaDuration(_settings.MaxInactivity), false);
                    MarkDown(track, StatusCause.AliveIntervalViolation);
                }

                CheckDelay(track, mono);
                UpIfNothingKeepsItDown(track);
            }

            MaybeRequest(track, mono);
        }

        CheckCredentials(mono);
        foreach (EventRecovery recovery in new List<EventRecovery>(_eventRecoveries.Values))
        {
            string? why = null;
            if (PastMaximum(recovery.AskedMono, mono))
            {
                why = "no snapshot complete within " + JavaDuration(_settings.MaxRecoveryTime);
            }
            else if (recovery.Reply == null
                     && mono - recovery.HeardAt > Millis(_settings.SnapshotCompleteTimeout))
            {
                // accepted, and nothing of it heard since: the snapshot complete is lost. One the API has
                // not answered yet waits for its REST worker's deadlines
                why = "no snapshot complete, nor anything of it heard, within "
                      + JavaDuration(_settings.SnapshotCompleteTimeout);
            }

            if (why != null)
            {
                End(
                    recovery,
                    EventRecoveryStatus.State.TimedOut,
                    why,
                    new EventRecoveryReply.Failed(why, null),
                    EventEnd.Expired);
                _log.EventTimedOut(recovery.RequestId, recovery.EventId, why);
            }
        }

        foreach (DeferredEvent waiting in new List<DeferredEvent>(_deferred))
        {
            if (PastMaximum(waiting.DeferredAt, mono))
            {
                _deferred.Remove(waiting);
                Expired(waiting);
            }
        }

        _statuses.Expire(mono);
    }

    /// <summary>
    /// While a refusal of the credentials is all that a due request waits for, one who-am-I call per
    /// cool-down, for the whole feed however many producers are refused: the first a cool-down after
    /// the oldest such refusal. Nothing is called for a producer that misses nothing, is disabled or
    /// silent, or while the feed is disconnected.
    /// </summary>
    private void CheckCredentials(long mono)
    {
        long oldest = 0;
        foreach (Track track in _tracks.Values)
        {
            if (Refused(track)
                && track.ActiveRecovery == null
                && HasGaps(track)
                && AskableButForRefusal(track, mono)
                && !DelayHeld(track, mono)
                && (oldest == 0 || track.RefusedAt < oldest))
            {
                oldest = track.RefusedAt;
            }
        }

        if (oldest != 0 && mono - Math.Max(oldest, _checkedAt) >= Millis(_settings.Cooldown))
        {
            _checkedAt = Mono();
            _outbox.CheckCredentials();
        }
    }

    /// <summary>
    /// Whether the producer's credentials were refused and no call of the API has succeeded since:
    /// no recovery request of it may go out meanwhile. A success at the same millisecond still holds.
    /// </summary>
    private bool Refused(Track track) => track.RefusedAt != 0 && _outbox.LastSuccessAt <= track.RefusedAt;

    // ---- what is read for tests and for health

    internal bool InFlight(long requestId)
    {
        if (_eventRecoveries.ContainsKey(requestId))
        {
            return true;
        }

        foreach (Track track in _tracks.Values)
        {
            Active? active = track.ActiveRecovery;
            if (active != null && active.RequestId == requestId)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the session is lagging: the safety net's resets are spent, or its messages reach back beyond a
    /// producer's recovery window, which no reset would repair.
    /// </summary>
    internal bool Lagging(int id)
    {
        SessionState? session = _sessions.GetValueOrDefault(id);
        return session != null && session.Lagging;
    }

    /// <summary>How long the net still waits before it resets the session, millis: 0 when nothing holds it back.</summary>
    internal long ResetBackoffLeft(int id)
    {
        SessionState? session = _sessions.GetValueOrDefault(id);
        return session == null ? 0 : Math.Max(0, session.NextResetAt - Mono());
    }

    /// <summary>The request id of the producer's recovery in flight, or 0 for none.</summary>
    internal long InFlightRecovery(long producerId)
    {
        Active? active = TrackOf(producerId).ActiveRecovery;
        return active == null ? 0 : active.RequestId;
    }

    /// <summary>The session's checkpoint for the producer, epoch millis, or -1 when it does not receive it.</summary>
    internal long Checkpoint(int id, long producerId)
    {
        SessionState? session = _sessions.GetValueOrDefault(id);
        Lane? lane = session?.Lanes.GetValueOrDefault(producerId);
        return lane == null ? -1 : lane.Checkpoint;
    }

    /// <summary>Whether the API refused a request of the producer's streak of failures, for a test.</summary>
    internal bool Refused(long producerId) => TrackOf(producerId).RequestRefused;

    /// <summary>How many offsets the producer keeps for the stateful recovery window's start, for a test.</summary>
    internal long OffsetsKept(long producerId) => TrackOf(producerId).Offsets.Count;

    /// <summary>
    /// Where the session's gap of the producer starts itself, its start to repeat left out, epoch
    /// millis, or -1 when it has none or does not receive it.
    /// </summary>
    internal long GapFrom(int id, long producerId)
    {
        SessionState? session = _sessions.GetValueOrDefault(id);
        Lane? lane = session?.Lanes.GetValueOrDefault(producerId);
        return lane == null || lane.LaneGap == null ? -1 : lane.LaneGap.From;
    }

    /// <summary>The start the session's gap of the producer asks from once more, epoch millis, or -1 for none.</summary>
    internal long GapRepeat(int id, long producerId)
    {
        Lane? lane = LaneOf(id, producerId);
        return lane == null || lane.LaneGap == null || lane.LaneGap.Repeat == long.MaxValue ? -1 : lane.LaneGap.Repeat;
    }

    /// <summary>Whether the session's gap of the producer stands for a recovery it discarded; false for no gap.</summary>
    internal bool GapDropped(int id, long producerId)
    {
        SessionState? session = _sessions.GetValueOrDefault(id);
        Lane? lane = session?.Lanes.GetValueOrDefault(producerId);
        return lane != null && lane.LaneGap != null && lane.LaneGap.Dropped;
    }

    /// <summary>
    /// Where the session's lane of the producer was late from, its start to repeat left out, epoch millis; null when it
    /// keeps no late start or does not receive the producer.
    /// </summary>
    internal long? LateFrom(int id, long producerId)
    {
        Lane? lane = LaneOf(id, producerId);
        return lane == null || !lane.LateSet ? null : lane.LateFrom;
    }

    /// <summary>The start the session's late lane of the producer asks from once more, epoch millis; null for none.</summary>
    internal long? LateRepeat(int id, long producerId)
    {
        Lane? lane = LaneOf(id, producerId);
        return lane == null || !lane.LateSet || lane.Repeat == long.MaxValue ? null : lane.Repeat;
    }

    /// <summary>Whether the session's lane of the producer keeps a late start that is genuine: see <see cref="Lane.Genuine"/>.</summary>
    internal bool GenuinelyLate(int id, long producerId)
    {
        Lane? lane = LaneOf(id, producerId);
        return lane != null && lane.LateSet && lane.Genuine;
    }

    /// <summary>Whether the session's lane of the producer has a gap that nothing but its lateness opened.</summary>
    internal bool DelayGapOnly(int id, long producerId)
    {
        Lane? lane = LaneOf(id, producerId);
        return lane != null && lane.LaneGap != null && lane.LaneGap.OnlyLate;
    }

    /// <summary>Whether the session's lane of the producer has a gap that a lane on time again opened or joined.</summary>
    internal bool DelayGap(int id, long producerId)
    {
        Lane? lane = LaneOf(id, producerId);
        return lane != null && lane.LaneGap != null && lane.LaneGap.FromLate;
    }

    /// <summary>Whether a session processes the producer late, as the last look at the clock found.</summary>
    internal bool Delayed(long producerId) => TrackOf(producerId).Delayed;

    /// <summary>The monotonic time before which no delay recovery of the producer goes out; 0 for none.</summary>
    internal long DelayNotBefore(long producerId) => TrackOf(producerId).DelayNotBefore;

    /// <summary>How many episodes of replay time the session keeps.</summary>
    internal int ReplayEpisodes(int id)
    {
        SessionState? session = _sessions.GetValueOrDefault(id);
        return session == null ? 0 : session.Replayed.Episodes();
    }

    private Lane? LaneOf(int id, long producerId)
    {
        SessionState? session = _sessions.GetValueOrDefault(id);
        return session?.Lanes.GetValueOrDefault(producerId);
    }

    /// <summary>
    /// What recoveries asked from (<see cref="Active.After"/>), each on its own, ascending: a recovery
    /// that asks for their messages again asks from no later than the earliest. At most
    /// <see cref="Kept"/>: past them the earliest goes, but for a full snapshot, 0, which no start
    /// outlasts. Never changed.
    /// </summary>
    internal sealed class Starts
    {
        /// <summary>More than a lane's queue holds the recoveries of, or a gap asks again for, but for a flood.</summary>
        private const int Kept = 8;

        internal static readonly Starts None = new(Array.Empty<long>());

        private readonly long[] _values;

        private Starts(long[] values) => _values = values;

        internal static Starts Of(long start) => None.With(start);

        internal Starts With(long start)
        {
            int at = Array.BinarySearch(_values, start);
            if (at >= 0)
            {
                return this;
            }

            int insert = -at - 1;
            var all = new long[_values.Length + 1];
            Array.Copy(_values, 0, all, 0, insert);
            all[insert] = start;
            Array.Copy(_values, insert, all, insert + 1, _values.Length - insert);
            if (all.Length <= Kept)
            {
                return new Starts(all);
            }

            var kept = new long[Kept];
            Array.Copy(all, all.Length - Kept, kept, 0, Kept);
            // a full snapshot is never forgotten: whatever asks for those recoveries again asks for one
            kept[0] = all[0] == 0 ? 0 : kept[0];
            return new Starts(kept);
        }

        internal Starts With(Starts more)
        {
            Starts all = this;
            foreach (long start in more._values)
            {
                all = all.With(start);
            }

            return all;
        }

        /// <summary>Whether one of them is a full snapshot, 0: values are ascending, and none is before 0.</summary>
        internal bool FullSnapshot() => _values.Length > 0 && _values[0] == 0;

        /// <summary>The earliest at or after <paramref name="floor"/>; <see cref="long.MaxValue"/> for none.</summary>
        internal long EarliestFrom(long floor)
        {
            foreach (long start in _values)
            {
                if (start >= floor)
                {
                    return start;
                }
            }

            return long.MaxValue;
        }
    }
}
