namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal sealed partial class RecoveryMachine
{
    // ---- the safety net

    /// <summary>
    /// The session has been too far behind for the window: a recovery for each of its enabled
    /// producers first, the reset once the API has accepted them all. Spent, the session is lagging
    /// instead.
    ///
    /// <para>The reset drops the backlog of every producer the session receives, and what it drops of a
    /// producer is repeated only by the recovery asked for after it. So the net starts only when all
    /// of them can be asked for now, and asked for again right after the reset: none with a recovery
    /// in flight, in its backoff or its cool-down, silent, or missing a bound queue of any session,
    /// and none with a gap open, the producer's or a session's: its ordinary recovery asks from the
    /// older gap, not from the checkpoint the window check compares, so it goes first, and none with
    /// a clock offset gone stale, which the ages and checkpoints are corrected by. Until then
    /// the net waits, with no request, no lagging and no backoff, and a later stale sample tries
    /// again. The cap and the cool-down count failures, not requests: a request that is
    /// accepted spends none of it, and one that fails ends the reset before it is made. Nothing is
    /// asked once the feed is closing: a reset then drops what the shutdown is about to settle.</para>
    /// </summary>
    private void Trigger(SessionState session, Track track, long age, long mono)
    {
        if (!Enabled(track))
        {
            // a client callback disabled the producer on the very sample: it says nothing of the others
            return;
        }

        if (ResetsWithinCooldown(session, mono) >= _settings.Resets)
        {
            if (!session.Lagging)
            {
                session.Lagging = true;
                _log.SessionLagging(session.Info.Id(), age, track.Id, _settings.Resets);
                _events.Lagging(session.Info.Id(), true);
            }

            return;
        }

        if (mono < session.NextResetAt || _closing || session.Underway != 0)
        {
            // closing: a reset drops what the shutdown is about to settle, and the requests would go out for none
            return;
        }

        var lanes = new List<KeyValuePair<long, Lane>>();
        foreach (var entry in session.Lanes)
        {
            Track other = TrackOf(entry.Key);
            if (!Enabled(other))
            {
                continue;
            }

            // a producer whose clock offset is stale could not be corrected for its age, and a window check is as good
            // as the offset it is made with
            if (!CanRequest(other, mono) || HasGaps(other) || !OffsetFresh(other, mono))
            {
                return;
            }

            lanes.Add(entry);
        }

        if (!lanes.Any(entry => entry.Key == track.Id))
        {
            // the producer whose sample it is was disabled meanwhile: it says nothing of the others
            return;
        }

        foreach (var entry in lanes)
        {
            if (AheadOfProducer(TrackOf(entry.Key), entry.Value))
            {
                // the producer's clock stepped back: a recovery is asked from its now, and a reset would drop
                // what is queued after it; the checkpoint is behind it again when the clock has caught up
                return;
            }
        }

        foreach (var entry in lanes)
        {
            Track other = TrackOf(entry.Key);
            if (BeyondWindow(other, session, entry.Value))
            {
                LaggingBeyondWindow(session, other, age, track);
                return;
            }
        }

        var unaccepted = new OrderedDictionary<long, bool>();
        foreach (var entry in lanes)
        {
            Lane lane = entry.Value;
            // from where the lane may have lost messages while it was late, when it was
            long from = lane.LateSet ? Math.Min(lane.Checkpoint, lane.LateFrom) : lane.Checkpoint;
            lane.LaneGap = OpenGap(lane.LaneGap, from, true);
            RepeatInto(lane.LaneGap, lane);
            // what the lane holds of full snapshots too, as beyondWindow counts it: the preflight asks for what the
            // reset will ask for again
            lane.LaneGap.Asked = lane.LaneGap.Asked.With(LaneAsked(lane));
            unaccepted.Add(entry.Key, true);
        }

        var pending = new PendingReset(unaccepted, track.Id, age, ++_resetSeq);
        session.Pending = pending;
        _log.SafetyNetAsks(session.Info.Id(), age, track.Id);
        foreach (long producerId in unaccepted.Keys)
        {
            Track other = TrackOf(producerId);
            MaybeRequest(other, mono);
            Active? active = other.ActiveRecovery;
            if (active == null)
            {
                // disabled since the check above: it got no request, and none will answer for it
                ResetNotMadeForDisabledProducer(session, producerId, mono);
                return;
            }

            pending.Asked[producerId] = active.RequestId;
        }
    }

    /// <summary>A reset waiting for a producer that has since been disabled would wait for ever: it is given up.</summary>
    private void CancelResetsWaitingForDisabledProducers(long mono)
    {
        foreach (SessionState session in _sessions.Values)
        {
            PendingReset? pending = session.Pending;
            if (pending == null)
            {
                continue;
            }

            long? disabled = DisabledAmongAsked(pending);
            if (disabled != null)
            {
                ResetNotMadeForDisabledProducer(session, disabled.Value, mono);
            }
        }
    }

    /// <summary>A producer the net asked a recovery of for the reset, accepted or not, that has been disabled since, or null.</summary>
    private long? DisabledAmongAsked(PendingReset pending)
    {
        foreach (long producerId in pending.All)
        {
            if (!Enabled(TrackOf(producerId)))
            {
                return producerId;
            }
        }

        return null;
    }

    private void ResetNotMadeForDisabledProducer(SessionState session, long producerId, long mono)
    {
        CancelReset(session, mono, true);
        _counters.IncrementResetRequestsFailed();
        _log.SafetyNetResetNotMadeDisabled(session.Info.Id(), producerId);
        _events.SafetyNetRequestFailed(session.Info.Id(), producerId, "producer disabled");
    }

    /// <summary>
    /// Whether a recovery for what the lane misses would start after the lane's checkpoint: the
    /// producer's stateful recovery window has moved past it, so the messages between are repeated
    /// by no recovery, and a reset would drop them for good, the producer's backlog in the session's
    /// queue included, which the session asks for after the reset. The start is the one <see cref="Request"/>
    /// computes; a checkpoint of 0 is a full snapshot's or none, and the recovery then covers it.
    ///
    /// <para>A checkpoint within <see cref="WindowMargin"/> of the window's start counts as beyond it, the
    /// margin at most half the window. It is for the time from the acceptance of the recoveries to the
    /// recovery asked into the new queue, which is clamped later, when the window has moved on; it is
    /// a margin for that time, not a proof that the checkpoint stays inside. The <see cref="Edge"/> comes on
    /// top: a recovery clamped to the window asks from that far past its start, so a backlog that begins
    /// between the two would be dropped by the reset and skipped by the recovery. Both margins count for
    /// every start, also one the request would ask for as it is, since the window moves on before the
    /// recovery after the reset is asked. With a window of a
    /// minute, a checkpoint is inside only when it is less than a quarter of a minute old.</para>
    ///
    /// <para>The window counts back from the latest of the producer's clocks the alives of the last minute
    /// show (<see cref="LatestNow"/>), not from the earliest, as a first request's does: an alive late in transit,
    /// the last one too, makes a clock read early by its delay, and the window's start with it, until it
    /// is a minute old. The recovery after the reset may be asked once that alive no longer counts, from
    /// a start later by its delay. So each side errs safe: a request asks for more, the net resets less.</para>
    ///
    /// <para>The checkpoint is where what the reset drops itself starts, as <see cref="DropStart"/> says: where
    /// what the queue may still hold begins (<see cref="HeldFrom"/>) - a completed recovery the session has
    /// not been seen to take, the reset drops too, and the recovery after it asks from where that one
    /// began - completions since a delivery not handled yet accounted for. When the window has moved
    /// past that start, as it has for a recovery the window clamped, the reset would drop what no
    /// recovery repeats. Where a late lane was late from is not read: what the queue's limit dropped from
    /// there is gone, or was delivered, whether the queue is reset or not, and the recovery after the reset
    /// asks from there, clamped to the window.</para>
    /// </summary>
    private bool BeyondWindow(Track track, SessionState session, Lane lane)
    {
        long checkpoint = DropStart(session, lane);
        long window = Window(track);
        long margin = Math.Clamp(window / 2, 0, Millis(WindowMargin)) + Edge(window);
        // a lane that holds the messages of a full snapshot, or is late from one, takes them into the gap of its reset
        // (trigger, reset): the recovery after it is a full snapshot, which covers any checkpoint
        return checkpoint != 0
               && !LaneAsked(lane).FullSnapshot()
               && checkpoint < After(track, Math.Min(OldestGap(track), checkpoint), margin, LatestNow(track));
    }

    /// <summary>
    /// Whether the lane's checkpoint lies after the producer's now, which a recovery is capped at: the
    /// producer's clock stepped back after the session took messages stamped by it, and a reset would
    /// drop what is queued between.
    /// </summary>
    private bool AheadOfProducer(Track track, Lane lane) => lane.Checkpoint > ProducerNow(track);

    /// <summary>The session is too far behind for a reset to be safe: it lags instead, once per episode, and nothing is asked.</summary>
    private void LaggingBeyondWindow(SessionState session, Track producer, long age, Track stale)
    {
        if (session.Lagging)
        {
            return;
        }

        session.Lagging = true;
        long windowMinutes = Window(producer) / 60_000;
        _log.SessionLaggingBeyondWindow(session.Info.Id(), age, stale.Id, producer.Id, windowMinutes);
        _events.Lagging(session.Info.Id(), true);
    }

    /// <summary>
    /// Every recovery the reset waited for is accepted. The state is looked at again, as it is now:
    /// the session's channel is replaced only if each enabled producer of the session has no change of
    /// its state the machine has not handled (<see cref="EnabledAsHeard"/>), still has, as
    /// its recovery in flight, the one the net asked for, and the API has accepted it - or it ended
    /// with its acceptance, with no session to wait for; each can still be asked for after the reset
    /// - an alive is recent and none is awaited, no retry or cool-down holds it back, every session
    /// that receives it has a bound queue, as <see cref="CanRequest"/> says apart from the recovery in
    /// flight, and none has a gap open apart from the net's own, which its ordinary recovery asks from;
    /// the feed is not closing, which would drop what the close is about to settle; and the
    /// checkpoint of each is not after the producer's clock and has not fallen out of its stateful
    /// recovery window meanwhile, which no recovery would then repeat.
    /// </summary>
    private void ResetOrCancel(SessionState session, PendingReset pending, long mono)
    {
        if (_closing)
        {
            int id = session.Info.Id();
            _log.SafetyNetResetNotMadeAtClose(id);
            CancelReset(session, mono, true);
            return;
        }

        foreach (var entry in session.Lanes)
        {
            long producerId = entry.Key;
            Track other = TrackOf(producerId);
            if (!Enabled(other))
            {
                if (pending.All.Contains(producerId))
                {
                    // asked for, accepted or not, and disabled since: its backlog would go with the reset
                    ResetNotMadeForDisabledProducer(session, producerId, mono);
                    return;
                }

                continue;
            }

            if (!EnabledAsHeard(other))
            {
                // a disable and an enable not handled yet: the enable opens the gap of the disabled time, which the
                // recovery the net asked for does not cover, and the ordinary recovery of it goes first
                ResetNotMadeAtAcceptance(
                    session,
                    producerId,
                    mono,
                    true,
                    "producer state changed",
                    "producer " + producerId
                    + " was disabled or enabled since the net asked for its recoveries, and what it sent"
                    + " while disabled is recovered first");
                return;
            }

            if (!pending.Asked.TryGetValue(producerId, out long requestId))
            {
                ResetNotMadeAtAcceptance(
                    session,
                    producerId,
                    mono,
                    true,
                    "producer enabled since",
                    "producer " + producerId + " was enabled after the net asked for its recoveries");
                return;
            }

            Active? active = other.ActiveRecovery;
            // one that ended with its acceptance counts only while it is the producer's latest recovery
            bool asked = active == null
                ? pending.EndedOnAcceptance.Contains(producerId) && other.LastRequestId == requestId
                : active.RequestId == requestId && active.Accepted;
            if (!asked)
            {
                ResetNotMadeAtAcceptance(
                    session,
                    producerId,
                    mono,
                    true,
                    "recovery changed",
                    "the recovery it asked of producer " + producerId + " is not the one in flight");
                return;
            }

            if (HasDownGaps(other))
            {
                // a gap opened since - the producer stopped sending, a session lost its queue - which the ordinary
                // recovery asks from, older than what the checkpoints say: it goes first, and the reset waits
                ResetNotMadeAtAcceptance(
                    session,
                    producerId,
                    mono,
                    true,
                    "producer has a gap open",
                    "producer " + producerId
                    + " has a gap open since the net asked, which its ordinary recovery has to repeat first");
                return;
            }

            if (!Askable(other, mono))
            {
                ResetNotMadeAtAcceptance(
                    session,
                    producerId,
                    mono,
                    true,
                    "producer cannot be asked",
                    "producer " + producerId
                    + " could not be asked for a recovery after the reset: it is silent, waits to be asked"
                    + " again, or a session that receives it has no queue bound");
                return;
            }

            if (!OffsetFresh(other, mono))
            {
                ResetNotMadeAtAcceptance(
                    session,
                    producerId,
                    mono,
                    true,
                    "producer offset stale",
                    "producer " + producerId
                    + " has sent no alive for more than two intervals, so its clock offset no longer"
                    + " corrects the ages and checkpoints the reset was decided with");
                return;
            }

            if (AheadOfProducer(other, entry.Value))
            {
                ResetNotMadeAtAcceptance(
                    session,
                    producerId,
                    mono,
                    true,
                    "checkpoint ahead of the producer",
                    "its checkpoint of producer " + producerId
                    + " lies after the producer's clock, which a recovery is not asked from");
                return;
            }

            if (BeyondWindow(other, session, entry.Value))
            {
                ResetNotMadeAtAcceptance(
                    session,
                    producerId,
                    mono,
                    true,
                    "beyond the recovery window",
                    "its messages of producer " + producerId
                    + " reach back beyond the producer's stateful recovery window, which moved on"
                    + " while the recovery was accepted");
                return;
            }
        }

        Reset(session, pending);
    }

    private void ResetNotMadeAtAcceptance(
        SessionState session, long producerId, long mono, bool backoff, string reason, string explanation)
    {
        CancelReset(session, mono, backoff);
        _counters.IncrementResetRequestsFailed();
        _log.SafetyNetResetNotMade(session.Info.Id(), explanation);
        _events.SafetyNetRequestFailed(session.Info.Id(), producerId, reason);
    }

    /// <summary>
    /// Every recovery the reset waited for is accepted: the session's channel is replaced. The
    /// reset stays pending until the transport reports it done, and meanwhile the session's snapshot
    /// completes are ignored: they come from the queue being replaced. Its producers' recoveries are
    /// in flight all the while, so nothing more is asked for them.
    /// </summary>
    private void Reset(SessionState session, PendingReset pending)
    {
        session.Pending = null;
        session.Underway = pending.Number;
        session.UnderwayProducer = pending.ProducerId;
        session.UnderwayAge = pending.Age;
        session.UnderwaySeq = _sentSeq;
        session.ResetMarked.Clear();
        foreach (Lane lane in session.Lanes.Values)
        {
            Gap? gap = lane.LaneGap;
            // what the reset drops starts here, before any sample of the new channel moves the checkpoint or
            // passes the mark of a recovery the old queue held: what the session takes from now on may be the new
            // queue's. Where a late lane was late from goes into the gap: the queue with its backlog is going
            long held = LossStart(session, lane);
            // the queue with what the recoveries it may hold sent goes too: the recovery after the reset asks for
            // them again from where they asked, as after a loss
            Starts asked = LaneAsked(lane);
            if (gap != null)
            {
                gap.PendingReset = false;
                // not renumbered: the recoveries the net asked for still cover it, should the reset not be made
                gap.From = Math.Min(gap.From, GapStart(held));
                RepeatInto(gap, lane);
            }
            else
            {
                gap = OpenGap(null, held, false);
                RepeatInto(gap, lane);
                lane.LaneGap = gap;
            }

            if (lane.EvidenceEpoch <= session.QueueEpoch)
            {
                ForgetLateness(lane);
            }

            gap.Asked = gap.Asked.With(asked);
            if (!gap.AfterReset)
            {
                gap.AfterReset = true;
                session.ResetMarked.Add(gap);
            }

            lane.Above = false;
        }

        _log.SafetyNetResets(session.Info.Id(), pending.Age, pending.ProducerId);
        // every producer is down before the outbox hears of the reset
        foreach (long producerId in session.Lanes.Keys)
        {
            MarkDown(TrackOf(producerId), StatusCause.SafetyNetReset);
        }

        _outbox.Reset(session.Info.Id(), pending.Number);
    }

    /// <summary>
    /// How many resets the session made within the cool-down, the older ones dropped: what the cap
    /// and the backoff count, so every backoff is computed after this.
    /// </summary>
    private int ResetsWithinCooldown(SessionState session, long mono)
    {
        while (session.Resets.Count > 0
               && mono - session.Resets.First!.Value >= Millis(_settings.Cooldown))
        {
            session.Resets.RemoveFirst();
        }

        return session.Resets.Count;
    }

    /// <summary>
    /// Cancels the session's pending reset, with the net's backoff, for a reason that is no failure of the net's: the
    /// session has what the recovery sent, or took no part in it. A producer the net asked for that is disabled meanwhile
    /// is what the reset is not made for, and it is reported.
    /// </summary>
    private void CancelResetQuietly(SessionState session, long mono)
    {
        PendingReset? pending = session.Pending;
        long? disabled = pending == null ? null : DisabledAmongAsked(pending);
        if (disabled != null)
        {
            ResetNotMadeForDisabledProducer(session, disabled.Value, mono);
        }
        else
        {
            CancelReset(session, mono, true);
        }
    }

    /// <summary>
    /// A reset that will not be made: its gaps close, and the net waits before it tries again, unless
    /// <paramref name="backoff"/> is false, as for a loss.
    /// </summary>
    private void CancelReset(SessionState session, long mono, bool backoff)
    {
        session.Pending = null;
        if (backoff)
        {
            session.NextResetAt = mono + Backoff(_settings.FirstResetBackoff, ResetsWithinCooldown(session, mono) + 1);
        }

        foreach (var entry in session.Lanes)
        {
            Lane lane = entry.Value;
            Gap? gap = lane.LaneGap;
            if (gap != null && gap.PendingReset)
            {
                lane.LaneGap = null;
                // a gap opened and closed with no recovery of this lane between: the window's time was not its own
                lane.Above = false;
                if (gap.FromLate)
                {
                    GiveBackLateStart(TrackOf(entry.Key), lane, gap);
                }
            }
        }
    }

    /// <summary>
    /// A genuine late start the lane folded into the net's gap (<see cref="LateAgain"/>) is evidence of its own, which a
    /// reset not made does not take back. While the net's recovery that covers it is in flight - a snapshot complete
    /// of it cancelled the reset, say - it stays that recovery's gap, which its completion closes; else it goes back
    /// into the lane's late start, the earliest kept, asked for as any once the lane is on time (the lane may be late
    /// again meanwhile, and a gap would go out into its backlog).
    /// </summary>
    private static void GiveBackLateStart(Track track, Lane lane, Gap gap)
    {
        if (Covered(track, gap))
        {
            gap.PendingReset = false;
            gap.OnlyLate = true;
            lane.LaneGap = gap;
            return;
        }

        lane.LateAsked = lane.LateAsked.With(gap.Asked);
        LateFound(track, lane, gap.LateFrom, gap.Repeat, HeldAsked(lane), lane.LateAt, true);
    }

    /// <summary>
    /// A recovery ended, by whatever way - failed, given up, completed - and a reset that asked for
    /// it will not be made: what it would drop is no longer repeated by the recovery the reset waited
    /// for. This is the one place that cancels a reset for the end of a recovery.
    /// </summary>
    /// <param name="track">the producer of the recovery.</param>
    /// <param name="active">the recovery that ended.</param>
    /// <param name="mono">the monotonic clock now.</param>
    /// <param name="backoff">whether the net waits before it tries again.</param>
    /// <param name="failure">why the API did not take it, for a refusal or a timeout; null otherwise.</param>
    private void CancelResetsAskedFor(Track track, Active active, long mono, bool backoff, string? failure)
    {
        foreach (SessionState session in _sessions.Values)
        {
            PendingReset? pending = session.Pending;
            if (pending == null || !Asks(pending, track, active))
            {
                continue;
            }

            long? disabled = failure == null && backoff ? DisabledAmongAsked(pending) : null;
            if (disabled != null)
            {
                // the recovery ended before the tick saw the producer disabled: that is what the reset is not made for
                ResetNotMadeForDisabledProducer(session, disabled.Value, mono);
                continue;
            }

            CancelReset(session, mono, backoff);
            if (failure != null)
            {
                _counters.IncrementResetRequestsFailed();
                _log.SafetyNetResetNotMadeFailure(session.Info.Id(), active.RequestId, track.Id, failure);
                _events.SafetyNetRequestFailed(session.Info.Id(), track.Id, failure);
            }
        }
    }

    /// <summary>Whether the reset asked for exactly this recovery of the producer.</summary>
    private static bool Asks(PendingReset pending, Track track, Active active)
        => pending.Asked.TryGetValue(track.Id, out long requestId) && requestId == active.RequestId;

    /// <summary>
    /// A producer enabled after a reset it was disabled through, so the reset could not mark it down, is
    /// down for the reset while any lane of it has the reset's gap open: it is not up until the recovery
    /// after the reset completes, and a session taking messages on time again must not bring it up before.
    /// Checked where every request passes, and at the tick for one whose request is still held back.
    /// </summary>
    private void DownWhileResetting(Track track)
    {
        if ((!track.Down || track.Cause == StatusCause.ProcessingDelay) && HasAfterResetGap(track))
        {
            MarkDown(track, StatusCause.SafetyNetReset);
        }
    }

    /// <summary>Whether a lane of the producer has the gap of a safety net reset open.</summary>
    private bool HasAfterResetGap(Track track)
    {
        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            if (lane != null && lane.LaneGap != null && lane.LaneGap.AfterReset)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether a session that receives the producer has a reset with the transport.</summary>
    private bool Underway(Track track)
    {
        foreach (SessionState session in _sessions.Values)
        {
            if (session.Underway != 0 && session.Lanes.ContainsKey(track.Id))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a lane is behind: its producer is enabled and its offset fresh, so its ages mean
    /// something, and its stale window has begun or its last age is over the limit. A session lags
    /// until none of its lanes is.
    /// </summary>
    private bool Behind(Track track, Lane lane, long mono)
    {
        return Enabled(track)
               && OffsetFresh(track, mono)
               && (lane.Above
                   || (lane.Age != UnknownAge && lane.Age > Millis(_settings.StaleLimit)));
    }

    /// <summary>A session that lags stops when none of its lanes is behind.</summary>
    private void StopLaggingIfCaughtUp(SessionState session, long mono)
    {
        if (session.Lagging && !session.Lanes.Any(entry => Behind(TrackOf(entry.Key), entry.Value, mono)))
        {
            session.Lagging = false;
            int id = session.Info.Id();
            _log.SessionCaughtUp(id);
            _events.Lagging(id, false);
        }
    }
}
