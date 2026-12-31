using System.Globalization;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Clock;
using RecoveryInfo = Oddin.OddsFeedSdk.Internal.Producers.Recovery;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal sealed partial class RecoveryMachine
{
    // ---- the client's producer manager

    /// <summary>
    /// The client disabled the producer: from now on the sessions' dispatchers drop its messages, a live one with no
    /// word to the machine. Each session that receives it remembers where it had got to, its disabled start: where
    /// its queue's loss would start now (<see cref="LostFrom"/>), or where its open gap starts if that is earlier. The
    /// disabled start holds the resume point back and keeps the producer from coming up, and once the producer is
    /// enabled again (<see cref="ProducerEnabled(long, long, Stamp)"/>) it is a gap. A second disable before an
    /// enable changes nothing: the first start is kept. Before the start nothing is remembered: every session starts from the seed then, which
    /// the disabled time comes after. Before the producer's first alive its clock is not known, and a start ahead of
    /// it, which the first alive caps, is no start for the disabled time: the first alive caps the starts at the
    /// disable as well. A first alive received after the disable, handled before its fact, capped the starts at its
    /// own receipt: the disable is placed on the producer's clock it showed, and the disabled starts are capped there.
    /// A disabled start that reaches back to where recoveries' messages began, which the session may still hold and
    /// now drops, is asked again from no later than the earliest of their starts still inside the window (<see
    /// cref="LostAsked"/>), as a lost queue's.
    /// </summary>
    /// <param name="producerId">The producer the client disabled.</param>
    /// <param name="epoch">The producer's enable epoch this change raised it to.</param>
    /// <param name="at">When the client made the change, by the SDK's clock: the actor may handle it much later.</param>
    internal void ProducerDisabled(long producerId, long epoch, Stamp at)
    {
        Track? track = Known(producerId);
        if (track == null)
        {
            return;
        }

        // first, so the machine counts the change as heard whatever follows
        track.StateEpoch = Math.Max(track.StateEpoch, epoch);
        if (!_started || track.Disabled)
        {
            return;
        }

        track.Disabled = true;
        long cap = long.MaxValue;
        if (track.LastAliveAt == 0)
        {
            if (track.DisabledClock == null)
            {
                track.DisabledClock = at;
            }
        }
        else if (track.FirstClock != null && track.FirstClock.Value.Mono > at.Mono)
        {
            cap = PointAt(track, at);
        }

        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            if (lane != null)
            {
                long from = LostFrom(track, session, lane);
                from = lane.LaneGap == null ? from : Math.Min(from, lane.LaneGap.From);
                lane.DisabledFrom = Math.Min(from, cap);
                lane.DisabledAsked = LostAsked(track, session, lane);
            }
        }
    }

    /// <summary>
    /// The client enabled the producer again: whatever it sent while it was disabled was dropped, also when the
    /// period was too short for a message or a tick, so every session that remembered a disabled start has a gap
    /// from there, joined with the one it has, and with a genuine late start the lane kept through the disable
    /// (<c>lateIntoEnableGap</c>). The producer is down for them, and a recovery from the earliest is
    /// asked for through the usual path, with its limits, backoff and the window's clamp; it is up once a recovery
    /// that covers them completes. Down with <see cref="StatusCause.EnabledAgain"/>, unless a gap of a stronger cause is
    /// open, which keeps its own: a safety net reset's, as <c>downWhileResetting</c> puts it, or the producer's
    /// own gap, which keeps the cause the producer is down for. A lost queue's gap and a discarded recovery's are
    /// no stronger: what the sessions dropped is what is recovered now. A recovery in flight was asked for before the
    /// disable, so it covers none of them. The inactivity counts from now, at every enable, also of a producer disabled before the start: its alives
    /// were dropped meanwhile, and a producer disabled longer than the maximum inactivity is not silent for that. An
    /// enable with no disable remembered before it changes nothing more, but what waited for the machine to hear of
    /// it may go now.
    /// </summary>
    /// <param name="producerId">The producer the client enabled.</param>
    /// <param name="epoch">The producer's enable epoch this change raised it to.</param>
    /// <param name="at">
    /// When the client made the change, by the SDK's clock: the silence counts from there, not from when the actor
    /// handles it.
    /// </param>
    internal void ProducerEnabled(long producerId, long epoch, Stamp at)
    {
        Track? track = Known(producerId);
        if (track == null)
        {
            return;
        }

        // first, so the machine counts the change as heard whatever follows
        track.StateEpoch = Math.Max(track.StateEpoch, epoch);
        bool wasDisabled = track.Disabled;
        if (wasDisabled)
        {
            // before the clock is read, which can fail: the gaps are the enable's whatever follows, and the next
            // alive asks for them
            track.Disabled = false;
            foreach (SessionState session in _sessions.Values)
            {
                Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
                if (lane != null && lane.DisabledFrom != NotDisabled)
                {
                    Gap gap = OpenGap(track, lane.LaneGap, lane.DisabledFrom, false);
                    gap.Asked = gap.Asked.With(lane.DisabledAsked);
                    lane.LaneGap = gap;
                    lane.DisabledFrom = NotDisabled;
                    lane.DisabledAsked = Starts.None;
                    if (lane.LateSet && lane.Genuine)
                    {
                        LateIntoEnableGap(lane);
                    }
                }
            }
        }

        long mono = Mono();
        track.EnabledAt = Math.Min(at.Mono, mono);
        if (!wasDisabled)
        {
            MaybeRequest(track, mono);
            return;
        }

        if (HasAfterResetGap(track))
        {
            MarkDown(track, StatusCause.SafetyNetReset);
        }
        else if (track.ProducerGap != null && track.Down)
        {
            // an unsubscribed alive or a silence opened it, before the disable, and the producer is down for it
            _log.EnabledAgainWithOwnGap(track.Id, track.Cause);
        }
        else if (HasDownGaps(track))
        {
            MarkDown(track, StatusCause.EnabledAgain);
        }

        MaybeRequest(track, mono);
    }

    /// <summary>
    /// The producer's enable epoch as of the last change of its state the machine has handled, or as it
    /// found it when it was built; 0 for a producer the list does not have.
    /// </summary>
    internal long StateEpoch(long producerId)
    {
        Track? track = _tracks.GetValueOrDefault(producerId);
        return track == null ? 0 : track.StateEpoch;
    }

    /// <summary>The client disabled the producer just now: the change of the epoch the producer has now.</summary>
    internal void ProducerDisabled(long producerId)
        => ProducerDisabled(producerId, _producers.EnableEpoch(producerId), _clock.Stamp());

    /// <summary>The client enabled the producer just now: the change of the epoch the producer has now.</summary>
    internal void ProducerEnabled(long producerId)
        => ProducerEnabled(producerId, _producers.EnableEpoch(producerId), _clock.Stamp());

    // ---- the REST workers and the client

    /// <summary>
    /// The outcome of a request of the producer: accepted when <paramref name="outcome"/> is
    /// <see cref="RequestOutcome.Accepted"/>. <see cref="RequestOutcome.StartRejected"/> says the API rejected the request
    /// itself as one that asks from a start outside its range: it answered with a 404 that says so (any other 404 is
    /// no such answer), and it would not take a request that asks for the same. It counts for a request of a producer
    /// that asks from a start. An event recovery is answered before the producers' requests are looked at, and a full
    /// snapshot asks from no start (0), so neither moves the producer's rejected start. A timeout, a 5xx, a failure
    /// with no answer, a refusal of the access or of the pace, and a 404 that is not the range answer are not
    /// rejected: the API may have taken the request, or the failure is no fault of the start, and it may clear. The
    /// machine knows nothing of the transport, so the actor, which reads what the call failed with, tells.
    /// </summary>
    internal void Answered(long producerId, long requestId, RequestOutcome outcome, long at)
    {
        // later (recovery-7): an event recovery's reply and its answer
        if (!_tracks.TryGetValue(producerId, out Track? track))
        {
            _log.AnsweredAfterGivenUp(requestId);
            return;
        }

        bool raised = false;
        if (outcome is RequestOutcome.RateLimited limited)
        {
            // whatever became of the request meanwhile, and before Failed, which returns early when nothing is missing
            LimitUntil(track, limited.NotBeforeMono);
        }
        else if (outcome is RequestOutcome.CredentialsRejected rejected)
        {
            // whatever became of the request meanwhile, and before Failed, which returns early when nothing is missing
            raised = rejected.AtMono > track.RefusedAt;
            track.RefusedAt = Math.Max(track.RefusedAt, rejected.AtMono);
        }

        Active? active = track.ActiveRecovery;
        bool loggedFailure = false;
        if (active == null || active.RequestId != requestId)
        {
            _log.AnsweredAfterGivenUp(requestId);
        }
        else if (active.Accepted)
        {
            // a snapshot complete came first and said the API took it: the answer changes nothing else
            _log.AnsweredAfterSnapshotComplete(requestId);
        }
        else if (outcome is RequestOutcome.Accepted)
        {
            Accepted(track, active, at);
        }
        else
        {
            // its start may lie before the API's window by an alive's delay: the reissues read the latest clock
            track.RequestRefused = true;
            if (outcome is RequestOutcome.StartRejected)
            {
                // the API said no to this start: no request of the producer asks from it or from an earlier one
                track.RejectedUpTo = Math.Max(track.RejectedUpTo, active.After);
                if (active.After > 0)
                {
                    // a full snapshot is asked from no start, so the API cannot have rejected one
                    track.Rejections++;
                }
            }

            loggedFailure = Failed(track, active, FailureReason(track, outcome));
        }

        if (raised && !loggedFailure && Refused(track))
        {
            _log.CredentialsRefusedHolds(requestId, producerId);
        }
    }

    /// <summary>
    /// Raises the time the server allows the producer's next recovery request; never lowers it.
    /// </summary>
    private static void LimitUntil(Track track, long notBefore)
        => track.NotBefore = Math.Max(track.NotBefore, notBefore);

    /// <summary>
    /// The reason a failed answer is logged with; a rate-limited one says how long no request may go out
    /// when the server's time is still ahead.
    /// </summary>
    private string FailureReason(Track track, RequestOutcome outcome)
    {
        string reason = "the API did not accept it: " + FailureMessage(outcome);
        if (outcome is RequestOutcome.RateLimited)
        {
            long mono = Mono();
            if (track.NotBefore > mono)
            {
                reason += string.Create(
                    CultureInfo.InvariantCulture,
                    $", no other request within {track.NotBefore - mono} ms");
            }
        }

        return reason;
    }

    internal void RecoverEvent(long producerId, URN eventId, bool stateful, TaskCompletionSource<long?> reply)
        => throw new NotImplementedException();

    internal int PendingCompletions() => throw new NotImplementedException();

    /// <summary>
    /// How far past the window's start a recovery clamped or raised to it asks from, in millis: the
    /// <see cref="WindowEdgeMargin"/>, but at most a quarter of the <paramref name="window"/>, so that a short
    /// window keeps most of itself: a gap older than a window of a minute is asked for from 45 seconds back,
    /// not from the producer's now.
    /// </summary>
    internal static long Edge(long window)
        => Math.Min(Millis(WindowEdgeMargin), Math.Max(0, window) / 4);

    /// <summary>
    /// Publishes each producer's resume point that moved, for the producer's timestamp for recovery:
    /// the actor calls it after every fact.
    /// </summary>
    internal void PublishResumePoints()
    {
        if (!_started)
        {
            return;
        }

        foreach (Track track in _tracks.Values)
        {
            long point = PublishedPoint(track);
            // later (recovery-8): once the feed is closing, a producer's own gap takes the point back
            point = Capped(track, point);
            if (point != NoPoint && point != track.Published)
            {
                track.Published = point;
                _producers.SetResumePoint(track.Id, point);
            }
        }
    }

    // ---- recoveries

    /// <summary>Asks for a recovery when the producer misses something and nothing holds the request back.</summary>
    private void MaybeRequest(Track track, long mono)
    {
        if (HasGaps(track) && CanRequest(track, mono) && !DelayHeld(track, mono))
        {
            if (track.CapSpentAt != 0)
            {
                _log.ReArmedAfterCooldown(track.Id);
                Rearm(track);
            }

            // its deadlines run from now, also when a tick judges by an earlier time
            Request(track, Mono());
        }
    }

    /// <summary>Whether a recovery may go out now: none in flight, and nothing else holds it back.</summary>
    private bool CanRequest(Track track, long mono) => track.ActiveRecovery == null && Askable(track, mono);

    /// <summary>Whether nothing else holds a request of the producer back, as it will not once the recovery it has ends.</summary>
    private bool Askable(Track track, long mono) => !Refused(track) && AskableButForRefusal(track, mono);

    /// <summary>Whether nothing but a refusal of the credentials holds a request of the producer back.</summary>
    private bool AskableButForRefusal(Track track, long mono)
    {
        return _started
               && _connected
               && EnabledAsHeard(track)
               && Receivers(track) > 0
               && AliveRecent(track, mono)
               && !track.AwaitsAlive
               && !AwaitsChannel(track)
               && mono >= track.RetryAt
               && mono >= track.NotBefore
               && (track.CapSpentAt == 0
                   || mono - track.CapSpentAt >= Millis(_settings.Cooldown));
    }

    private void Request(Track track, long mono)
    {
        DownWhileResetting(track);
        DownWhileDropped(track);
        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            if (lane != null && OnTimeAgain(track, lane, mono))
            {
                // a recovery goes out for another reason: it covers what the lane's lateness may have dropped too,
                // the lane being on time on evidence; a start that is not genuine is dropped, as the delay check
                // drops it
                if (lane.Genuine)
                {
                    LateAgain(track, lane);
                }
                else
                {
                    DropLateStart(lane);
                }
            }
        }

        long wall = Wall();
        long gapStart = OldestGap(track);
        // a DateTimeOffset ends with the year 9999: a producer's clock past it still gets its request out
        long afterStart = Math.Min(After(track, gapStart), LatestInstant);
        // where the machine counts its messages from: the start without the window edge's margin.
        // A full snapshot has no start, but what is outstanding began at the gap's: that is where its
        // messages are counted from, so that the resume point and a retry of it keep the start of the
        // gap, not 0, a cold start
        long netAfter = afterStart == 0
            ? Capped(track, gapStart)
            : Math.Min(afterStart, After(track, gapStart, 0, WindowNow(track)));
        long requestId = _ids.Next(InFlight);
        var active = new Active(
            requestId,
            ++_sentSeq,
            afterStart,
            netAfter,
            wall,
            mono,
            ProducerNow(track),
            PointNow(track),
            _gapSeq,
            Awaited(track));
        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            if (lane != null && lane.LateSet)
            {
                // late already: repeat from no later than the producer's own gap, as one found late from now on
                // (LateFound)
                lane.Repeat = Math.Min(lane.Repeat, RepeatStart(track.ProducerGap, active));
            }

            if (lane != null && lane.LaneGap != null && lane.LaneGap.Repeat != long.MaxValue)
            {
                active.RepeatedFor.Add(session.Info.Id());
            }

            if (lane != null && lane.LaneGap != null && lane.LaneGap.FromLate && lane.LaneGap.Seq <= active.Covers)
            {
                // at most one recovery of what lateness may have dropped in the interval from when it goes out,
                // whatever becomes of it
                track.DelayNotBefore = mono + DelayRecoveryEvery * Millis(_settings.MaxInactivity);
            }
        }

        active.Causes.Add(track.Cause);
        track.ActiveRecovery = active;
        track.LastRequestId = requestId;
        _counters.IncrementRequested();
        if (track.Failures > 0)
        {
            _counters.IncrementReissued();
        }

        _log.Requested(
            requestId,
            track.Id,
            afterStart == 0 ? "as a full snapshot" : "from " + InstantText(afterStart));
        if (afterStart > gapStart)
        {
            Clamped(track, requestId, gapStart, afterStart);
        }

        _outbox.Request(new IOutbox.Call.Snapshot(
            track.Id,
            track.Producer.Name,
            requestId,
            afterStart == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(afterStart)));
    }

    /// <summary>
    /// A recovery asked for from <paramref name="after"/>, after the producer's stateful recovery window, not
    /// from <paramref name="gapStart"/>, where its oldest gap began: what the producer sent between them is not
    /// recovered. A warning the first time for that gap; the re-issues of the same request, with the
    /// window moving on, are debug.
    /// </summary>
    private void Clamped(Track track, long requestId, long gapStart, long after)
    {
        string gapStartText = InstantText(gapStart);
        long windowMinutes = Window(track) / 60_000;
        string afterText = InstantText(after);
        string dropped = JavaDuration(after - gapStart);
        if (track.ClampWarnedFrom != gapStart)
        {
            track.ClampWarnedFrom = gapStart;
            _log.ClampedWarn(requestId, track.Id, gapStartText, windowMinutes, afterText, dropped);
        }
        else
        {
            _log.ClampedDebug(requestId, track.Id, gapStartText, windowMinutes, afterText, dropped);
        }
    }

    /// <param name="track">the producer.</param>
    /// <param name="active">its recovery the API took.</param>
    /// <param name="at">
    /// when the answer reached the worker: it orders the answer and the alives received around it. What is decided
    /// here, the reset included, is decided by the clock now, however long the answer waited.
    /// </param>
    private void Accepted(Track track, Active active, long at)
    {
        long mono = Mono();
        active.Accepted = true;
        active.AcceptedAt = at;
        _producers.SetRecoveryInfo(
            track.Id,
            new RecoveryInfo(active.After, active.IssuedWall, active.RequestId, _settings.NodeId, true));
        foreach (SessionState session in _sessions.Values)
        {
            PendingReset? pending = session.Pending;
            if (pending == null || !Asks(pending, track, active) || !pending.Unaccepted.ContainsKey(track.Id))
            {
                continue;
            }

            long? disabled = DisabledAmongAsked(pending);
            if (disabled != null)
            {
                // the tick would cancel it too, but the answer came first: a reset made now is not the one asked for
                ResetNotMadeForDisabledProducer(session, disabled.Value, mono);
                continue;
            }

            pending.Unaccepted.Remove(track.Id);
            if (active.Awaited.Count == 0)
            {
                // nothing waits for its snapshot complete, so it ends with its acceptance: that is no
                // reason to cancel the reset
                pending.EndedOnAcceptance.Add(track.Id);
            }

            if (pending.Unaccepted.Count == 0)
            {
                ResetOrCancel(session, pending, mono);
            }
        }

        if (track.ActiveRecovery == active && active.Awaited.Count == 0)
        {
            // no session takes snapshot completes: nothing would ever complete it
            Complete(track, active, mono, false);
        }
    }

    /// <summary>
    /// Every session that is awaited has seen the snapshot complete: the gaps it covers are closed.
    /// With gaps left that opened since, one more recovery; with none, the producer is up.
    /// </summary>
    private void Complete(Track track, Active active, long mono, bool cancelsResets)
    {
        if (cancelsResets)
        {
            CancelResetsAskedFor(track, active, mono, true, null);
        }

        track.ActiveRecovery = null;
        _outbox.Cancel(active.RequestId);
        track.PausedUntil = mono;
        if (!active.Accepted)
        {
            // the snapshot complete was quicker than the API's answer
            _producers.SetRecoveryInfo(
                track.Id,
                new RecoveryInfo(active.After, active.IssuedWall, active.RequestId, _settings.NodeId, true));
        }

        // a snapshot complete a session saw says all the recovery sent is published: see Lane.owed
        long start = RecoveryStart(track, active);
        bool marked = active.Seen.Count > 0;
        Finished? forgotten = Remember(
            track.FinishedList,
            new Finished(active.RequestId, active.Seq, start, active.After, active.Discarded, marked));
        if (forgotten != null)
        {
            ForgetDiscards(track, forgotten);
        }

        // where the producer's own gap this completion closes began, for every session of it: see RepeatStart
        long producerRepeat = RepeatStart(track.ProducerGap, active);
        if (track.ProducerGap != null && track.ProducerGap.Seq <= active.Covers)
        {
            track.ProducerGap = null;
        }

        foreach (SessionState session in _sessions.Values)
        {
            Lane? lane = session.Lanes.GetValueOrDefault(track.Id);
            Gap? gap = lane?.LaneGap;
            // the lane may be late now, or be found late by a delivery it took before the completion and handles after
            // it, and what the recovery sent may then have been dropped from its queue
            long repeat = RepeatStart(gap, active);
            if (gap == null || gap.Seq <= active.Covers)
            {
                // a gap opened since has that start already, had the lane been late: see LateFound
                repeat = Math.Min(repeat, producerRepeat);
            }

            if (lane != null && active.Seen.Contains(session.Info.Id()))
            {
                SettleRepeats(lane, active, producerRepeat, active.RepeatedFor.Contains(session.Info.Id()));
            }

            if (lane != null && lane.LateSet)
            {
                lane.Repeat = Math.Min(lane.Repeat, repeat);
            }

            // a session the transport is resetting keeps its gap: the reset drops what came since
            if (lane != null && gap != null && gap.Seq <= active.Covers && session.Underway == 0)
            {
                lane.LaneGap = null;
            }

            if (lane != null && active.Seen.Contains(session.Info.Id()))
            {
                // the snapshot is as of the request, and what came after was in the queue before it
                AddJump(lane, mono, repeat);
                lane.Checkpoint = Math.Max(lane.Checkpoint, active.PointAt);
                // and so was everything an earlier recovery sent
                lane.OwedMessages = null;
                lane.MarkedSeq = Math.Max(lane.MarkedSeq, active.Seq);
            }
            else if (lane != null)
            {
                Owe(lane, start, active.After, OwedUntil(track, marked));
            }
        }

        // the API took the request, and a snapshot complete came: that says nothing against the next one
        track.Failures = 0;
        track.RequestRefused = false;
        track.Rejections = 0;
        track.RetryAt = 0;
        track.CapSpentAt = 0;
        bool delivered = !active.TookOut;
        if (!delivered)
        {
            foreach (int id in active.Seen)
            {
                if (_sessions.ContainsKey(id))
                {
                    delivered = true;
                    break;
                }
            }
        }

        if (delivered)
        {
            _counters.IncrementCompleted();
            track.EverRecovered = true;
            if (active.After == 0 && _producers.FullSnapshotAtStart(track.Id))
            {
                // only a full snapshot pays what a refused start owed
                _producers.ClearFullSnapshotAtStart(track.Id);
            }

            _log.Completed(active.RequestId, track.Id, mono - active.IssuedMono, active.Causes);
        }
        else
        {
            _counters.IncrementAbandoned();
            _log.EndedNotDelivered(active.RequestId, track.Id, active.Causes);
        }

        if (HasDownGaps(track))
        {
            MaybeRequest(track, mono);
        }
        else if (delivered)
        {
            BringUp(track, StatusCause.RecoveryCompleted);
        }
        else
        {
            // it delivered nothing: up only for nothing missing, as when the last session closes, so not before the
            // producer's first recovery
            UpIfNothingMissing(track);
        }
    }

    /// <summary>
    /// The API did not accept the recovery, or it timed out: asked for again after the backoff, or, with
    /// the cap on failures in a row spent, after the cool-down, in neither case before the time the server
    /// allows and, while the credentials are refused, not until a call to the API succeeds; the producer
    /// stays down meanwhile. Whether it logged the failure: it does not when nothing is missing.
    /// </summary>
    private bool Failed(Track track, Active active, string reason)
    {
        // the tick judges by an earlier time, so the backoff counts from now
        long mono = Mono();
        End(track, active, mono);
        _producers.SetRecoveryInfo(
            track.Id,
            new RecoveryInfo(active.After, active.IssuedWall, active.RequestId, _settings.NodeId, false));
        _counters.IncrementFailed();
        bool refused = Refused(track);
        if (refused)
        {
            reason += ", no other request until a call to the API succeeds";
        }

        CancelResetsAskedFor(track, active, mono, true, reason);
        if (!HasGaps(track))
        {
            // nothing is missing, so nothing is asked for again, and nothing failed in a row
            track.Failures = 0;
            track.RequestRefused = false;
            ClearRejectionsIfNothingMissing(track);
            UpIfNothingMissing(track);
            return false;
        }

        track.Failures++;
        if (track.Failures > _settings.Reissues)
        {
            track.CapSpentAt = mono;
            long hold = Math.Max(Millis(_settings.Cooldown), track.NotBefore - mono);
            _log.FailedCapSpent(
                active.RequestId, track.Id, reason, track.Failures, JavaDuration(hold));
            MarkDown(track, StatusCause.RecoveryFailed);
        }
        else
        {
            track.RetryAt = mono + Backoff(_settings.FirstReissueBackoff, track.Failures);
            // the first failure of a streak is a warning; the rest, until a recovery or a cool-down ends it, are debug
            if (refused)
            {
                // no request goes out until a call succeeds, so no time to say it is asked for again in
                if (track.Failures == 1)
                {
                    _log.FailedRefusedWarn(active.RequestId, track.Id, reason);
                }
                else
                {
                    _log.FailedRefusedDebug(active.RequestId, track.Id, reason);
                }
            }
            else
            {
                // the server's time may hold the request past the backoff
                long wait = Math.Max(track.RetryAt, track.NotBefore) - mono;
                if (track.Failures == 1)
                {
                    _log.FailedWarn(active.RequestId, track.Id, reason, wait);
                }
                else
                {
                    _log.FailedDebug(active.RequestId, track.Id, reason, wait);
                }
            }
        }

        return true;
    }

    /// <summary>
    /// The recovery's snapshot will not come, through no fault of the request: lost with a queue, or
    /// by the producer. It is no longer waited for, its gaps stay open, and no failure is counted.
    /// </summary>
    /// <param name="track">the producer of the recovery.</param>
    /// <param name="mono">the monotonic clock now.</param>
    /// <param name="reason">why it is given up.</param>
    /// <param name="loss">whether a lost connection, channel or queue is the reason: a reset it cancels is not held back by the net's backoff, as the loss says nothing against the net.</param>
    private void GiveUp(Track track, long mono, string reason, bool loss)
    {
        Active? active = track.ActiveRecovery;
        if (active == null)
        {
            return;
        }

        AskedAgainFrom(track, active);
        End(track, active, mono);
        _counters.IncrementAbandoned();
        _log.GivenUp(active.RequestId, track.Id, reason);
        CancelResetsAskedFor(track, active, mono, !loss, null);
    }

    /// <summary>
    /// The recovery is no longer waited for, without completing: what it sent may still be on its
    /// way, ahead of the snapshot of the next one asked for.
    /// </summary>
    private void End(Track track, Active active, long mono)
    {
        track.ActiveRecovery = null;
        _outbox.Cancel(active.RequestId);
        track.PausedUntil = mono;
        Remember(track.EndedList, new Ended(active.RequestId, active.Seq));
    }

    /// <summary>
    /// Gives the producer's recovery a new run of reissues. <see cref="Track.Rejections"/> stays: a producer that is silent
    /// or in its cool-down has not been told by the API that the start it asks from is one it takes.
    /// </summary>
    private static void Rearm(Track track)
    {
        track.Failures = 0;
        track.RequestRefused = false;
        track.CapSpentAt = 0;
        track.RetryAt = 0;
    }

    /// <summary>Remembers <paramref name="one"/> first, and forgets the oldest beyond <see cref="EndedRemembered"/>: that one, or null.</summary>
    private static T? Remember<T>(LinkedList<T> remembered, T one)
        where T : class
    {
        remembered.AddFirst(one);
        if (remembered.Count <= EndedRemembered)
        {
            return null;
        }

        T last = remembered.Last!.Value;
        remembered.RemoveLast();
        return last;
    }

    /// <summary>The recovery of the producer that completed with this request id, if it is among the latest.</summary>
    private static Finished? FinishedOf(Track track, long requestId)
    {
        foreach (Finished one in track.FinishedList)
        {
            if (one.RequestId == requestId)
            {
                return one;
            }
        }

        return null;
    }

    private static long Backoff(TimeSpan first, int attempt)
        => Millis(first) << Math.Clamp(attempt - 1, 0, 20);

    private static string FailureMessage(RequestOutcome outcome) => outcome switch
    {
        RequestOutcome.StartRejected rejected => rejected.Message,
        RequestOutcome.CredentialsRejected rejected => rejected.Message,
        RequestOutcome.RateLimited limited => limited.Message,
        RequestOutcome.Failed failed => failed.Message,
        _ => string.Empty
    };
}
