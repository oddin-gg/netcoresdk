using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal sealed partial class RecoveryMachine
{
    /// <summary>
    /// A gap from <paramref name="from"/>, joined with the one open: the earlier start, and a new
    /// number, since what is missing now is missing after any recovery already asked for.
    /// </summary>
    private Gap OpenGap(Gap? open, long from, bool pendingReset)
    {
        from = GapStart(from);
        if (open == null)
        {
            return new Gap(from, ++_gapSeq, pendingReset);
        }

        open.From = Math.Min(open.From, from);
        open.Seq = ++_gapSeq;
        open.PendingReset &= pendingReset;
        // joined with another, it is no longer only a late lane's
        open.OnlyLate = false;
        return open;
    }

    /// <summary>
    /// <see cref="OpenGap(Gap?, long, bool)"/> for a gap of the producer's, which its recovery in flight may
    /// cover: a gap numbered anew is no longer covered, and should the recovery be given up it would not
    /// ask for it again from where it asked, as <see cref="AskedAgainFrom"/> has the gaps it covers do.
    /// The gap takes where the recovery asked first.
    /// </summary>
    private Gap OpenGap(Track track, Gap? open, long from, bool pendingReset)
    {
        Active? active = track.ActiveRecovery;
        if (open != null && active != null && open.Seq <= active.Covers)
        {
            open.Asked = open.Asked.With(active.After);
        }

        return OpenGap(open, from, pendingReset);
    }

    /// <summary>A gap's start for <paramref name="from"/>: 0, a full snapshot, is the initial snapshot interval counted back from now.</summary>
    private long GapStart(long from)
    {
        TimeSpan? initial = _settings.InitialSnapshotInterval;
        // fixed now, so asking again does not move it
        return from == 0 && initial != null ? Wall() - Millis(initial.Value) : from;
    }

    /// <summary>
    /// The producer stopped sending: every session misses what came after its last subscribed alive,
    /// or after its first alive when none was subscribed: <paramref name="fallback"/>, the alive that opens
    /// the gap, may come after a completed recovery, and the producer may have lost the subscription at any
    /// time since it. Without an alive, nothing was received to miss.
    /// </summary>
    private void OpenProducerGap(Track track, long fallback)
    {
        long from = ProducerGapStart(track, fallback);
        if (from > 0)
        {
            track.ProducerGap = OpenGap(track, track.ProducerGap, from, false);
        }
    }

    /// <summary>
    /// Where the producer's gap starts for <paramref name="fallback"/>: its last subscribed alive, or, with none, the
    /// producer's first alive when that is earlier, else <paramref name="fallback"/>.
    /// </summary>
    private static long ProducerGapStart(Track track, long fallback)
    {
        // a bad stamp may have placed the first alive before 1970: no start to ask from
        long unseen = track.FirstPoint > 0 ? Math.Min(fallback, track.FirstPoint) : fallback;
        return track.SafePoint > 0 ? track.SafePoint : unseen;
    }

    /// <summary>
    /// How far back an alive left unhandled at the close could have taken the producer's point were it handled, merged into
    /// <paramref name="backTo"/>, so that the point left is never later than the handled one:
    /// <list type="bullet">
    /// <item>to where the alive shows the producer's clock, as no point lies past that;</item>
    /// <item>until a recovery completes, to what the sessions hold once the alive has placed the producer's clock at
    /// its first alive's receipt and at a disable before it (<see cref="CapSeeds"/>). Also with a request in flight,
    /// when a handled alive leaves the starts alone: earlier only makes the next recovery larger;</item>
    /// <item>for an unsubscribed one, to where its gap would start (<see cref="ProducerGapStart"/>).</item>
    /// </list>
    /// The cold start of <see cref="UnhandledAtClose"/> is by the SDK's clock, which is too late for a producer whose
    /// clock runs behind. Nothing for an unknown producer or a start that is not above 0.
    /// </summary>
    /// <param name="producerId">The producer the alive is of.</param>
    /// <param name="markAt">As for <see cref="Alive(long, long, long, Stamp, bool, long)"/>.</param>
    /// <param name="received">When the SDK received it.</param>
    /// <param name="first">When the SDK received the earliest of the producer's alives left: its first one, if none was handled.</param>
    /// <param name="subscribed">Whether it is a subscribed alive.</param>
    /// <param name="backTo">The earliest start by producer.</param>
    internal void AliveAtClose(
        long producerId, long markAt, Stamp received, Stamp first, bool subscribed, IDictionary<long, long> backTo)
    {
        Track? track = _tracks.GetValueOrDefault(producerId);
        if (track == null)
        {
            return;
        }

        long point = Math.Min(markAt, received.Wall);
        long from = subscribed ? point : Math.Min(point, ProducerGapStart(track, point));
        if (!track.EverRecovered)
        {
            // with none handled yet, no later than this alive: the first one left may be of an earlier enable, which a
            // handled one passes over, and the SDK's wall clock may have stepped back since
            long at = track.FirstClock is { } firstClock
                ? ShownAt(markAt, received, firstClock)
                : Math.Min(point, ShownAt(markAt, received, first));
            Stamp? disabled = track.DisabledClock ?? track.RevisableDisable;
            if (disabled != null)
            {
                at = Math.Min(at, ShownAt(markAt, received, disabled.Value));
            }

            from = Math.Min(from, UnrecoveredStart(track, at));
        }

        if (from > 0)
        {
            MergeInto(backTo, producerId, from);
        }
    }

    /// <summary>The producer's clock at a reading, as <see cref="PointAt"/> places it once an alive of this mark and receipt is the last one.</summary>
    private static long ShownAt(long markAt, Stamp received, Stamp at)
        => Math.Min(at.Wall - ClockOffset.Corrected(received.Wall - markAt, received.Wall - received.Mono, at), at.Wall);

    /// <summary>
    /// Where the producer's recovery would start now, for a session that opens: its resume point,
    /// else, with no session to have one, the last subscribed alive, else the client's start. Each is
    /// placed no later than <see cref="PointNow"/>, so this is too.
    /// </summary>
    private long RecoveryPoint(Track track)
    {
        long point = ResumePoint(track);
        if (point != NoPoint)
        {
            return point;
        }

        return track.SafePoint > 0 ? track.SafePoint : Seed(track);
    }

    /// <summary>
    /// Where a recovery of the producer would have to start now for no session to miss anything: the
    /// oldest of the open gaps' starts, the producer's and the sessions', and of the checkpoints of the
    /// sessions that receive it - a session with no gap still has what it has not processed only in its
    /// queue - or, earlier, of where a completed recovery began that such a session may still hold
    /// unprocessed, as <see cref="HeldFrom"/> says. A recovery in flight needs nothing of its
    /// own: the gaps it covers are open until it completes. Unclamped, so a client that resumes from
    /// it misses nothing; <see cref="NoPoint"/> when no session receives the producer. A producer disabled
    /// before its first alive holds it at the disable as well: a start ahead of its clock, which the
    /// sessions keep until that alive caps it, would let the point pass what they dropped meanwhile. The
    /// disable is placed by the SDK's clock then, which that alive places on the producer's; what is
    /// published meanwhile is a full snapshot, <see cref="PublishedPoint"/>.
    /// </summary>
    private long ResumePoint(Track track)
    {
        long point = HeldPoint(track);
        Stamp? disabledClock = track.DisabledClock;
        return point == NoPoint || disabledClock == null ? point : Math.Min(point, PointAt(track, disabledClock.Value));
    }

    /// <summary>
    /// The resume point as the client may keep it: <see cref="ResumePoint"/>, but a full snapshot, 0, while a disable
    /// before the producer's first alive is not placed on its clock. That disable is placed by the SDK's clock, as the
    /// producer's is not known yet; in memory the first alive places it on the producer's clock, but a point the client
    /// keeps outlives the feed. A producer whose clock runs behind the SDK's stamps what it sends after the disable
    /// before the SDK's time of it, by however far behind it runs, which the SDK cannot know. So no point by the SDK's
    /// clock is safe to resume from, whatever it is taken back by, and no other point either: a start the client set,
    /// or a session's message, is by the producer's clock, which the SDK cannot compare with the disable's until that
    /// alive. A start a few seconds before the SDK's time of the disable still lies after what a producer a minute
    /// behind sent once disabled.
    ///
    /// <para>
    /// With an initial snapshot interval, 0 is not a full snapshot to a restart but a cold start, which asks the
    /// interval back from its own now: a restart some time after the disable would skip what was sent in the first
    /// part of the interval. So the point is the start a cold start asks from at the feed's start, that interval
    /// counted back from it (<see cref="Track.ColdStart"/>), or the point itself where that is earlier; the lag of the
    /// producer's clock that this can cover is the interval and the time from the start to the disable.
    /// </para>
    ///
    /// <para>
    /// While the producer owes a full snapshot (<see cref="OwesFullSnapshot"/>), the point is what a restart must ask
    /// for to get it: 0, a full snapshot, or, with an initial snapshot interval, the timed point itself, since 0
    /// would be read as a cold start by a restart (<see cref="OwedPoint"/>). The point may move on again once the
    /// obligation is gone.
    /// </para>
    /// </summary>
    private long PublishedPoint(Track track)
    {
        long point = HeldPoint(track);
        if (point == NoPoint)
        {
            return point;
        }

        if (OwesFullSnapshot(track))
        {
            point = OwedPoint(point);
        }

        return track.DisabledClock == null ? point : Math.Min(point, track.ColdStart);
    }

    /// <summary>
    /// The point a published resume point takes while the producer owes a full snapshot
    /// (<see cref="OwesFullSnapshot"/>): 0, a full snapshot, with no initial snapshot interval; with
    /// one, <paramref name="point"/> itself, the timed point it would be without the rule, since 0
    /// would be read as a cold start by a restart.
    /// </summary>
    private long OwedPoint(long point) => _settings.InitialSnapshotInterval == null ? 0 : point;

    /// <summary><see cref="ResumePoint"/> of the sessions and the producer's gap alone.</summary>
    private long HeldPoint(Track track)
    {
        long point = track.ProducerGap == null ? long.MaxValue : track.ProducerGap.From;
        bool any = false;
        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            if (lane != null)
            {
                any = true;
                long held = Math.Min(Math.Min(LaneStart(lane), lane.DisabledFrom), lane.Repeat);
                point = Math.Min(point, lane.LaneGap == null ? held : Math.Min(RequestStart(lane.LaneGap), held));
            }
        }

        return any ? point : NoPoint;
    }

    /// <summary>
    /// The client's recovery start, epoch millis, or 0 for a full snapshot: what the client set, not
    /// what the producer reports, which follows the feed as it runs. Once an alive of the producer has
    /// told its now, capped at that now: a start in the producer's future, kept as a checkpoint, would
    /// move the session's checkpoint past every request, and a later loss would ask from there. Before,
    /// <see cref="CapSeeds"/> caps it at the first alive.
    /// </summary>
    private long Seed(Track track)
    {
        long from = _producers.RecoveryFrom(track.Id);
        return track.LastAliveAt == 0 ? from : Capped(track, from);
    }

    /// <summary>
    /// The producer's first alive has told its now, <paramref name="now"/>, as it showed it at its
    /// receipt: what the sessions took of the client's start before it, their checkpoints and the starts
    /// of their gaps, is capped at that now, or at the start an initial snapshot interval counts back
    /// from it (<see cref="UnrecoveredStart"/>), as <see cref="Seed"/> caps it from then on. A mark a
    /// session took before, by the SDK's clock as the dispatchers read it then, is capped the same:
    /// lowered, it only makes a recovery larger. Only while the producer has neither completed a
    /// recovery nor one in flight.
    /// </summary>
    private void CapSeeds(Track track, long now)
    {
        now = UnrecoveredStart(track, now);
        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            if (lane != null)
            {
                lane.Checkpoint = Math.Min(lane.Checkpoint, now);
                Gap? gap = lane.LaneGap;
                if (gap != null)
                {
                    gap.From = Math.Min(gap.From, now);
                    if (gap.FromLate)
                    {
                        gap.LateFrom = Math.Min(gap.LateFrom, now);
                    }
                }

                if (lane.LateSet)
                {
                    lane.LateFrom = Math.Min(lane.LateFrom, now);
                }
            }
        }
    }

    /// <summary>
    /// What a session of a producer that has not been asked to recover may hold at most once the
    /// producer's clock shows its now at <paramref name="point"/>: that point, or, with no start set by
    /// the client and an initial snapshot interval, the interval counted back from it, as a session
    /// that took its start before the producer's clock was known counted it back from the SDK's
    /// (<see cref="GapStart"/>).
    /// </summary>
    private long UnrecoveredStart(Track track, long point)
    {
        TimeSpan? initial = _settings.InitialSnapshotInterval;
        return _producers.RecoveryFrom(track.Id) == 0 && initial != null
            ? point - Millis(initial.Value)
            : point;
    }

    private bool HasGaps(Track track)
    {
        if (track.ProducerGap != null)
        {
            return true;
        }

        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            if (lane != null && lane.LaneGap != null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Gaps that keep the producer down: all but those of a reset the safety net has not made yet, and the disabled
    /// starts, which are gaps once the producer is enabled again.
    /// </summary>
    private bool HasDownGaps(Track track)
    {
        if (track.ProducerGap != null)
        {
            return true;
        }

        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            Gap? gap = lane?.LaneGap;
            if ((gap != null && !gap.PendingReset) || (lane != null && lane.DisabledFrom != NotDisabled))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a lane keeps a late start that a recovery is yet to ask for: one that is genuine, which the lane asks for
    /// once it is on time (<see cref="LateAgain"/>). A gap that went back into the late start (<see cref="LateFound"/>, a reset
    /// not made, <c>GiveBackLateStart</c>) is no less missing for that.
    /// </summary>
    private bool HasGenuineLateStart(Track track)
    {
        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            if (lane != null && lane.LateSet && lane.Genuine)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Ends the steps of a rejected start (<see cref="Track.Rejections"/>) when nothing is missing of the producer any more:
    /// no gap, no lane's late start that is yet to be asked for, and no recovery in flight. Every place that says so
    /// asks here, so that a gap held in a late start is as missing as one open. The gap of a reset not made yet, which
    /// <see cref="HasDownGaps"/> leaves out, needs no check of its own: it lives while the recoveries the reset waits for
    /// are in flight, and every end of one cancels the reset and closes it.
    /// </summary>
    private void ClearRejectionsIfNothingMissing(Track track)
    {
        if (track.Rejections > 0 && track.ActiveRecovery == null && !HasDownGaps(track) && !HasGenuineLateStart(track))
        {
            track.Rejections = 0;
        }
    }

    /// <summary>
    /// Where what the lane's queue may still hold begins: at its checkpoint, or earlier where the
    /// completed recoveries began that the session has not been seen to take, until it has passed what
    /// they owe: see <see cref="Lane.OwedMessages"/>. What the resume point starts from.
    /// </summary>
    private static long HeldFrom(Lane lane)
    {
        Owed? owed = lane.OwedMessages;
        return owed != null && Owes(lane) ? Math.Min(lane.Checkpoint, owed.From) : lane.Checkpoint;
    }

    /// <summary>
    /// What each of the completed recoveries asked from whose messages the lane's queue may still hold,
    /// as <see cref="HeldFrom"/> says: a recovery that asks for them again asks from no later than the
    /// earliest.
    /// </summary>
    private static Starts HeldAsked(Lane lane)
    {
        Owed? owed = lane.OwedMessages;
        return owed != null && Owes(lane) ? owed.Asked : Starts.None;
    }

    /// <summary>
    /// Where a recovery would have to start for the lane to miss nothing: where its queue may still hold from
    /// (<see cref="HeldFrom"/>), or the earlier point it was late from and has not been recovered from yet, genuine or not.
    /// The start of a recovery to repeat is not in it: that one is <c>Lane.Repeat</c>.
    /// </summary>
    private static long LaneStart(Lane lane)
    {
        long start = HeldFrom(lane);
        return lane.LateSet ? Math.Min(start, lane.LateFrom) : start;
    }

    /// <summary>
    /// What the recoveries whose messages the lane's queue may hold asked from, each, the late start's included: one
    /// that asks for them again asks from no later than the earliest still inside the window.
    /// </summary>
    private static Starts LaneAsked(Lane lane)
        => lane.LateSet ? HeldAsked(lane).With(lane.LateAsked) : HeldAsked(lane);

    /// <summary>Whether the lane may still hold what a completed recovery sent: see <see cref="Lane.OwedMessages"/>.</summary>
    private static bool Owes(Lane lane)
    {
        Owed? owed = lane.OwedMessages;
        return owed != null && lane.Stamped < owed.Until;
    }

    /// <summary>
    /// The mark past which a lane that took something the producer sent has taken all a completed
    /// recovery sent: the producer's clock now as the best of its samples shows it
    /// (<see cref="Track.Projection"/>), plus the maximum inactivity, and for a recovery no snapshot
    /// complete says is published in full, the snapshot complete timeout too. The lane passes it with
    /// the stamp, as written, of a live message or a subscribed alive it takes (see
    /// <see cref="Lane.OwedMessages"/>), never with a point: no offset and no cap the SDK applies enters
    /// either side. The sums saturate rather than overflow.
    ///
    /// <para>
    /// Why that is sound: whatever the producer sent before the recovery completed carries a stamp no
    /// later than the producer's clock then. Each sample - a stamp, as written, and when the SDK received
    /// it, on the monotonic clock - shows that clock at the completion as the stamp plus the time since
    /// the sample came, less nothing but the delay before the SDK had it; the best sample shows the most
    /// of it, and the margin, the maximum inactivity (20 s by default), covers the delay of the best. A
    /// later sample can only raise what the best shows: one that waited in a session's queue, stamped
    /// higher but taken late, shows less and changes nothing. What is not covered is a delay of the best
    /// sample beyond the margin: a steady delay of the alive channel reads as a clock offset, and nothing
    /// measures it. A producer clock that steps back or jumps forward is not handled, as everywhere in the
    /// recovery. A stamp more than a day past the SDK's clock is no sample: see <see cref="Sampled"/>.
    /// </para>
    /// </summary>
    private long OwedUntil(Track track, bool marked)
    {
        long allowance = Millis(_settings.MaxInactivity)
                         + (marked ? 0 : Millis(_settings.SnapshotCompleteTimeout));
        if (track.Projection == NoProjection)
        {
            // nothing of the producer received yet: nothing it sent can be queued
            return allowance;
        }

        return Saturated(Saturated(track.Projection, Mono()), allowance);
    }

    /// <summary><paramref name="a"/> + <paramref name="b"/>, or <see cref="long.MaxValue"/> where the sum would overflow.</summary>
    private static long Saturated(long a, long b)
    {
        long sum = unchecked(a + b);
        return ((a ^ sum) & (b ^ sum)) < 0 ? long.MaxValue : sum;
    }

    /// <summary>
    /// The producer gave <paramref name="generatedAt"/>, and the SDK had it at <paramref name="at"/>: a
    /// sample of the producer's clock, which raises <see cref="Track.Projection"/> if it shows more of
    /// that clock than every sample before, and never lowers it. For an alive of the alive channel
    /// <paramref name="at"/> is when it was received; for a session's message or alive it is when the
    /// session took it, later than its arrival, so the sample shows less than it could, never more. A
    /// stamp more than a day past the SDK's clock is a bad value, not a clock: counted, it would lengthen
    /// every hold from then on, so it is no sample.
    /// </summary>
    private static void Sampled(Track track, long generatedAt, Stamp at)
    {
        if (unchecked(generatedAt - at.Wall) <= FarAhead)
        {
            track.Projection = Math.Max(track.Projection, unchecked(generatedAt - at.Mono));
        }
    }

    /// <summary>
    /// The lane may still hold what a completed recovery that asked from <paramref name="asked"/> sent
    /// from <paramref name="from"/>, until <paramref name="until"/>.
    /// </summary>
    private static void Owe(Lane lane, long from, long asked, long until)
    {
        Owed? owed = lane.OwedMessages;
        // what the session has taken of earlier ones is owed no more
        lane.OwedMessages = owed == null || lane.Stamped >= owed.Until
            ? new Owed(from, Starts.Of(asked), until)
            : new Owed(Math.Min(owed.From, from), owed.Asked.With(asked), Math.Max(owed.Until, until));
    }

    /// <summary>
    /// A session took a message of a completed recovery the producer remembers: it still held what the
    /// recovery sent, and holds it again from now. A recovery no snapshot complete says is published in
    /// full is still being published, so every session of the producer may still get its part. A session
    /// that saw the snapshot complete of this recovery, or of one asked for after it, holds nothing of
    /// it, whenever the message is handled: its queue had all the recovery sent ahead of that snapshot
    /// complete, and the actor may handle the snapshot complete, an essential fact, before a message the
    /// dispatcher took ahead of it.
    /// </summary>
    private void StillArriving(Track track, int id, long requestId)
    {
        Finished? finished = FinishedOf(track, requestId);
        if (finished == null)
        {
            return;
        }

        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            if (lane != null && lane.MarkedSeq < finished.Seq && (session.Info.Id() == id || !finished.Marked))
            {
                Owe(lane, finished.From, finished.Asked, OwedUntil(track, finished.Marked));
            }
        }
    }

    /// <summary>Where a gap starts for a request: its own start, or the earlier start it asks from once more, its repeat.</summary>
    private static long RequestStart(Gap gap) => Math.Min(gap.From, gap.Repeat);

    /// <summary>
    /// Where a lane found late by a delivery it took at <paramref name="taken"/> asks from once more: the earliest start of a
    /// gap that a recovery completed since the take closed, or what is left of it (<see cref="Jump.Repeat"/>), since the backlog that made it late
    /// may have cost it what they sent; <see cref="long.MaxValue"/> for none. A lost queue does not start there: a lane on
    /// time took what they sent.
    /// </summary>
    private static long RepeatAt(Lane lane, long taken)
    {
        long repeat = long.MaxValue;
        foreach (Jump jump in lane.Jumps)
        {
            if (taken <= jump.At)
            {
                repeat = Math.Min(repeat, jump.Repeat);
            }
        }

        return repeat;
    }

    /// <summary>
    /// Where a gap that the completion of <paramref name="active"/> closes began, for a late lane to ask from once more, or where
    /// the recovery asked from when the gap began before the producer's window: that is all it could ask for; <see
    /// cref="long.MaxValue"/> when there is nothing to repeat. The gap that lateness alone opens repeats nothing, so there is
    /// one repeat per gap, however late the lane stays. Nor does anything come of a full snapshot, which would make a
    /// slow lane late again each time.
    /// </summary>
    private static long RepeatStart(Gap? gap, Active active)
        => gap != null && gap.Seq <= active.Covers && !gap.OnlyLate && active.After > 0
            ? Math.Max(gap.From, active.After)
            : long.MaxValue;

    /// <summary>
    /// The lane saw <paramref name="active"/> complete: the starts to repeat that it stands for (<see cref="Repeated"/>) have been
    /// repeated with it. Those the lane holds come from recoveries that completed before this one was asked for, or from
    /// the producer's own gap this one was asked for, which <see cref="RepeatStart"/> gives anew. The same for one the lane,
    /// on time again since the request, brought into a gap of lateness alone: that gap keeps <paramref name="producerRepeat"/>,
    /// where the producer's own gap has it repeat from. A queue lost since keeps what it has. A full snapshot repeats
    /// nothing: it gives the state as it is, not the messages since that start.
    ///
    /// <para><paramref name="own"/> says the recovery was asked for with a start to repeat in the lane's own gap (<see
    /// cref="Active.RepeatedFor"/>). Without it, what the recovery sent may have gone into the backlog of a late lane, where the
    /// queue's limit drops the oldest: the lane, the gap it brought its start into once on time again, and a jump for a
    /// delivery not handled yet keep the start, or once that has left the window, where the recovery asked from: the
    /// part still inside.</para>
    /// </summary>
    private static void SettleRepeats(Lane lane, Active active, long producerRepeat, bool own)
    {
        if (active.After == 0)
        {
            return;
        }

        Gap? gap = lane.LaneGap;
        if (gap != null && gap.OnlyLate)
        {
            gap.Repeat = LeftToRepeat(active, gap.Repeat, own, producerRepeat);
        }

        lane.Repeat = LeftToRepeat(active, lane.Repeat, own, long.MaxValue);
        for (int i = 0; i < lane.Jumps.Count; i++)
        {
            Jump jump = lane.Jumps[i];
            lane.Jumps[i] = new Jump(jump.At, jump.From, LeftToRepeat(active, jump.Repeat, own, long.MaxValue));
        }
    }

    /// <summary>What <paramref name="active"/> leaves of a start to repeat, <paramref name="settled"/> once used up: see <see cref="SettleRepeats"/>.</summary>
    private static long LeftToRepeat(Active active, long start, bool own, long settled)
    {
        if (!Repeated(active, start))
        {
            return start;
        }

        return own ? settled : Math.Max(start, active.After);
    }

    /// <summary>
    /// Whether a timed recovery stands for <paramref name="start"/>: it asked from there or from before, or from the edge of the
    /// producer's window, with <paramref name="start"/> before the window.
    /// </summary>
    private static bool Repeated(Active active, long start)
        => start >= active.After || (active.NetAfter < active.After && start < active.NetAfter);

    /// <summary>
    /// The lane's repeat joins the gap its late start goes into; the lane keeps its own until it is no longer late.
    /// </summary>
    private static void RepeatInto(Gap gap, Lane lane)
    {
        gap.Repeat = Math.Min(gap.Repeat, lane.Repeat);
    }

    /// <summary>
    /// Where a recovery's messages begin: its start, or where the producer's gap it covered began, if earlier.
    /// </summary>
    private static long RecoveryStart(Track track, Active active)
    {
        Gap? gap = track.ProducerGap;
        return gap != null && gap.Seq <= active.Covers ? Math.Min(active.NetAfter, gap.From) : active.NetAfter;
    }

    /// <summary>
    /// The gaps a recovery given up covers stay open, and ask for it again from no later than it asked
    /// (<see cref="Gap.Asked"/>). Before the recovery is ended.
    /// </summary>
    private void AskedAgainFrom(Track track, Active active)
    {
        Starts asked = Starts.Of(active.After);
        Gap? producerGap = track.ProducerGap;
        if (producerGap != null && producerGap.Seq <= active.Covers)
        {
            producerGap.Asked = producerGap.Asked.With(asked);
        }

        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            Gap? gap = lane?.LaneGap;
            if (gap != null && gap.Seq <= active.Covers)
            {
                gap.Asked = gap.Asked.With(asked);
            }
        }
    }

    /// <summary>The start of the oldest gap of the producer, or of any of its lanes.</summary>
    private long OldestGap(Track track)
    {
        long start = track.ProducerGap == null ? long.MaxValue : track.ProducerGap.From;
        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            if (lane != null && lane.LaneGap != null)
            {
                start = Math.Min(start, RequestStart(lane.LaneGap));
            }
        }

        return start;
    }

    /// <summary>
    /// Where a recovery starts: the oldest open gap, clamped to the producer's stateful recovery
    /// window and capped at the producer's now, but never before the window's start, where a
    /// producer ahead of the SDK by more than its window would put it; for none, the initial
    /// snapshot interval when set, else 0 for a full snapshot. The window counts back from the
    /// earliest of the producer's clocks the alives of the last minute show (<see cref="WindowNow"/>), for a reissue
    /// after a refusal from the latest (<see cref="WindowClock"/>).
    ///
    /// <para>
    /// Only a start before the window's start is clamped, and to the <see cref="Edge"/> past it; a start inside the
    /// window is asked for as it is, its first margin too: with the clocks in sync all of it can be recovered, and
    /// moving it on would lose what lies between for sure. An alive delayed in transit can make such a start lie
    /// before the API's window: the request is refused then, and its reissues count the window back from the latest
    /// clock of the minute, by which such a start lies before the window and is clamped to the edge past it.
    /// A start the cap moves back is raised again as far as the edge, no further than where it was: a producer ahead
    /// of the SDK by more than its window less the edge is asked from the edge.
    /// </para>
    ///
    /// <para>
    /// A gap that asks again for what a recovery sent, which a session discarded or lost, starts where the
    /// recovery's messages began, before its clamp (<see cref="Active.NetAfter"/>); clamped again a moment later, it would
    /// start past what that recovery asked from, and what lies between would never be asked for. It asks from no later
    /// than that recovery did (<see cref="Gap.Asked"/>) while that start is inside the window; of several such recoveries,
    /// no later than the earliest whose start is still inside it, as one that has left the window cannot be asked
    /// from and says nothing of what a later one sent.
    /// </para>
    ///
    /// <para>
    /// A start before the window's start goes to the edge past it, but no later than the earliest start inside the
    /// window of any other gap of the producer (<see cref="EarliestInWindow"/>): the margin is the cost of a gap older than
    /// the window alone, and a gap that began inside it, a lane's or the producer's, keeps its start beside it.
    /// </para>
    ///
    /// <para>
    /// A start the API rejected (<see cref="Track.RejectedUpTo"/>), and any before it, is treated as one before the window:
    /// whatever holds it, the gap's own start included, the request asks from the edge instead, or from the earliest
    /// start inside the window past the rejected one, or from a millisecond past the rejected start where that lies
    /// later still; so does the request of a producer with no stateful window, until the API has rejected a start of it:
    /// the producer then asks for a full snapshot (<see cref="AsksFullSnapshot"/>), as its window is not known. After a step
    /// back of the producer's clock the mark can lie past the producer's now: no request then asks from the mark but
    /// from the producer's now, as the cap wins over the floor and a start past now asks for nothing
    /// (<see cref="RejectedFloor"/>).
    /// </para>
    ///
    /// <para>
    /// A producer whose starts the API rejected twice in a row (<see cref="Track.Rejections"/>) asks for a full snapshot,
    /// and so does a producer with no stateful window after the first rejection: which loses nothing and asks from no
    /// start the API can reject, as a start a millisecond past the last may be refused as often as not, and the API
    /// tells no start it takes. A full snapshot the API rejects too is asked again as any failed request is, at the
    /// pace of the reissues and the cool-down.
    /// </para>
    /// <para>
    /// <paramref name="byRejection"/> is true when the request would ask from an earlier start had the API rejected
    /// none: a rejection moved the start on, and the log says so instead of blaming the window.
    /// </para>
    /// </summary>
    private long After(Track track, long oldestGap, out bool byRejection)
    {
        long after = oldestGap;
        long window = Window(track);
        long rejected = RejectedFloor(track);
        byRejection = false;
        if (after == 0 || AsksFullSnapshot(track))
        {
            // no start but the one a full snapshot is without
            return 0;
        }

        if (window <= 0)
        {
            // no window to count from, but a start the API rejected is no start to ask from either
            long capped = Capped(track, after);
            byRejection = rejected > capped;
            return Math.Max(capped, rejected);
        }

        long windowStart = WindowClock(track) - window;
        long edge = windowStart + Edge(window);
        // the earliest start a request may ask from: the window's start, or past the last start the API rejected
        long floor = Math.Max(windowStart, rejected);
        if (after < floor)
        {
            // no later than the earliest start inside the window of another gap of the producer, or of a recovery that
            // a gap asks for again: the edge, a moment on, lies past it, and would skip what the API still holds. A
            // start the API rejected is no such start, nor is any before it: the edge, or what follows it
            long start = Math.Min(Math.Max(edge, floor), EarliestInWindow(track, floor));
            byRejection = start > Math.Min(edge, EarliestInWindow(track, windowStart));
            return start;
        }

        // a start of the floor or later stays there: the cap is the producer's now, and the floor of a rejected start
        // lies no later than that
        return Math.Max(Capped(track, after), Math.Min(after, edge));
    }

    /// <summary>
    /// The start a request of the producer asks from at the earliest because the API rejected one: a millisecond past
    /// <see cref="Track.RejectedUpTo"/>, but no later than the producer's now, which a step back of its clock may have moved
    /// before the mark; 0 for no rejection.
    /// </summary>
    private long RejectedFloor(Track track)
        => track.RejectedUpTo > 0 ? Math.Min(Saturated(track.RejectedUpTo, 1), PointNow(track)) : 0;

    /// <summary>
    /// The earliest start at or after <paramref name="floor"/> of the producer's gap and of its lanes' gaps, and of the
    /// <see cref="Gap.Asked"/> of those; <see cref="long.MaxValue"/> for none. The floor is the window's start, or past a start
    /// the API rejected, which no holder of a start needs cleaning of.
    /// </summary>
    private long EarliestInWindow(Track track, long floor)
    {
        long earliest = long.MaxValue;
        if (track.ProducerGap != null)
        {
            earliest = InWindow(track.ProducerGap, floor, earliest);
        }

        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            if (lane != null && lane.LaneGap != null)
            {
                earliest = InWindow(lane.LaneGap, floor, earliest);
            }
        }

        return earliest;
    }

    private static long InWindow(Gap gap, long floor, long earliest)
    {
        long start = gap.From >= floor ? gap.From : long.MaxValue;
        long repeat = gap.Repeat >= floor ? gap.Repeat : long.MaxValue;
        return Math.Min(earliest, Math.Min(Math.Min(start, repeat), gap.Asked.EarliestFrom(floor)));
    }

    /// <summary>
    /// The start of a recovery, with every start before <paramref name="margin"/>, in millis, past the window's start moved to
    /// there, and the window counted back from <paramref name="now"/>, the producer's clock: no margin for
    /// <see cref="Active.NetAfter"/>, the safety net's own and the edge's for the safety net's window check, which counts back from the
    /// latest clock of the minute.
    /// </summary>
    private long After(Track track, long oldestGap, long margin, long now)
    {
        long after = oldestGap;
        long window = Window(track);
        if (AsksFullSnapshot(track))
        {
            // a full snapshot covers any checkpoint: nothing lies before the start of one
            return 0;
        }

        if (after == 0 || window <= 0)
        {
            return Capped(track, after);
        }

        // the window counts back from now by the producer's clock, as the gaps' starts are; for a request by the
        // earliest the alives of the minute show, so one stamped ahead moves the start past nothing the producer sent
        // the margin is in it before anything is decided: a gap that begins between the window's start and the margin
        // is clamped, and a producer ahead is raised once the start with the margin lies past the SDK's clock
        long windowStart = now - window + margin;
        // a producer's clock ahead of the SDK's by more than its window, as every alive of the minute shows it: the
        // cap at the SDK's clock would ask from before the window, which the API refuses; the window's start is all
        // there is to ask for, as for any gap older than the window. Only the start asked for lies ahead of the SDK's
        // clock then.
        return Math.Max(Capped(track, Math.Max(after, windowStart)), windowStart);
    }

    /// <summary>The producer's stateful recovery window, in millis; 0 or less for none.</summary>
    private static long Window(Track track)
        => Millis(TimeSpan.FromMinutes(track.Producer.StatefulRecoveryWindowInMinutes));

    /// <summary>
    /// The producer's clock now as the earliest of the alives of the last minute shows it, by the largest of
    /// their offsets as of this moment: what the stateful recovery window counts back from. The last alive's
    /// alone, stamped ahead of a producer on time or at the SDK's clock by a producer behind, would move the
    /// window's start past the producer's clock and a recovery's start with it, so what lies between is never
    /// asked for. A producer ahead of the SDK by more than its window has its window's start ahead of the
    /// SDK's clock only once every alive of the minute shows it so, a minute after its clock went ahead.
    /// </summary>
    private long WindowNow(Track track)
    {
        Stamp now = _clock.Stamp();
        long largest = OffsetAt(track, now);
        foreach (Measured measured in track.Offsets)
        {
            largest = Math.Max(largest, measured.Offset.At(now));
        }

        return ReadBy(now, largest);
    }

    /// <summary>
    /// What a request's stateful recovery window counts back from: the earliest clock of the minute (<see cref="WindowNow"/>),
    /// or the latest (<see cref="LatestNow"/>) once the API refused a request of the streak. An alive
    /// delayed in transit makes the earliest read early by its delay, and a start inside the window by it can lie
    /// before the API's: asked for as it is again, it would be refused again while that alive is among those of the
    /// minute. By the latest clock, such a start is clamped to the edge past the window's start. A first request
    /// keeps the earliest, so an alive stamped ahead moves its start past nothing the producer sent; a reissue after a
    /// refusal gives that up, but by no more than the edge's margin: the latest clock counts no later than that margin
    /// past the earliest. The cost: an alive delayed in transit by more than twice the margin can still be refused, as
    /// the start asked from is then before the API's window, while it is among the alives of the minute.
    /// </summary>
    private long WindowClock(Track track)
    {
        long earliest = WindowNow(track);
        if (!track.RequestRefused)
        {
            return earliest;
        }

        // an alive stamped ahead in the minute reads the latest clock ahead by its whole lead, near the end of time
        // by a long's whole range: a start counted back from there would lie in the producer's future, and its
        // snapshot_complete would close the gap over what was never asked for. The edge's margin past the earliest
        // still covers an alive delayed in transit by up to it
        return Math.Min(LatestNow(track), Saturated(earliest, Edge(Window(track))));
    }

    /// <summary>
    /// The producer's clock now as the latest of the alives of the last minute shows it, by the smallest of
    /// their offsets, the last alive's among them, as of this moment: what the safety net's window check
    /// counts back from, and a reissue after a refusal (<see cref="WindowClock"/>), the counterpart of <see cref="WindowNow"/>. An alive late in
    /// transit, the last one too, reads the producer's clock early, and the window's start with it, which
    /// would let a reset through whose recovery asks from a later start once that alive no longer counts. An alive
    /// stamped near the end of time shows a clock that, read forward, is later than a long can say: it is read as
    /// <see cref="long.MaxValue"/>, which puts every checkpoint beyond the window, not as the overflowing sum, which would
    /// put the window's start before the epoch and let a reset through.
    /// </summary>
    private long LatestNow(Track track)
    {
        Stamp now = _clock.Stamp();
        long smallest = OffsetAt(track, now);
        foreach (Measured measured in track.Offsets)
        {
            smallest = Math.Min(smallest, measured.Offset.At(now));
        }

        return ReadBy(now, smallest);
    }

    /// <summary>
    /// The producer's clock at <paramref name="now"/> by an alive's <paramref name="offset"/>; <see cref="long.MaxValue"/>
    /// where an alive stamped near the end of time, read forward, shows one later than a long can say.
    /// </summary>
    private static long ReadBy(Stamp now, long offset)
        => offset < 0 && now.Wall > long.MaxValue + offset ? long.MaxValue : now.Wall - offset;

    /// <summary>
    /// Whether the next recovery of the producer is a full snapshot: the API rejected the starts asked from in a row
    /// (<see cref="Track.Rejections"/>), the client's start was refused as too old for the producer's stateful recovery
    /// window (<c>FullSnapshotAtStart</c>), or a gap of the producer's or of a lane's asks again for a
    /// recovery that was one (<see cref="Gap.Asked"/>); the producer's own gap takes the starts of a recovery that an
    /// unsubscribed alive renumbers it under (<see cref="AskedAgainFrom"/>), and keeps them when that recovery completes.
    /// </summary>
    private bool AsksFullSnapshot(Track track)
    {
        int rejections = track.Producer.StatefulRecoveryWindowInMinutes <= 0
            ? RejectionsBeforeFullSnapshotWithoutWindow
            : RejectionsBeforeFullSnapshot;
        if (track.Rejections >= rejections
            || _producers.FullSnapshotAtStart(track.Id)
            || (track.ProducerGap != null && track.ProducerGap.Asked.FullSnapshot()))
        {
            return true;
        }

        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            if (lane != null && lane.LaneGap != null && lane.LaneGap.Asked.FullSnapshot())
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a restart from the published resume point must ask for a full snapshot, wider than what the next
    /// request of the producer asks (<see cref="AsksFullSnapshot"/> stays the request rule): also while a session's lane
    /// for the producer may still hold messages of a completed full snapshot (<see cref="Lane.OwedMessages"/>), a genuine late start
    /// kept a full snapshot (<c>Lane.lateAsked</c>), or a disabled producer's lane kept one (<see
    /// cref="Lane.DisabledAsked"/>).
    /// </summary>
    private bool OwesFullSnapshot(Track track)
    {
        if (AsksFullSnapshot(track))
        {
            return true;
        }

        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            if (lane != null && (LaneAsked(lane).FullSnapshot() || lane.DisabledAsked.FullSnapshot()))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// <paramref name="point"/>, but no later than the producer's now as a point may be placed at it
    /// (<see cref="PointNow"/>): a timestamp from the producer's future, a component's fast clock or a
    /// bad value, moves neither a recovery nor a resume point past what the producer has sent. A point
    /// of 0, a full snapshot, or none stays as it is.
    /// </summary>
    private long Capped(Track track, long point) => point > 0 ? Math.Min(point, PointNow(track)) : point;

    /// <summary>
    /// The producer's clock now as its last alive shows it: the SDK's wall clock less that alive's
    /// offset, as of this moment. Two readings of one clock, for what is compared with the producer's own
    /// timestamps. Points are placed by <see cref="PointNow"/>.
    /// </summary>
    private long ProducerNow(Track track)
    {
        Stamp now = _clock.Stamp();
        return now.Wall - OffsetAt(track, now);
    }

    /// <summary>
    /// The producer's now as a point may be placed at it, as far as the SDK has evidence: the producer's
    /// clock as the alive dispatcher reads it, the last alive's mark plus the time since, so the earliest
    /// of the producer's clock as the alives of the last minute show it, within the second of jitter the
    /// dispatcher lets a stamp be ahead; and no later than the SDK's own clock. What a recovery's time
    /// is, which a completed recovery moves the checkpoints of the sessions that saw it to, what caps a
    /// recovery's start, the resume point and the client's start, and what a mark is held at. An alive
    /// stamped ahead moves none of them past it, and a producer's clock that runs ahead of the SDK's
    /// counts as the SDK's: it may step back, and then nothing placed by it lies after what the producer
    /// sends next. The cost, for a producer whose clock is really ahead, is that each recovery repeats up
    /// to that lead.
    /// </summary>
    private long PointNow(Track track) => PointAt(track, _clock.Stamp());

    /// <summary>The producer's clock at a reading, as <see cref="PointNow"/> places a point at it, by the last alive's mark.</summary>
    private static long PointAt(Track track, Stamp at)
        => Math.Min(at.Wall - Corrected(track, track.MarkOffset, at), at.Wall);

    /// <summary>
    /// The offset of the producer's clock, as of a reading. It was measured on an alive against the SDK's
    /// wall clock, and a step of that clock since moves it: see <see cref="ClockOffset.At"/>. Before the
    /// first alive there is no measure to correct.
    /// </summary>
    private static long OffsetAt(Track track, Stamp at) => Corrected(track, track.Offset, at);

    private static long Corrected(Track track, long offset, Stamp at)
        => track.LastAliveAt == 0 ? offset : ClockOffset.Corrected(offset, track.Skew, at);

    // ---- lost queues and discarded recoveries

    /// <summary>
    /// The session's queue lost what it held: it misses everything after its checkpoints, or after
    /// where a recovery began whose messages it may still have held, and a recovery or event recovery
    /// that waited for its snapshot complete will not see it. <paramref name="ended"/> is the epoch of the
    /// queue lost, 0 for one not named.
    /// </summary>
    private void QueueLost(SessionState session, StatusCause cause, long mono, long askedUpTo, long ended)
    {
        foreach (var entry in session.Lanes)
        {
            Lose(TrackOf(entry.Key), session, entry.Value, ended);
        }

        foreach (long producerId in session.Lanes.Keys)
        {
            MarkDown(TrackOf(producerId), cause);
        }

        NotSeen(session, mono, askedUpTo);
    }

    /// <summary>
    /// Where a lane's gap starts when its session's queue lost what it held: at its checkpoint, or
    /// earlier where a recovery began whose messages the queue may still have held. A session takes
    /// everything a recovery sent before the recovery's snapshot complete, so one that saw it, or that
    /// the recovery in flight waits for, needs nothing more: the recovery in flight is given up for it,
    /// and the gaps it covers stay open. A session that sees no snapshot complete - one opened after the
    /// recovery was asked for, or one taken out of it - may hold what the
    /// recovery in flight has sent so far, and what a completed one sent until it has taken something
    /// the producer sent after: see <see cref="Lane.OwedMessages"/>. What it held of them goes with the
    /// queue, so its gap goes back to where they began, a lost connection's and a reset's as a lost
    /// channel's; a later live message it took moved its checkpoint past that start, and says nothing of
    /// them. Once its checkpoint has passed what the last of them owes, a loss starts at the checkpoint
    /// again.
    /// </summary>
    private static long LostFrom(Track track, SessionState session, Lane lane)
    {
        long from = LossStart(session, lane);
        Active? active = track.ActiveRecovery;
        if (active != null && !active.Awaited.Contains(session.Info.Id()))
        {
            from = Math.Min(from, RecoveryStart(track, active));
        }

        return from;
    }

    /// <summary>
    /// What the recoveries whose messages a lost queue may have held asked from, each: one that asks for
    /// them again asks from no later than the earliest still inside the window.
    /// </summary>
    private static Starts LostAsked(Track track, SessionState session, Lane lane)
    {
        Starts asked = LaneAsked(lane);
        Active? active = track.ActiveRecovery;
        if (active != null && !active.Awaited.Contains(session.Info.Id()))
        {
            asked = asked.With(active.After);
        }

        return asked;
    }

    /// <summary>
    /// Where a loss of the session's queue opens the lane's gap: the lane's start (<see cref="LaneStart"/>),
    /// where it was late from included, or earlier where what the loss drops itself starts (<see cref="DropStart"/>).
    /// </summary>
    private static long LossStart(SessionState session, Lane lane)
        => Math.Min(LaneStart(lane), DropStart(session, lane));

    /// <summary>
    /// Where what a loss of the session's queue drops itself starts: where the lane's queue held from at
    /// the first delivery the session took and the machine has not handled yet, or at the lane's own last
    /// take, completions since accounted for (<see cref="StartAt"/>). A late start before it is where the
    /// queue's limit may have dropped messages already: they are gone, or were delivered, whatever happens
    /// to the queue now. The safety net checks its reset's window against this point, so that the recovery
    /// after the reset can repeat what the reset drops; the recovery starts at the lane's gap, clamped to
    /// the window, all the same.
    /// </summary>
    private static long DropStart(SessionState session, Lane lane)
    {
        long at = lane.LastAt != 0 ? Math.Min(session.Settled, lane.LastAt) : session.Settled;
        return StartAt(lane, at);
    }

    /// <summary>
    /// Where the lane's queue held from when it took a delivery at <paramref name="taken"/>, on the
    /// monotonic clock: the checkpoint it had then (<see cref="CheckpointAt"/>), or earlier where the
    /// completed recoveries began that it may still hold, while it may (<see cref="HeldFrom"/>): what a
    /// queue length limit drops of a late lane may be their messages too.
    /// </summary>
    private static long StartAt(Lane lane, long taken)
    {
        long from = CheckpointAt(lane, taken);
        Owed? owed = lane.OwedMessages;
        return owed != null && Owes(lane) ? Math.Min(from, owed.From) : from;
    }

    /// <summary>
    /// The checkpoint the lane had when it took a delivery at <paramref name="taken"/>, on the monotonic
    /// clock, as far as the completions since moved it: the one the earliest completion not before
    /// <paramref name="taken"/> moved on from, since a checkpoint only moves on. A completion in the same
    /// millisecond counts as after the take, which the clock cannot tell apart: the start is then the
    /// earlier one, which repeats what the lane had finished and skips nothing.
    /// </summary>
    private static long CheckpointAt(Lane lane, long taken)
    {
        foreach (Jump jump in lane.Jumps)
        {
            if (taken <= jump.At)
            {
                return Math.Min(lane.Checkpoint, jump.From);
            }
        }

        return lane.Checkpoint;
    }

    /// <summary>
    /// A completion at <paramref name="at"/>, on the monotonic clock, moves the lane's checkpoint on from where it is now: a
    /// delivery taken before it and handled after it started from there. <paramref name="repeat"/> is where the gap it closed began
    /// (<see cref="RepeatStart"/>), or <see cref="long.MaxValue"/> for none: a lane found late by such a delivery asks from there
    /// once more. Beyond <see cref="MaxJumps"/> the two oldest are joined, the earlier checkpoint and the earlier repeat
    /// with the later time: a delivery taken between them starts further back, which repeats what it had finished, and
    /// never skips what it had not.
    /// </summary>
    private static void AddJump(Lane lane, long at, long repeat)
    {
        List<Jump> jumps = lane.Jumps;
        jumps.Add(new Jump(at, lane.Checkpoint, repeat));
        if (jumps.Count > MaxJumps)
        {
            Jump first = jumps[0];
            jumps.RemoveAt(0);
            Jump second = jumps[0];
            jumps[0] = new Jump(second.At, first.From, Math.Min(first.Repeat, second.Repeat));
        }
    }

    /// <summary>The lane's queue is gone: where it was late from, its last take and its age were that queue's.</summary>
    private static void ForgetLateness(Lane lane)
    {
        lane.LateSet = false;
        lane.LateFrom = 0;
        lane.Repeat = long.MaxValue;
        lane.LateAsked = Starts.None;
        lane.Genuine = false;
        lane.LastAt = 0;
        lane.Age = UnknownAge;
    }

    /// <summary>
    /// The lane's queue lost what it held: its gap joins one from <see cref="LostFrom"/>. A recovery whose
    /// start the gap now reaches back to - whether from this loss or from where a reset handed over earlier
    /// fixed it - counts as discarded by the session, as when its dispatcher tells so: what it may have
    /// discarded of it from the queue that went, told only now, asks for nothing the gap does not already
    /// ask for. The gap takes where the lane was late from with it; what the lane took, and how old, was of
    /// the queue that is gone - unless it took a delivery of a later queue already, handled before the loss -
    /// so the new one has none yet, and a lane that has taken nothing counts as on time.
    /// </summary>
    /// <param name="track">the producer of the lane.</param>
    /// <param name="session">the session whose queue lost what it held.</param>
    /// <param name="lane">the session's lane of the producer.</param>
    /// <param name="ended">the epoch of the queue lost, 0 for one not named</param>
    private void Lose(Track track, SessionState session, Lane lane, long ended)
    {
        int id = session.Info.Id();
        Active? active = track.ActiveRecovery;
        Gap gap = OpenGap(track, lane.LaneGap, LostFrom(track, session, lane), false);
        RepeatInto(gap, lane);
        gap.Asked = gap.Asked.With(LostAsked(track, session, lane));
        if (active != null && active.Awaited.Contains(id) && !active.Seen.Contains(id))
        {
            // the recovery waits for this session's snapshot complete, which went with its queue: it is given up next
            // (notSeen), and the gap asks for it again from where it asked, as askedAgainFrom has the gaps it covers
            // do; this one is numbered anew, so it is not among them
            gap.Asked = gap.Asked.With(active.After);
        }

        lane.LaneGap = gap;
        lane.Above = false;
        if (ended == 0 || lane.EvidenceEpoch <= ended)
        {
            ForgetLateness(lane);
        }

        long start = RequestStart(gap);
        if (active != null && !active.Awaited.Contains(id) && start <= RecoveryStart(track, active))
        {
            active.Discarded.Add(id);
        }

        foreach (Finished finished in track.FinishedList)
        {
            if (start <= finished.From)
            {
                finished.Discarded.Add(id);
            }
        }
    }

    /// <summary>
    /// The session will not see the snapshot completes it has not seen yet: the recoveries and event
    /// recoveries waiting for them are given up, and asked for again as far as anything is missing.
    /// </summary>
    /// <param name="session">the session that will see no more snapshot completes.</param>
    /// <param name="mono">the monotonic clock now.</param>
    /// <param name="askedUpTo">
    /// the recoveries asked for up to this request in the order sent are given up as well, those the
    /// session did not wait for included: what they sent went with its queue, and one that stays in
    /// flight holds back the recovery that repeats it. 0 for none.
    /// </param>
    private void NotSeen(SessionState session, long mono, long askedUpTo)
    {
        int id = session.Info.Id();
        GiveUpEvents(id);
        foreach (long producerId in session.Lanes.Keys)
        {
            Track track = TrackOf(producerId);
            Active? active = track.ActiveRecovery;
            if (active != null)
            {
                if (active.Awaited.Contains(id) && !active.Seen.Contains(id))
                {
                    GiveUp(track, mono, "its snapshot went with session " + id + "'s queue", true);
                }
                else if (active.Seq <= askedUpTo)
                {
                    GiveUp(track, mono, "what it sent went with session " + id + "'s queue, in the reset", true);
                }
            }

            MaybeRequest(track, mono);
        }
    }

    /// <summary>
    /// A producer with a gap that stands for a recovery a session discarded is down for it, with its own cause,
    /// once it can be told: it was disabled when the gap opened, or it came up meanwhile. A processing delay
    /// does not lift it.
    /// </summary>
    private void DownWhileDropped(Track track)
    {
        if ((!track.Down || track.Cause == StatusCause.ProcessingDelay) && HasDroppedGap(track))
        {
            MarkDown(track, StatusCause.RecoveryDiscarded);
        }
    }

    private bool HasDroppedGap(Track track)
    {
        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            if (lane != null && lane.LaneGap != null && lane.LaneGap.Dropped)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The session leaves the recovery: it has the gap that asks for the recovery again, and the recovery no
    /// longer waits for its snapshot complete. A marker of the session that follows completes nothing, as it
    /// is no awaited session, but it still says the API took the request; a lost channel gives nothing up for
    /// it, as the recovery awaits nothing of it, and merges its loss into the gap; its checkpoint does not
    /// move; and a reset of its own that asked for the recovery is cancelled, as when it has what the recovery
    /// sent. The producer is down for the gap, with its own cause. When it was the last session awaited the
    /// recovery ends as it does when the last one closes, and counts no failure: the gap, which no recovery in
    /// flight covers, asks again.
    /// </summary>
    private void TakeOutOfRecovery(Track track, Active active, SessionState session)
    {
        long mono = Mono();
        RetryWhatWasDropped(track, session, RecoveryStart(track, active), Starts.Of(active.After));
        active.Awaited.Remove(session.Info.Id());
        active.TookOut = true;
        PendingReset? pending = session.Pending;
        if (pending != null && Asks(pending, track, active))
        {
            CancelResetQuietly(session, mono);
        }

        DownWhileDropped(track);
        _log.TakenOutOfRecovery(active.RequestId, track.Id, session.Info.Id());
        if (track.ActiveRecovery == active
            && active.Seen.IsSupersetOf(active.Awaited)
            && (active.Accepted || active.Seen.Count > 0))
        {
            Complete(track, active, mono, true);
        }
    }

    /// <summary>
    /// The session's lane has a gap that asks for the recovery again: from the earliest of where the recovery
    /// started, where the producer's gap started when the recovery covered it, and where the lane's own gap
    /// started, which a recovery that was asked for with a window's clamp may have moved on. The gap is merged
    /// with the lane's, so the earlier start is kept, and it has a new number, later than anything the recovery
    /// covers, so it stays open when the recovery ends. A recovery that was a full snapshot asks for one again
    /// (<see cref="Gap.Asked"/>): the gap keeps the start of what is outstanding, which the resume point
    /// published for it counts from, and the request asks for a full snapshot whatever that start is.
    /// </summary>
    private void RetryWhatWasDropped(Track track, SessionState session, long from, Starts asked)
    {
        Lane lane = session.Lanes[track.Id];
        Gap gap = OpenGap(track, lane.LaneGap, from, false);
        gap.Dropped = true;
        gap.Asked = gap.Asked.With(asked);
        lane.LaneGap = gap;
    }

    /// <summary>
    /// A discard told of a recovery the session's gap already asks for again, after its own first telling or
    /// after a lost queue went back to where the recovery began: the gap is not renumbered, so the retry
    /// already asked for still covers it, but it stands for a discarded recovery while it reaches back to the
    /// recovery's start, and the producer is down for it - after the loss of a disabled producer's queue, which
    /// put nothing down, once it is enabled.
    /// </summary>
    private static void DroppedAgain(Track track, SessionState session, long from)
    {
        Gap? gap = session.Lanes[track.Id].LaneGap;
        if (gap != null && RequestStart(gap) <= from)
        {
            gap.Dropped = true;
        }
    }

    /// <summary>
    /// A session that takes no snapshot completes discarded a message of a recovery of the producer the actor
    /// asked for and the machine no longer remembers: a completed recovery that left the last eight, or a
    /// request that ended without completing, which the machine cannot tell from it once it has forgotten
    /// them. While the lane may still hold what a completed recovery sent (<see cref="Owes"/>), the request may
    /// be one of those, and the lane gets the gap from where its queue may hold them from
    /// (<see cref="HeldFrom"/>), as for a completed recovery the machine remembers; the cost when it was none
    /// of them is one recovery more. Once per request among the lane's last eight such, so one told again asks
    /// for nothing the gap does not ask for; a completed recovery whose discard the lane told while the machine
    /// remembered it is among them once it is forgotten. A lane that has passed what every completed recovery
    /// sent holds none of their messages any more: the request was none of them.
    /// </summary>
    private void ForgottenDiscarded(Track track, SessionState session, long requestId)
    {
        Lane lane = session.Lanes[track.Id];
        if (!Owes(lane))
        {
            return;
        }

        long from = HeldFrom(lane);
        if (lane.ForgottenDiscards.Contains(requestId))
        {
            DroppedAgain(track, session, from);
            DownWhileDropped(track);
            return;
        }

        RememberDiscard(lane.ForgottenDiscards, requestId);
        RetryWhatWasDropped(track, session, from, HeldAsked(lane));
        DownWhileDropped(track);
        MaybeRequest(track, Mono());
    }

    /// <summary>
    /// A completed recovery the machine forgets: the sessions whose discard of it was told already, or that
    /// lost their queue back to where it began, keep its request id among their forgotten discards, so the
    /// discard told again once it is forgotten asks for nothing the lane's gap does not already ask for (see
    /// <see cref="ForgottenDiscarded"/>), as it asked for nothing while it was remembered.
    /// </summary>
    private void ForgetDiscards(Track track, Finished forgotten)
    {
        foreach (int id in forgotten.Discarded)
        {
            SessionState? session = _sessions.GetValueOrDefault(id);
            Lane? lane = session?.Lanes.GetValueOrDefault(track.Id);
            if (lane != null && !lane.ForgottenDiscards.Contains(forgotten.RequestId))
            {
                RememberDiscard(lane.ForgottenDiscards, forgotten.RequestId);
            }
        }
    }

    /// <summary>Remembers <paramref name="one"/> first, keeping at most <see cref="EndedRemembered"/>.</summary>
    private static void RememberDiscard(LinkedList<long> remembered, long one)
    {
        remembered.AddFirst(one);
        if (remembered.Count > EndedRemembered)
        {
            remembered.RemoveLast();
        }
    }

    /// <summary>Whether <paramref name="ended"/> still remembers this request id.</summary>
    private static bool HasEnded(LinkedList<Ended> ended, long requestId)
    {
        foreach (Ended one in ended)
        {
            if (one.RequestId == requestId)
            {
                return true;
            }
        }

        return false;
    }
}
