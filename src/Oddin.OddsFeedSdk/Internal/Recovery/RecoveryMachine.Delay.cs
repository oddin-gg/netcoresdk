using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal sealed partial class RecoveryMachine
{
    /// <summary>
    /// Whether the only gaps the producer has are those that lateness alone opened, and either the last recovery of
    /// such a gap went out less than <see cref="DelayRecoveryEvery"/> maximum inactivities ago (<see
    /// cref="Track.DelayNotBefore"/>) or a lane of the producer is late now: at most one recovery of what lateness may have
    /// dropped goes out in that time, whatever became of the last, so a retry after a refusal waits for it too; and
    /// none goes out while a lane that receives it has taken nothing for longer than the limit since the last look at
    /// the clock, or keeps a late start. The recovery goes to every session that receives the producer, and would land
    /// behind the backlog of a late one, whose snapshot complete the queue's limit could drop with it: a lane with a
    /// gap takes the gap back into its late start at the next look, and one without waits for its own gap, which the
    /// same recovery then covers. A gap of any other cause, the producer's own included, is asked for as soon as the
    /// ordinary rules allow, and takes the delay gap with it.
    /// </summary>
    private bool DelayHeld(Track track, long mono)
    {
        if (track.ProducerGap != null)
        {
            return false;
        }

        bool delayOnly = false;
        bool late = false;
        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            if (lane == null)
            {
                continue;
            }

            if (lane.LaneGap != null)
            {
                if (!lane.LaneGap.OnlyLate)
                {
                    return false;
                }

                delayOnly = true;
            }

            // quiet now, or keeping a late start: late again since its gap opened (a recovery that covered it ended
            // meanwhile), or still late while another lane caught up
            late |= Quiet(track, lane, mono) || lane.LateSet;
        }

        return delayOnly && (mono < track.DelayNotBefore || late);
    }

    /// <summary>
    /// A genuine late start the lane kept through the disable joins the enable's gap, which starts no later, as its
    /// disabled start took it in (<see cref="LostFrom"/>): the one recovery the enable asks for covers both, and counts as
    /// a delay recovery for the interval. A lane still late after the enable shows it again, and keeps a new late
    /// start; one that is not genuine stays, and is dropped once the lane is on time, as any.
    /// </summary>
    private void LateIntoEnableGap(Lane lane)
    {
        Gap gap = lane.LaneGap!;
        gap.From = Math.Min(gap.From, GapStart(lane.LateFrom));
        RepeatInto(gap, lane);
        gap.LateFrom = gap.FromLate ? Math.Min(gap.LateFrom, lane.LateFrom) : lane.LateFrom;
        gap.FromLate = true;
        gap.Asked = gap.Asked.With(lane.LateAsked);
        lane.LateSet = false;
        lane.LateFrom = 0;
        lane.Repeat = long.MaxValue;
        lane.LateAsked = Starts.None;
        lane.Genuine = false;
    }

    /// <summary>
    /// A disabled producer sends the safety net no samples: a window of stale samples its lanes had
    /// begun does not wait for it to be enabled again, and a session that lags stops lagging without it.
    /// </summary>
    private void ForgetStaleWindows(Track track)
    {
        bool first = !track.DisabledNoticed;
        track.DisabledNoticed = true;
        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            if (lane != null)
            {
                lane.Above = false;
                lane.Age = UnknownAge;
                // a sample taken before now, still on its way, would put back what is forgotten
                lane.ForgottenAt = Mono();
                if (first)
                {
                    // no sample of the producer will say it caught up, whether its lane was over the limit or not
                    StopLaggingIfCaughtUp(session, Mono());
                }
            }
        }
    }

    private void Sample(SessionState session, Lane lane, Track track, long generatedAt, Stamp taken)
    {
        if (taken.Mono <= lane.ForgottenAt)
        {
            // taken before the lane's producer was seen disabled, and its state forgotten: not what it is now
            return;
        }

        long mono = Mono();
        if (!OffsetFresh(track, mono))
        {
            lane.Age = UnknownAge;
            lane.SampledAt = Math.Max(lane.SampledAt, taken.Mono);
            lane.Above = false;
            return;
        }

        long age = taken.Wall - generatedAt - OffsetAt(track, taken);
        if (age > Millis(_settings.StaleLimit) && taken.Mono < lane.JudgedAt)
        {
            // taken before a sample the window was already judged by: it says nothing of how long the lane has been
            // stale, as the newer one is on time or began the window, and it does not replace its age
            return;
        }

        lane.Age = age;
        lane.SampledAt = Math.Max(lane.SampledAt, taken.Mono);
        if (age > Millis(_settings.MaxInactivity))
        {
            SeenLate(track, lane, taken.Mono);
        }

        if (track.ActiveRecovery != null
            || HasGaps(track)
            || session.Pending != null
            || session.Underway != 0
            || taken.Mono <= PausedUntil(track))
        {
            // a recovery's snapshot ahead of a live message makes it old, on every session
            lane.Above = false;
            return;
        }

        if (age <= Millis(_settings.StaleLimit))
        {
            lane.Above = false;
            lane.JudgedAt = Math.Max(lane.JudgedAt, taken.Mono);
            StopLaggingIfCaughtUp(session, mono);
            return;
        }

        lane.JudgedAt = taken.Mono;
        if (!lane.Above || lane.AboveSince <= PausedUntil(track))
        {
            // a window that began before the recovery ended, or before the offset was fresh again, does not count that
            // time
            lane.Above = true;
            lane.AboveSince = taken.Mono;
        }
        else if (taken.Mono - lane.AboveSince >= Millis(_settings.StaleWindow))
        {
            Trigger(session, track, age, mono);
        }
    }

    /// <summary>
    /// Samples taken up to this time are not the safety net's: a recovery of the producer was in
    /// flight, or its clock offset was stale and an alive has made it fresh again.
    /// </summary>
    private static long PausedUntil(Track track) => Math.Max(track.PausedUntil, track.OffsetFreshAt);

    /// <summary>Whether the offset is recent enough to correct ages with: an alive within two intervals.</summary>
    private static bool OffsetFresh(Track track, long mono)
        => track.LastAliveAt != 0 && mono - track.LastAliveAt <= 2 * track.AliveInterval;

    /// <summary>
    /// Whether a session processes the producer late: its last sample older than the maximum inactivity, or nothing
    /// taken for that long while alives say the producer sends. Each session is judged by what it took itself. A
    /// session that has taken nothing yet counts as on time, and the silence counts from the producer's last enable
    /// when that is later: the session dropped what it sent while the client had it disabled, which is recovered as
    /// such, and is no more silent for that. Late takes an up producer down for the processing delay,
    /// as in 0.0.x; that is the producer's status, on every sample, a recovery's replay included.
    ///
    /// <para>Where a lane was late from is kept by <see cref="ObserveLate"/>, from the deliveries that prove it, and here by a
    /// lane that takes nothing while alives flow on a bound queue for longer than the limit since its last take: from
    /// the checkpoint it had then. That silence is genuine when it outlasts the limit with the time the session spent
    /// on replayed messages taken out. No gap opens, and nothing is asked, while it is late: a recovery then would
    /// land behind the backlog, and could be dropped from the queue with it. The lane opens a gap from there when it
    /// is on time again (<see cref="OnTimeAgain"/>), if the start is genuine and the producer's last delay recovery went
    /// out <see cref="DelayRecoveryEvery"/> maximum inactivities ago or more; one that is not genuine, every late
    /// delivery of it explained by replay traffic, is dropped then, and the producer comes up as in 0.0.x. The
    /// producer stays down for the processing delay until the recovery of a genuine start completes. While the
    /// recovery of the lane's own gap is in flight the lane keeps its late start: joined with that gap, it would give
    /// the gap a new number, the completion would leave it open, and the same start would be asked for after every
    /// such recovery.</para>
    ///
    /// <para>A change of the delayed flag that no change of the producer's state carries is told at the cause level
    /// only, so 0.0.x's callback hears the same as before, and the status the client reads keeps the flag it was
    /// told with. Taking the producer down for the processing delay between ticks (<see cref="LateAgain"/>,
    /// <see cref="BringUp"/>) tells whether a session is late now (<see cref="AnyLate"/>), not the flag of the last
    /// tick.</para>
    /// </summary>
    private void CheckDelay(Track track, long mono)
    {
        bool delayed = false;
        bool opened = false;
        bool held = false;
        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            if (lane == null)
            {
                continue;
            }

            bool quiet = Quiet(track, lane, mono);
            bool late = IsLate(track, lane, mono);
            if (late)
            {
                SeenLate(track, lane, mono);
            }

            if (quiet && Bound(session))
            {
                LateWhileQuiet(session, track, lane, mono);
            }

            if (late)
            {
                delayed = true;
            }
            else if (OnTimeAgain(track, lane, mono))
            {
                if (!lane.Genuine)
                {
                    // every late delivery of the spell was explained by replay traffic
                    DropLateStart(lane);
                }
                else if (mono >= track.DelayNotBefore && (lane.LaneGap == null || !Covered(track, lane.LaneGap)))
                {
                    LateAgain(track, lane, mono);
                    opened = true;
                }
                else
                {
                    // on time, but the last recovery of what lateness may have dropped went out less than the
                    // interval ago, or the recovery of the lane's own gap is in flight, which its late start would
                    // keep open past the completion: the lane keeps its late start, and the producer stays down for
                    // the delay
                    held = true;
                }
            }
        }

        track.Delayed = delayed;
        if ((delayed || held || AnyLateStart(track)) && !track.Down)
        {
            // a late start kept needs on-time evidence and its own recovery, whatever the current measurement
            // says (the offset may have lapsed): the producer is down for it
            MarkDown(track, StatusCause.ProcessingDelay);
        }
        else if (!delayed
                 && track.Down
                 && track.Cause == StatusCause.ProcessingDelay
                 && track.ActiveRecovery == null
                 && !(opened || HasDownGaps(track) || AnyLateStart(track)))
        {
            // a recovery in flight brings it up, when every session it awaits has taken its snapshot complete: the
            // delay clearing before then, and the gaps the recovery covers gone with a marker, says nothing of the
            // replay a session may still be working through
            MarkUp(track, StatusCause.DelayStabilized);
        }

        if (track.Told && track.ToldDelayed != track.Delayed && EnabledAsHeard(track))
        {
            // the flag flipped with no change of the producer's state to carry it: told at the cause level
            Tell(track, new ProducerStatusChange(track.Id, track.Down, track.Delayed, track.Cause, Wall()), false);
        }
    }

    /// <summary>
    /// Whether a session processes the producer late now: its last sample older than the maximum inactivity with the
    /// offset fresh, or nothing taken for that long while alives say the producer sends.
    /// </summary>
    private bool IsLate(Track track, Lane lane, long mono)
        => (lane.Age != UnknownAge && lane.Age > Millis(_settings.MaxInactivity) && OffsetFresh(track, mono))
           || Quiet(track, lane, mono);

    /// <summary>Whether any session's lane of the producer is late now.</summary>
    private bool AnyLate(Track track, long mono)
    {
        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            if (lane != null && IsLate(track, lane, mono))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A quiet lane of a bound queue is late from where it held from at its last take. Genuine when the silence
    /// (<see cref="SilentFrom"/>) outlasts the limit with what the session spent on replayed messages meanwhile taken out:
    /// a replay taken since the producer's enable excuses a silence since then, whatever came before the disable.
    /// </summary>
    private void LateWhileQuiet(SessionState session, Track track, Lane lane, long mono)
    {
        long limit = Millis(_settings.MaxInactivity);
        long silent = SilentFrom(track, lane);
        bool genuine = mono - silent - session.Replayed.Within(silent, mono) > limit;
        LateFound(track, lane, StartAt(lane, lane.LastAt), RepeatAt(lane, lane.LastAt), HeldAsked(lane), mono, genuine);
    }

    /// <summary>
    /// A live delivery or an alive the session took on its current queue, older than the maximum inactivity when it
    /// was taken, by the producer's clock with its offset fresh, is late (<see cref="Judge"/>). Its start, <paramref name="from"/>, is
    /// where the lane's queue held from before the delivery moved the checkpoint (<see cref="StartAt"/>): what the session
    /// had finished before it. <paramref name="repeat"/> is where a gap a recovery completed since the take closed began (<see
    /// cref="RepeatAt"/>). <paramref name="asked"/> is what the recoveries it may still hold asked from (<see cref="HeldAsked"/>), read at
    /// the same time: the delivery itself may be the one that passes what they owe.
    /// </summary>
    private void ObserveLate(
        SessionState session,
        Lane lane,
        Track track,
        long generatedAt,
        Stamp taken,
        long from,
        long repeat,
        Starts asked)
    {
        if (!OffsetFresh(track, Mono()))
        {
            return;
        }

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

    /// <summary>
    /// What a delivery the session took at <paramref name="at"/>, on the monotonic clock, <paramref name="age"/> old, tells of the lane's
    /// queue. Late, it is a possible start of what the queue may have dropped, <paramref name="from"/>: where the lane's queue
    /// held from when it was taken; and <paramref name="repeat"/>, where a gap a recovery completed since the take closed began.
    /// It is genuine when the wait, less the time the session spent on replayed messages in it, is still longer than
    /// the limit: the queue was behind on its own. Every replayed message counts, of whichever producer; nothing it is
    /// judged by is taken back later. <paramref name="from"/>, <paramref name="repeat"/> and <paramref name="asked"/> are what the lane held before the
    /// delivery.
    /// </summary>
    private void Judge(
        SessionState session, Lane lane, Track track, long age, long at, long from, long repeat, Starts asked)
    {
        long limit = Millis(_settings.MaxInactivity);
        if (age <= limit)
        {
            return;
        }

        bool genuine = age - session.Replayed.Within(at - age, at) > limit;
        LateFound(track, lane, from, repeat, asked, at, genuine);
    }

    /// <summary>
    /// The lane is late where its queue may have lost messages to a queue length limit: it keeps <paramref name="from"/>, the
    /// earliest own start while it stays late, or turns late again before it was used, and <paramref name="repeat"/>, where a gap
    /// a completed recovery closed began, to ask from once more; at <paramref name="at"/>, on the monotonic clock; <paramref name="genuine"/>
    /// says the queue was behind on its own (<see cref="Lane.Genuine"/>), and is never taken back. Neither start is
    /// merged into the other. A lane with a gap that only its lateness opened, and that no recovery in flight covers,
    /// takes it back into the late start: a recovery sent into the renewed backlog could be cut from the queue with
    /// it. That gap came of a genuine spell, and the start stays one. What the recoveries asked from whose messages the
    /// queue may hold then, <paramref name="asked"/>, is kept with the start (<see cref="Lane.LateAsked"/>): a start that reaches back
    /// to them asks for them again from no later than the earliest still inside the window, as a lost queue's. The
    /// caller reads it with <paramref name="from"/>, before a delivery moves the lane's stamp, which ends what the lane may hold.
    ///
    /// <para>Late while a recovery of the producer's own gap is in flight, it repeats from no later than that gap: what
    /// the recovery sent may have been dropped, whether the lane is on time again or loses its queue before the
    /// completion. Not a lane whose queue was lost since the request: the recovery sent nothing to the new one.</para>
    /// </summary>
    private static void LateFound(
        Track track, Lane lane, long from, long repeat, Starts asked, long at, bool genuine)
    {
        Gap? gap = lane.LaneGap;
        if (gap != null && gap.OnlyLate && !Covered(track, gap))
        {
            from = Math.Min(from, gap.From);
            repeat = Math.Min(repeat, gap.Repeat);
            lane.LaneGap = null;
            genuine = true;
            lane.LateAsked = lane.LateAsked.With(gap.Asked);
        }

        Active? active = track.ActiveRecovery;
        if (active != null && (lane.LaneGap == null || Covered(track, lane.LaneGap)))
        {
            repeat = Math.Min(repeat, RepeatStart(track.ProducerGap, active));
        }

        lane.LateFrom = lane.LateSet ? Math.Min(lane.LateFrom, from) : from;
        lane.Repeat = lane.LateSet ? Math.Min(lane.Repeat, repeat) : repeat;
        lane.LateAsked = lane.LateAsked.With(asked);
        lane.LateSet = true;
        lane.Genuine |= genuine;
        lane.LateAt = Math.Max(lane.LateAt, at);
    }

    /// <summary>
    /// The lane's last sample shows it late, at <paramref name="at"/> on the monotonic clock, whether or not that sample may set
    /// a new start (it may have queued behind a replay): a gap that only its lateness opened, and that nothing asked
    /// for, goes back into the late start, as a request for it would reach the backlog the lane has just shown.
    /// </summary>
    private static void SeenLate(Track track, Lane lane, long at)
    {
        if (lane.LateSet)
        {
            // a late start kept is released only by a sample taken after the lane was last found late
            lane.LateAt = Math.Max(lane.LateAt, at);
        }

        Gap? gap = lane.LaneGap;
        if (gap != null && gap.OnlyLate && !Covered(track, gap))
        {
            // taken back, genuine as it was
            LateFound(track, lane, gap.From, gap.Repeat, HeldAsked(lane), at, false);
        }
    }

    /// <summary>Whether the producer's recovery in flight covers the gap.</summary>
    private static bool Covered(Track track, Gap gap)
    {
        Active? active = track.ActiveRecovery;
        return active != null && gap.Seq <= active.Covers;
    }

    /// <summary>
    /// Whether a lane that keeps where it was late from is on time on evidence: a sample on its queue taken after it
    /// was last found late, within the limit, with the producer's clock offset fresh, the lane not quiet, and the
    /// feed not closing.
    /// </summary>
    private bool OnTimeAgain(Track track, Lane lane, long mono)
    {
        return lane.LateSet
               && lane.Age != UnknownAge
               && lane.Age <= Millis(_settings.MaxInactivity)
               && !Quiet(track, lane, mono)
               && lane.SampledAt >= lane.LateAt
               && OffsetFresh(track, mono)
               && !_closing;
    }

    /// <summary>
    /// A lane that was late is on time: what its queue may have lost meanwhile is asked for, from its late start.
    /// The gap is joined with the one open, with a new number, so a recovery in flight does not cover it. It is
    /// opened only when the producer's last delay recovery went out the interval ago or more and no recovery in flight
    /// covers the lane's open gap (<see cref="CheckDelay"/>), or when a recovery goes out for another reason and covers it
    /// (<see cref="Request(Track, long)"/>). A gap the safety net opened for its reset starts at the lane's start already, the late start
    /// with it: joined, it stays the net's, or the net's own request would cancel the reset. An up producer goes down
    /// for the processing delay, the status saying whether any session is late now.
    /// </summary>
    private void LateAgain(Track track, Lane lane, long mono)
    {
        Gap? open = lane.LaneGap;
        bool alone = open == null || open.OnlyLate;
        long lateFrom = open != null && open.FromLate ? Math.Min(lane.LateFrom, open.LateFrom) : lane.LateFrom;
        bool netsOwn = open != null && open.PendingReset && open.From <= lane.LateFrom;
        Gap gap = OpenGap(track, open, lane.LateFrom, netsOwn);
        RepeatInto(gap, lane);
        gap.FromLate = true;
        gap.LateFrom = lateFrom;
        gap.OnlyLate = alone;
        gap.Asked = gap.Asked.With(lane.LateAsked);
        lane.LaneGap = gap;
        lane.LateSet = false;
        lane.LateFrom = 0;
        lane.Repeat = long.MaxValue;
        lane.LateAsked = Starts.None;
        lane.Genuine = false;
        _log.OnTimeAgain(track.Id);
        if (!track.Down)
        {
            MarkDown(track, StatusCause.ProcessingDelay, AnyLate(track, mono));
        }
    }

    /// <summary>Forgets a late start that is not genuine, the lane being on time again: its spell waited behind replays.</summary>
    private static void DropLateStart(Lane lane)
    {
        lane.LateSet = false;
        lane.LateFrom = 0;
        lane.Repeat = long.MaxValue;
        lane.LateAsked = Starts.None;
    }

    /// <summary>
    /// Whether the lane has taken nothing of the producer for longer than the limit while its alives say it sends,
    /// since <see cref="SilentFrom"/>.
    /// </summary>
    private bool Quiet(Track track, Lane lane, long mono)
        => lane.LastAt != 0
           && mono - SilentFrom(track, lane) > Millis(_settings.MaxInactivity)
           && AliveRecent(track, mono);

    /// <summary>
    /// Where a lane's silence counts from, on the monotonic clock: its last take, or the producer's last enable when
    /// that is later. The session dropped what the producer sent while the client had it disabled, which the enable's
    /// gap recovers, and is no more silent, nor late, for that.
    /// </summary>
    private static long SilentFrom(Track track, Lane lane) => Math.Max(lane.LastAt, track.EnabledAt);

    /// <summary>Whether the session has a bound queue: not lost, not being replaced by a reset.</summary>
    private static bool Bound(SessionState session)
        => !session.Lost && session.Underway == 0;

    /// <summary>
    /// Whether a lane of the producer keeps where it was late from: a late start, or a genuine one folded into a gap
    /// the safety net opened for a reset it has not made, which keeps no producer down by itself. Each keeps the
    /// producer down for the processing delay.
    /// </summary>
    private bool AnyLateStart(Track track)
    {
        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            if (lane != null && (lane.LateSet || (lane.LaneGap != null && lane.LaneGap.PendingReset && lane.LaneGap.FromLate)))
            {
                return true;
            }
        }

        return false;
    }
}
