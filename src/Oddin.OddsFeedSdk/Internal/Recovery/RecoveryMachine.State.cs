using System.Collections.Immutable;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Producers;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal sealed partial class RecoveryMachine
{
    /// <summary>One producer, as the actor tracks it.</summary>
    private sealed class Track
    {
        internal readonly long Id;
        internal readonly ProducerDescription Producer;
        internal readonly ImmutableHashSet<ProducerScope> Scopes;
        internal bool Down = true;
        internal StatusCause Cause = StatusCause.Starting;
        internal bool Delayed;
        internal bool EverRecovered;
        /// <summary>Whether it has been reported up since the feed opened.</summary>
        internal bool ReportedUp;
        /// <summary>When the last alive arrived, on the monotonic clock; 0 before the first.</summary>
        internal long LastAliveAt;
        /// <summary>
        /// The last alive's mark, no later than the SDK's clock when it came: where a gap starts for a
        /// producer that has no safe point.
        /// </summary>
        internal long LastAliveMark;
        /// <summary>
        /// The highest subscribed alive's mark, no later than the SDK's clock when it came: the producer
        /// has sent everything before it.
        /// </summary>
        internal long SafePoint;
        /// <summary>
        /// The best showing of the producer's clock: the largest of a stamp, as written, less the
        /// monotonic reading of when the SDK had it, over everything the SDK has handled of the producer -
        /// its alives, the sessions' messages and alives - so that it plus the monotonic clock now is the
        /// producer's clock now, less the delay of the best sample. Never lowered. What the mark of a
        /// completed recovery counts from (<see cref="OwedUntil"/>). <see cref="NoProjection"/> before the
        /// first sample; a stamp more than a day past the SDK's clock is none.
        /// </summary>
        internal long Projection = NoProjection;
        /// <summary>The SDK's wall clock minus the producer's, measured on the last alive's stamp: what ages are read by.</summary>
        internal long Offset;
        /// <summary>
        /// The same, measured on the last alive's mark: its stamp, or the producer's now at receipt when the
        /// stamp is ahead of it. What points are placed by.
        /// </summary>
        internal long MarkOffset;
        /// <summary>The SDK's wall clock minus its monotonic one, at the reading the offset was measured on.</summary>
        internal long Skew;
        /// <summary>
        /// The offsets the alives of the last minute showed, measured on their stamps as <see cref="Offset"/>
        /// is, oldest first, with the newest one older than the minute.
        /// </summary>
        internal readonly List<Measured> Offsets = new();
        /// <summary>
        /// When the SDK received the earliest alive of the producer the machine was told of, null before; and
        /// <see cref="FirstPoint"/>, the producer's clock then, as a point is placed at it, the earliest any
        /// alive has placed it: while the producer has neither completed a recovery nor one in flight, an
        /// alive that places it earlier takes the sessions' starts back to it.
        /// </summary>
        internal Stamp? FirstClock;
        internal long FirstPoint;
        /// <summary>How often the producer sends an alive, in millis, a moving average.</summary>
        internal long AliveInterval;
        /// <summary>Whether the producer went too long without an alive, and no alive has come since.</summary>
        internal bool Inactive;
        /// <summary>Whether the tick has already forgotten the stale windows of a disable it saw.</summary>
        internal bool DisabledNoticed;
        /// <summary>Whether an unsubscribed alive gave the last recovery up, and no alive has come since.</summary>
        internal bool AwaitsAlive;
        /// <summary>What every session misses because the producer stopped sending; null for nothing.</summary>
        internal Gap? ProducerGap;
        /// <summary>The resume point last published, or <see cref="NoPoint"/>.</summary>
        internal long Published = NoPoint;
        internal Active? ActiveRecovery;
        /// <summary>
        /// Whether the machine was told the client disabled the producer, after the start, and not yet that it enabled
        /// it again: its lanes have their disabled starts meanwhile (<see cref="Lane.DisabledFrom"/>).
        /// </summary>
        internal bool Disabled;
        /// <summary>
        /// When the client last enabled the producer, of the enables the machine was told of, on the monotonic clock;
        /// 0 for never.
        /// </summary>
        internal long EnabledAt;
        /// <summary>
        /// The producer's enable epoch as of the last change of its state the machine was told of, or as
        /// the machine found it when it was made: while the producer's is ahead, the client has changed
        /// the state and the machine has not been told yet (see <see cref="EnabledAsHeard"/>).
        /// </summary>
        internal long StateEpoch;
        /// <summary>
        /// The SDK's clock when the client made a disable the machine was told of before the producer's first alive,
        /// or at the start for a producer disabled before it, which that alive places on the producer's clock; null
        /// for none.
        /// </summary>
        internal Stamp? DisabledClock;
        /// <summary>
        /// The start a cold start asks from, taken at the feed's start: the initial snapshot interval counted back
        /// from it, or 0, a full snapshot, with no interval (<see cref="GapStart"/>). What is published
        /// before the first alive of a producer disabled before it, for a restart to read.
        /// </summary>
        internal long ColdStart;
        /// <summary>
        /// <see cref="DisabledClock"/> as the first alive found it, while a later alive can still correct the clock it was
        /// placed on (<see cref="Alive(long, long, long, Stamp, bool, long)"/>): the disable is placed again on each
        /// correction. Null for none, and once a recovery is in flight or has completed, which no alive corrects after.
        /// </summary>
        internal Stamp? RevisableDisable;
        /// <summary>
        /// The producer's enable epoch as of the last alive read, taken when it was delivered. The tick
        /// brings the producer up only when this is the epoch it has now, so an alive from before the
        /// client disabled it says nothing of it.
        /// </summary>
        internal long AliveEpoch;
        /// <summary>The request id of its latest recovery, in flight or ended; 0 before the first.</summary>
        internal long LastRequestId;
        /// <summary>
        /// The request ids of its last recoveries that failed or were given up, newest first, at most
        /// <see cref="EndedRemembered"/>: what they sent may still be ahead of the one in flight.
        /// </summary>
        internal readonly LinkedList<Ended> EndedList = new();
        /// <summary>
        /// Its last event recoveries that failed, expired or were given up, and those that completed after a session
        /// had discarded a part of them, newest first, at most <see cref="EndedRemembered"/>: what they sent may still be ahead
        /// of the one in flight, or of an event recovery asked for later.
        /// </summary>
        internal readonly LinkedList<Ended> EndedEvents = new();
        /// <summary>
        /// Its last recoveries that completed, newest first, at most <see cref="EndedRemembered"/>: a
        /// session may still take what they sent, ahead of a later recovery.
        /// </summary>
        internal readonly LinkedList<Finished> FinishedList = new();
        /// <summary>Samples taken up to this time are not the safety net's: a recovery was in flight.</summary>
        internal long PausedUntil;
        /// <summary>When an alive made the clock offset fresh again after it was stale, monotonic; 0 before the first alive.</summary>
        internal long OffsetFreshAt;
        /// <summary>Recoveries failed in a row.</summary>
        internal int Failures;
        /// <summary>Whether a status of the producer was told; <see cref="ToldDelayed"/> the delayed flag the last one carried.</summary>
        internal bool Told;

        internal bool ToldDelayed;

        internal long RetryAt;
        /// <summary>When the cap was spent, 0 while it is not.</summary>
        internal long CapSpentAt;
        /// <summary>
        /// When the server allows the producer's next recovery request, on the monotonic clock; 0 for none.
        /// Only ever raised, and nothing clears it: it passes by itself. It holds only its own producer.
        /// </summary>
        internal long NotBefore;
        /// <summary>
        /// The monotonic time before which no recovery of what a lane's lateness may have dropped goes out: one at
        /// most per <see cref="DelayRecoveryEvery"/> maximum inactivities, from when the last went out, whatever became of
        /// it. 0 for none.
        /// </summary>
        internal long DelayNotBefore;
        /// <summary>
        /// The newest <c>AtMono</c> of the answers that refused the credentials, on the monotonic
        /// clock; 0 for none. Only ever raised, and nothing clears it: not by <c>Rearm</c>, not by
        /// <c>Complete</c>.
        /// </summary>
        internal long RefusedAt;
        /// <summary>
        /// Whether the API refused a request of this streak of failures: its reissues count the window back from the
        /// latest clock of the minute (<c>WindowClock</c>). A completion, and a streak that ends, clear it.
        /// </summary>
        internal bool RequestRefused;
        /// <summary>
        /// The latest start the API rejected (it answers one outside its range with a 404 that says "Supported is only 3
        /// day range") of a request of the producer, or 0 for none: no request asks from it or from an earlier one,
        /// whatever still holds it (<see cref="Gap.Asked"/>, a lane's owed or disabled starts), as the API would reject it
        /// again; see <see cref="RejectedFloor"/> for what a step back of the producer's clock does to it. Past the window the
        /// producer's clock moves, it says nothing. Any other 404 does not set it: the start is kept, as the API may
        /// take it once the cause clears.
        /// </summary>
        internal long RejectedUpTo;
        /// <summary>
        /// How many requests of this streak that asked from a start the API rejected (<see cref="RejectedUpTo"/>), whatever
        /// other failures came between them:
        /// after the first a producer with no stateful window asks for a full snapshot, after the second a producer
        /// with one does (<see cref="After(Track, long, out bool)"/>). A rejected full snapshot does not count, nor does a timeout, a
        /// 5xx or any other failure. A completion, and nothing missing any more, clear it; a re-arm, which is no word
        /// of the API's, does not.
        /// </summary>
        internal int Rejections;
        /// <summary>The start of the gap whose recovery was last clamped to the stateful window and warned of; 0 for none.</summary>
        internal long ClampWarnedFrom;

        internal Track(ProducerDescription producer, ImmutableHashSet<ProducerScope> scopes, long aliveInterval)
        {
            Id = producer.Id;
            Producer = producer;
            Scopes = scopes;
            AliveInterval = aliveInterval;
        }
    }

    /// <summary>One session, as the actor tracks it.</summary>
    private sealed class SessionState
    {
        internal readonly SessionInfo Info;
        /// <summary>The producers it receives, by id.</summary>
        internal readonly OrderedDictionary<long, Lane> Lanes = new();
        /// <summary>When the safety net reset it, within the cool-down, oldest first.</summary>
        internal readonly LinkedList<long> Resets = new();
        internal long NextResetAt;
        internal bool Lagging;
        internal PendingReset? Pending;
        /// <summary>The number of the reset the transport is making, 0 for none.</summary>
        internal long Underway;
        /// <summary>Whether its channel was lost and no new one is bound yet.</summary>
        internal bool Lost;
        /// <summary>The producer whose messages were too old, and how old, for the reset underway.</summary>
        internal long UnderwayProducer;
        internal long UnderwayAge;
        /// <summary>The last request sent before the reset underway was made: what it dropped was asked for up to it.</summary>
        internal long UnderwaySeq;
        /// <summary>The gaps the reset underway marked as its own, which a reset not made unmarks again.</summary>
        internal readonly List<Gap> ResetMarked = new();
        /// <summary>
        /// The epoch of the newest queue the machine was told bound, 0 for none; <see cref="DeadQueueEpoch"/>
        /// that of the newest it was told gone. A delivery is evidence of the current queue by its epoch
        /// against them: see <see cref="Current"/>. Not a producer's enable epoch, which
        /// <see cref="Track.StateEpoch"/> follows.
        /// </summary>
        internal long QueueEpoch;
        internal long DeadQueueEpoch;
        /// <summary>The time it spent on replayed messages: what excuses a late delivery for the part of its wait it explains.</summary>
        internal readonly ReplayTime Replayed = new();
        /// <summary>
        /// The newest take, on the monotonic clock, up to which the machine has handled every delivery the
        /// session took: see <see cref="Settle"/>.
        /// </summary>
        internal long Settled;

        internal SessionState(SessionInfo info) => Info = info;
    }

    /// <summary>One session's view of one producer.</summary>
    private sealed class Lane
    {
        /// <summary>
        /// The running maximum of what it finished, each mark no later than the SDK's clock when it was
        /// taken; epoch millis, 0 for nothing.
        /// </summary>
        internal long Checkpoint;
        /// <summary>
        /// The highest stamp, as the producer wrote it, of the live messages and subscribed alives it
        /// finished: what passes the mark of a completed recovery (<see cref="Owes"/>); 0 for none.
        /// </summary>
        internal long Stamped;
        internal Gap? LaneGap;
        /// <summary>
        /// Where the session had got to when the client disabled the producer, its disabled start: what the producer
        /// sent from then on until it is enabled again was dropped, and is a gap then. <see cref="NotDisabled"/> for none.
        /// </summary>
        internal long DisabledFrom = NotDisabled;
        /// <summary>
        /// What each recovery asked from whose messages the session may have held at the disable, and dropped since:
        /// see <see cref="Gap.Asked"/>.
        /// </summary>
        internal Starts DisabledAsked = Starts.None;
        /// <summary>
        /// What the recoveries that completed without the session's snapshot complete sent, which its queue
        /// may still hold: from where the earliest of them began, until the session has taken something the
        /// producer sent after all they sent was published, which queues behind it. All of it is published
        /// when a session sees the recovery's snapshot complete; a recovery that completed without one, on the
        /// API's answer, may still be published after it, and is taken to be published in full once nothing of
        /// it has come for the snapshot complete timeout, as the recovery's own deadline takes it. So the mark
        /// is a stamp past the highest the producer had given at the completion, by the margin, plus that timeout
        /// for a recovery without a snapshot complete, and the lane passes it with the stamp of what it takes
        /// (<see cref="Stamped"/>), both as the producer wrote them: see <see cref="OwedUntil"/>. It is moved on
        /// whenever a session takes a message of it: the session that takes it still held it, and, without a
        /// snapshot complete, every session may still get its part - but never a session that saw the snapshot
        /// complete of the recovery or of a later one: see <see cref="MarkedSeq"/>.
        ///
        /// <para>
        /// The maximum inactivity is the margin for the alive interval and the alive's delivery, a margin and
        /// no proof: an alive channel whose delivery grows by more than that at once leaves the producer silent
        /// for the machine first. Null for nothing owed.
        /// </para>
        /// </summary>
        internal Owed? OwedMessages;
        /// <summary>
        /// The order number of the latest recovery whose snapshot complete the session saw,
        /// <see cref="_sentSeq"/>; 0 for none. It took all that recovery and every one asked for before it
        /// sent: none of them is owed again.
        /// </summary>
        internal long MarkedSeq;
        /// <summary>
        /// The request ids of the last discards the machine no longer remembered the request of and acted on,
        /// and of the completed recoveries it forgot after the session's discard of them was told
        /// (<see cref="ForgetDiscards"/>), newest first, at most <see cref="EndedRemembered"/>: one told
        /// again asks for nothing more. See <see cref="ForgottenDiscarded"/>.
        /// </summary>
        internal readonly LinkedList<long> ForgottenDiscards = new();
        /// <summary>The last sample's age, or <see cref="UnknownAge"/>.</summary>
        internal long Age = UnknownAge;
        /// <summary>The newest take time, on the monotonic clock, a sample of the lane was judged at; 0 for none.</summary>
        internal long SampledAt;
        /// <summary>
        /// When the session last took a message or an alive of the producer from its current queue,
        /// monotonic; 0 before the first, and again once that queue is lost.
        /// </summary>
        internal long LastAt;
        /// <summary>
        /// The newest epoch of a queue the lane took a delivery from as evidence: what a queue that ended
        /// earlier than that loses says nothing of it. 0 for none, or none the dispatcher named.
        /// </summary>
        internal long EvidenceEpoch;
        /// <summary>
        /// The checkpoints the completions of the lane's recoveries moved, oldest first, each with when it
        /// moved: a delivery taken before a completion and handled after it, after several perhaps, started
        /// from the checkpoint the earliest of them moved on from (<see cref="CheckpointAt"/>). One is kept
        /// until the session has handled every delivery it took before it (<see cref="SessionState.Settled"/>)
        /// and the lane has taken something after it: a quiet lane starts at the checkpoint of its last take.
        /// </summary>
        internal readonly List<Jump> Jumps = new();
        /// <summary>
        /// Whether <see cref="LateFrom"/> is set: where the lane's queue may have lost messages to a queue length limit
        /// while it was late - where it held from before the first delivery it took late, a live message or an alive
        /// older than the maximum inactivity, or that a quiet lane on a bound queue held from at its last take. The
        /// earliest is kept. No gap is open for it, and nothing is asked, until the lane is on time again, on the
        /// evidence of a sample.
        /// </summary>
        internal bool LateSet;

        /// <summary>Where the lane's queue may have lost messages while it was late: its own start, never a carried one.</summary>
        internal long LateFrom;
        /// <summary>
        /// Where the lane's next recovery asks from once more, beside its late start: where a gap began whose recovery
        /// completed while the lane was late, or, for the producer's own gap, is in flight. For a gap that began before
        /// the window it is where that recovery asked from, and for a start that has left the window since, where a
        /// later recovery made for another session asked from (<see cref="LeftToRepeat"/>). <see cref="long.MaxValue"/> for none.
        /// Kept only while <see cref="LateSet"/>: a lane on time again hands it to the gap it opens (<see cref="Gap.Repeat"/>),
        /// which gives it back when the lane is late again before the request. Not merged into <see cref="LateFrom"/> or a
        /// gap's start, from which it would be repeated again. Two cases do start a gap there, and can repeat it once more:
        /// a session that discards a recovery asked from the repeat, and one whose queue is lost while such a recovery,
        /// which does not wait for it, is in flight (<see cref="LostFrom"/>).
        /// </summary>
        internal long Repeat = long.MaxValue;
        /// <summary>
        /// What each recovery asked from whose messages the lane's queue may have held while it was late, and a queue
        /// length limit may have dropped with the rest: see <see cref="Gap.Asked"/>. Kept with <see cref="LateFrom"/>, and
        /// cleared with it.
        /// </summary>
        internal Starts LateAsked = Starts.None;
        /// <summary>
        /// Whether a delivery of the spell waited longer than the limit with the time the session spent on replayed
        /// messages taken out, or a quiet spell outlasted the limit so: the queue was behind on its own, and may have
        /// dropped what a recovery from <see cref="LateFrom"/> brings back. Without it every late delivery of the spell
        /// was explained by replay traffic, and the start is dropped once the lane is on time again. Cleared only with
        /// the start, when the start goes into a gap or with the queue.
        /// </summary>
        internal bool Genuine;
        /// <summary>
        /// When, on the monotonic clock, the lane was last found late: an on-time sample taken after it is the
        /// evidence that it is on time again, one taken before it is not.
        /// </summary>
        internal long LateAt;
        /// <summary>When the newest sample the stale window was judged by was taken, monotonic; 0 before the first.</summary>
        internal long JudgedAt;
        /// <summary>When the lane's stale state was last forgotten, because its producer was disabled; 0 for never.</summary>
        internal long ForgottenAt;
        /// <summary>Whether the samples have been over the stale limit since <see cref="AboveSince"/>.</summary>
        internal bool Above;
        internal long AboveSince;
    }

    /// <summary>What a session misses of a producer, from <see cref="From"/>, 0 for everything.</summary>
    private sealed class Gap
    {
        internal long From;
        /// <summary>
        /// The <see cref="Lane.Repeat"/> of the lane that opened the gap or joined it, moved on as that is; <see cref="long.MaxValue"/> for none.
        /// Never merged into <see cref="From"/> or <see cref="LateFrom"/>: it is read beside them
        /// (<see cref="RequestStart"/>), and goes back to the lane when the gap goes back into its late start.
        /// </summary>
        internal long Repeat = long.MaxValue;
        /// <summary>The gap's number; a recovery covers the gaps numbered up to the last at its start.</summary>
        internal long Seq;
        /// <summary>Whether it is the safety net's, for a reset not made yet.</summary>
        internal bool PendingReset;
        /// <summary>Whether it is the gap of a reset handed to the transport, which the queue's replacement left open.</summary>
        internal bool AfterReset;
        /// <summary>Whether it stands for a recovery whose messages the session discarded, with the producer disabled.</summary>
        internal bool Dropped;
        /// <summary>
        /// What each recovery whose messages the session may miss asked from: a recovery that asks for them
        /// again asks from no later than the earliest. A full snapshot among them, asked from no start, is
        /// asked for again as one, whichever path the gap was opened on: its <see cref="From"/> stays the
        /// start of what is outstanding, as the resume point published counts from it.
        /// </summary>
        internal Starts Asked = Starts.None;
        /// <summary>
        /// Whether a lane that was late and is on time again opened it, or joined it: the recovery that covers it
        /// recovers what a queue length limit may have dropped while the lane was late, from <see cref="LateFrom"/>, the
        /// earliest late start it took.
        /// </summary>
        internal bool FromLate;

        internal long LateFrom;

        /// <summary>
        /// Whether nothing but a lane that was late and is on time again opened it: a lane that turns late again
        /// before it is asked for takes it back, its start into the late start and its repeat into the lane's, since a
        /// recovery sent into the renewed backlog could be cut from the queue with it. A gap joined with any other is
        /// not, and is asked for as it is.
        /// </summary>
        internal bool OnlyLate;

        internal Gap(long from, long seq, bool pendingReset)
        {
            From = from;
            Seq = seq;
            PendingReset = pendingReset;
        }
    }

    /// <summary>A reset the safety net waits for the API to make; once made, the session's <see cref="SessionState.Underway"/>.</summary>
    private sealed class PendingReset
    {
        /// <summary>The producers whose recoveries the API has not accepted yet.</summary>
        internal readonly OrderedDictionary<long, bool> Unaccepted;
        /// <summary>Every producer the net asked a recovery of for it.</summary>
        internal readonly HashSet<long> All;
        /// <summary>The recovery it asked for of each enabled producer of the session, by producer, as a request id.</summary>
        internal readonly OrderedDictionary<long, long> Asked = new();
        /// <summary>The producers whose recovery ended with its acceptance, with no session to wait for.</summary>
        internal readonly HashSet<long> EndedOnAcceptance = new();
        /// <summary>The producer whose messages were too old.</summary>
        internal readonly long ProducerId;
        internal readonly long Age;
        internal readonly long Number;

        internal PendingReset(OrderedDictionary<long, bool> unaccepted, long producerId, long age, long number)
        {
            Unaccepted = unaccepted;
            All = new HashSet<long>(unaccepted.Keys);
            ProducerId = producerId;
            Age = age;
            Number = number;
        }
    }

    /// <summary>A producer's recovery in flight.</summary>
    private sealed class Active
    {
        internal readonly long RequestId;
        /// <summary>Its place in the order requests were sent in, <see cref="_sentSeq"/>.</summary>
        internal readonly long Seq;
        /// <summary>What it asks from: epoch millis, 0 for a full snapshot.</summary>
        internal readonly long After;
        /// <summary>
        /// <see cref="After"/> without the window edge's margin, which only the request carries: where the
        /// machine counts the recovery's messages from, as strictly as before the margin.
        /// </summary>
        internal readonly long NetAfter;
        /// <summary>When it was asked for, by the SDK's wall clock: what <see cref="Recovery"/> publishes.</summary>
        internal readonly long IssuedWall;
        /// <summary>When it was asked for, on the monotonic clock: what its deadlines count from.</summary>
        internal readonly long IssuedMono;
        /// <summary>When it was asked for, by the producer's clock as its last alive shows it: what comes before it.</summary>
        internal readonly long RequestedAt;
        /// <summary>
        /// When it was asked for, as a point may be placed (<see cref="PointNow"/>): where the checkpoint of
        /// a session that sees its snapshot complete moves to.
        /// </summary>
        internal readonly long PointAt;
        /// <summary>The number of the last gap it covers.</summary>
        internal readonly long Covers;
        /// <summary>The sessions whose snapshot complete it waits for.</summary>
        internal readonly HashSet<int> Awaited;
        internal readonly HashSet<int> Seen = new();
        /// <summary>The sessions whose own gap, with a start to repeat, it was asked for.</summary>
        internal readonly HashSet<int> RepeatedFor = new();
        /// <summary>Why it was asked for, and what joined it since.</summary>
        internal readonly SortedSet<StatusCause> Causes = new();
        internal bool Accepted;
        /// <summary>Whether a session was taken out of it for discarding what it sent, with the producer disabled.</summary>
        internal bool TookOut;
        /// <summary>
        /// The sessions it does not wait for that discarded what it sent, or lost their queue with a gap back
        /// to its start: one told again, as a dispatcher does once it has forgotten the request, has its gap
        /// already, or the retry that covers it.
        /// </summary>
        internal readonly HashSet<int> Discarded = new();
        /// <summary>When the API accepted it, or a snapshot complete said so, on the monotonic clock.</summary>
        internal long AcceptedAt;
        /// <summary>
        /// When a session that awaits it last took something that says it is on its way, or when it
        /// was asked for: its snapshot complete is waited for this long after, at most.
        /// </summary>
        internal long HeardAt;

        internal Active(
            long requestId,
            long seq,
            long after,
            long netAfter,
            long issuedWall,
            long issuedMono,
            long requestedAt,
            long pointAt,
            long covers,
            HashSet<int> awaited)
        {
            RequestId = requestId;
            Seq = seq;
            After = after;
            NetAfter = netAfter;
            IssuedWall = issuedWall;
            IssuedMono = issuedMono;
            RequestedAt = requestedAt;
            PointAt = pointAt;
            Covers = covers;
            Awaited = awaited;
            HeardAt = issuedMono;
        }
    }

    /// <summary>An event recovery in flight.</summary>
    private sealed class EventRecovery
    {
        internal readonly long RequestId;
        /// <summary>Its place in the order requests were sent in, <see cref="_sentSeq"/>.</summary>
        internal readonly long Seq;
        internal readonly long ProducerId;
        internal readonly URN EventId;
        /// <summary>When it was sent, by the SDK's wall clock: what its status publishes.</summary>
        internal readonly long IssuedWall;
        /// <summary>
        /// When the client asked for it, on the monotonic clock: what the maximum recovery time counts
        /// from. It is when the request was sent, but for one that waited for a session's channel, when
        /// it began to wait.
        /// </summary>
        internal readonly long AskedMono;
        /// <summary>When it was sent, by the producer's clock.</summary>
        internal readonly long RequestedAt;
        /// <summary>The sessions that could receive the event when it was asked for, less those that have closed since.</summary>
        internal readonly HashSet<int> Receivers;
        internal readonly HashSet<int> Awaited;
        internal readonly HashSet<int> Seen = new();
        /// <summary>The awaited sessions that discarded part of what it sent; each is awaited until its marker or its close.</summary>
        internal readonly HashSet<int> Discarded = new();
        /// <summary>Whether a session discarded part of what it sent.</summary>
        internal bool TookOut => Discarded.Count > 0;
        /// <summary>Whether a session it awaited has seen its snapshot complete without a discard, one that closed since included.</summary>
        internal bool SawComplete;
        /// <summary>
        /// The last sign of it: the API accepted it, or a session it awaits took a message of it or one
        /// queued ahead of it, discarded a part of it for the first time, or gave its marker.
        /// </summary>
        internal long HeardAt;
        /// <summary>The caller's reply, or null once it has been answered.</summary>
        internal TaskCompletionSource<EventRecoveryReply>? Reply;

        internal EventRecovery(
            long requestId,
            long seq,
            long producerId,
            URN eventId,
            long issuedWall,
            long askedMono,
            long issuedMono,
            long requestedAt,
            HashSet<int> receivers,
            HashSet<int> awaited,
            TaskCompletionSource<EventRecoveryReply> reply)
        {
            RequestId = requestId;
            Seq = seq;
            ProducerId = producerId;
            EventId = eventId;
            IssuedWall = issuedWall;
            AskedMono = askedMono;
            RequestedAt = requestedAt;
            Receivers = receivers;
            Awaited = awaited;
            HeardAt = issuedMono;
            Reply = reply;
        }
    }

    /// <summary>An event recovery waiting for a session's reset to be done.</summary>
    private sealed record DeferredEvent(
        long ProducerId, URN EventId, bool Stateful, TaskCompletionSource<EventRecoveryReply> Reply, long DeferredAt);

    /// <summary>A recovery that ended without completing: its id, and its place in the order sent.</summary>
    private sealed record Ended(long RequestId, long Seq);

    /// <summary>
    /// A recovery that completed: its id, its place in the order sent, where its messages began, what it
    /// asked from (<see cref="Active.After"/>), the sessions it did not wait for that discarded them, or
    /// lost their queue with a gap back to where they began, which a discard told again tells nothing new,
    /// and whether a session saw its snapshot complete.
    /// </summary>
    private sealed record Finished(
        long RequestId, long Seq, long From, long Asked, HashSet<int> Discarded, bool Marked);

    /// <summary>
    /// A checkpoint a completion moved on from, and when, on the monotonic clock: see <see cref="Lane.Jumps"/>.
    /// <see cref="Repeat"/> is where the gap it closed began, to be asked from once more (<see cref="RepeatStart"/>),
    /// moved on as <see cref="Lane.Repeat"/> is, or <see cref="long.MaxValue"/> for none.
    /// </summary>
    private sealed record Jump(long At, long From, long Repeat);

    /// <summary>
    /// What a lane may still hold of completed recoveries: see <see cref="Lane.OwedMessages"/>;
    /// <see cref="Asked"/> is what each of them asked from.
    /// </summary>
    private sealed record Owed(long From, Starts Asked, long Until);

    /// <summary>The offset an alive showed, and when the SDK received it, on the monotonic clock.</summary>
    private sealed record Measured(ClockOffset Offset, long Mono);
}
