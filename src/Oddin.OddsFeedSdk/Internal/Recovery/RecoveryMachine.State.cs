using System.Collections.Immutable;
using Oddin.OddsFeedSdk.API.Entities;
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
        /// <summary>Whether an unsubscribed alive gave the last recovery up, and no alive has come since.</summary>
        internal bool AwaitsAlive;
        /// <summary>What every session misses because the producer stopped sending; null for nothing.</summary>
        internal Gap? ProducerGap;
        /// <summary>The resume point last published, or <see cref="NoPoint"/>.</summary>
        internal long Published = NoPoint;
        internal Active? ActiveRecovery;
        /// <summary>
        /// The producer's enable epoch as of the last change of its state the machine was told of, or as
        /// the machine found it when it was made: while the producer's is ahead, the client has changed
        /// the state and the machine has not been told yet (see <see cref="EnabledAsHeard"/>).
        /// </summary>
        internal long StateEpoch;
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
        /// <summary>Whether a status of the producer was told.</summary>
        internal bool Told;
        internal long RetryAt;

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
    }

    /// <summary>What a session misses of a producer, from <see cref="From"/>, 0 for everything.</summary>
    private sealed class Gap
    {
        internal long From;
        /// <summary>The gap's number; a recovery covers the gaps numbered up to the last at its start.</summary>
        internal long Seq;
        /// <summary>
        /// What each recovery whose messages the session may miss asked from: a recovery that asks for them
        /// again asks from no later than the earliest. A full snapshot among them, asked from no start, is
        /// asked for again as one, whichever path the gap was opened on: its <see cref="From"/> stays the
        /// start of what is outstanding, as the resume point published counts from it.
        /// </summary>
        internal Starts Asked = Starts.None;

        internal Gap(long from, long seq)
        {
            From = from;
            Seq = seq;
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
        /// <summary>Why it was asked for, and what joined it since.</summary>
        internal readonly SortedSet<StatusCause> Causes = new();
        internal bool Accepted;
        /// <summary>When the API accepted it, or a snapshot complete said so, on the monotonic clock.</summary>
        internal long AcceptedAt;
        /// <summary>When it was asked for: its snapshot complete is waited for this long after, at most.</summary>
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

    /// <summary>A recovery that ended without completing: its id, and its place in the order sent.</summary>
    private sealed record Ended(long RequestId, long Seq);

    /// <summary>
    /// A recovery that completed: its id, its place in the order sent, where its messages began, what it
    /// asked from (<see cref="Active.After"/>), and whether a session saw its snapshot complete.
    /// </summary>
    private sealed record Finished(long RequestId, long Seq, long From, long Asked, bool Marked);

    /// <summary>
    /// What a lane may still hold of completed recoveries: see <see cref="Lane.OwedMessages"/>;
    /// <see cref="Asked"/> is what each of them asked from.
    /// </summary>
    private sealed record Owed(long From, Starts Asked, long Until);

    /// <summary>The offset an alive showed, and when the SDK received it, on the monotonic clock.</summary>
    private sealed record Measured(ClockOffset Offset, long Mono);
}
