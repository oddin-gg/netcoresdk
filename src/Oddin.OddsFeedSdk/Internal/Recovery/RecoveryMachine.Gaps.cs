using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal sealed partial class RecoveryMachine
{
    /// <summary>
    /// A gap from <paramref name="from"/>, joined with the one open: the earlier start, and a new
    /// number, since what is missing now is missing after any recovery already asked for.
    /// </summary>
    private Gap OpenGap(Gap? open, long from)
    {
        from = GapStart(from);
        if (open == null)
        {
            return new Gap(from, ++_gapSeq);
        }

        open.From = Math.Min(open.From, from);
        open.Seq = ++_gapSeq;
        // later (recovery-5): a gap joined with another is no longer only a late lane's
        return open;
    }

    /// <summary>
    /// <see cref="OpenGap(Gap?, long)"/> for a gap of the producer's, which its recovery in flight may
    /// cover: a gap numbered anew is no longer covered, and should the recovery be given up it would not
    /// ask for it again from where it asked, as <see cref="AskedAgainFrom"/> has the gaps it covers do.
    /// The gap takes where the recovery asked first.
    /// </summary>
    private Gap OpenGap(Track track, Gap? open, long from)
    {
        Active? active = track.ActiveRecovery;
        if (open != null && active != null && open.Seq <= active.Covers)
        {
            open.Asked = open.Asked.With(active.After);
        }

        return OpenGap(open, from);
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
        // a bad stamp may have placed the first alive before 1970: no start to ask from
        long unseen = track.FirstPoint > 0 ? Math.Min(fallback, track.FirstPoint) : fallback;
        long from = track.SafePoint > 0 ? track.SafePoint : unseen;
        if (from > 0)
        {
            track.ProducerGap = OpenGap(track, track.ProducerGap, from);
        }
    }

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
    /// unprocessed, as <see cref="HeldFrom"/> says. A recovery in flight needs nothing of its own: the
    /// gaps it covers are open until it completes. Unclamped, so a client that resumes from it misses
    /// nothing; <see cref="NoPoint"/> when no session receives the producer.
    /// </summary>
    private long ResumePoint(Track track)
    {
        // later (recovery-5): a disable before the producer's first alive holds the point at the disable as well
        return HeldPoint(track);
    }

    /// <summary>
    /// The resume point as the client may keep it: <see cref="ResumePoint"/>, and 0 while the producer
    /// owes a full snapshot. While the producer owes a full snapshot (<see cref="OwesFullSnapshot"/>),
    /// the point is what a restart must ask for to get it: 0, a full snapshot, or, with an initial
    /// snapshot interval, the timed point itself, since 0 would be read as a cold start by a restart
    /// (<see cref="OwedPoint"/>). The point may move on again once the obligation is gone.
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

        // later (recovery-5): a disable before the first alive keeps the point at the cold start
        return point;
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
                // later (recovery-5): the lane's disabled start and its start to repeat
                long held = LaneStart(lane);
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
                    // later (recovery-5): the gap's late start
                }

                // later (recovery-5): the lane's late start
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

    /// <summary>Gaps that keep the producer down.</summary>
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
            // later (recovery-5): a disabled start
            // later (recovery-6): a gap of a reset not made yet
            if (gap != null)
            {
                return true;
            }
        }

        return false;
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
    /// Where a recovery would have to start for the lane to miss nothing: where its queue may still
    /// hold from (<see cref="HeldFrom"/>).
    /// </summary>
    private static long LaneStart(Lane lane)
    {
        long start = HeldFrom(lane);
        // later (recovery-5): the lane's late start
        return start;
    }

    /// <summary>
    /// What the recoveries whose messages the lane's queue may hold asked from, each, the late start's included.
    /// </summary>
    private static Starts LaneAsked(Lane lane)
    {
        // later (recovery-5): the late start's asked
        return HeldAsked(lane);
    }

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
    private static long RequestStart(Gap gap)
    {
        // later (recovery-5): the gap's repeat
        return gap.From;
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
    /// Where a recovery starts: the oldest open gap, capped at the producer's now; for none, the initial
    /// snapshot interval when set, else 0 for a full snapshot.
    /// </summary>
    private long After(Track track, long oldestGap)
    {
        // later (recovery-4): the window clamp and the floor of a rejected start
        if (oldestGap == 0 || AsksFullSnapshot(track))
        {
            return 0;
        }

        return Capped(track, oldestGap);
    }

    /// <summary>
    /// Whether the next recovery of the producer is a full snapshot: the client's start was refused as
    /// too old for the producer's stateful recovery window, or a gap of the producer's or of a lane's
    /// asks again for a recovery that was one (<see cref="Gap.Asked"/>); the producer's own gap takes
    /// the starts of a recovery that an unsubscribed alive renumbers it under
    /// (<see cref="AskedAgainFrom"/>).
    /// </summary>
    private bool AsksFullSnapshot(Track track)
    {
        // later (recovery-4): the rejections of a start in a row
        if (_producers.FullSnapshotAtStart(track.Id)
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
    /// Whether a restart from the published resume point must ask for a full snapshot, wider than what
    /// the next request of the producer asks (<see cref="AsksFullSnapshot"/> stays the request rule):
    /// also while a session's lane for the producer may still hold messages of a completed full snapshot
    /// (<see cref="Lane.OwedMessages"/>).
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
            // later (recovery-5): a disabled producer's lane kept a full snapshot
            if (lane != null && LaneAsked(lane).FullSnapshot())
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
}
