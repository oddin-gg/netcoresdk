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
    /// that asks from a start. The answer to an event recovery goes to <see cref="EventAnswered"/>, and a full
    /// snapshot asks from no start (0), so neither moves the producer's rejected start. A timeout, a 5xx, a failure
    /// with no answer, a refusal of the access or of the pace, and a 404 that is not the range answer are not
    /// rejected: the API may have taken the request, or the failure is no fault of the start, and it may clear. The
    /// machine knows nothing of the transport, so the actor, which reads what the call failed with, tells.
    /// </summary>
    internal void Answered(long producerId, long requestId, RequestOutcome outcome, long at)
    {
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

    internal void RecoverEvent(long producerId, URN eventId, bool stateful, TaskCompletionSource<EventRecoveryReply> reply)
        => RecoverEvent(producerId, eventId, stateful, reply, Mono());

    /// <summary>
    /// <paramref name="askedAt"/>, on the monotonic clock, is when the client asked: now, or for one that waited
    /// for a session's channel, when it began to wait. The maximum recovery time counts from it; the
    /// snapshot complete's silence deadline and the request's place in the order count from the
    /// request going out.
    /// </summary>
    private void RecoverEvent(
        long producerId, URN eventId, bool stateful, TaskCompletionSource<EventRecoveryReply> reply, long askedAt)
    {
        if (reply.Task.IsCompleted)
        {
            // the caller stopped waiting: a request sent now would carry an id it never got
            _counters.IncrementEventCallerGone();
            _log.EventCallerGone(eventId);
            return;
        }

        Track? track = Known(producerId);
        if (track == null)
        {
            _outbox.Reply(reply, new EventRecoveryReply.Refused("unknown producer " + producerId));
            return;
        }

        if (!_connected)
        {
            // its snapshot would go to queues that are gone, or not bound yet, and nothing would give
            // it up
            _counters.IncrementEventRefused();
            _log.EventNotConnected(eventId);
            _outbox.Reply(reply, new EventRecoveryReply.Refused("the connection is not up"));
            return;
        }

        HashSet<int> receivers = Receivers(track, eventId);
        if (receivers.Count == 0)
        {
            // no session could take its replay, and no snapshot complete would say anything: the request would
            // load the API for nothing, and the caller could not tell from its end
            _counters.IncrementEventRefused();
            long refusals = _refusedForNoReceiver.Count();
            if (Throttle.Due(refusals))
            {
                _log.EventNoReceiverWarn(eventId, producerId, refusals);
            }
            else
            {
                _log.EventNoReceiverDebug(eventId);
            }

            _outbox.Reply(reply, new EventRecoveryReply.Refused("no session can receive it"));
            return;
        }

        // a deferred one whose caller stopped waiting will not be asked for, and takes no room
        for (int i = _deferred.Count - 1; i >= 0; i--)
        {
            DeferredEvent waiting = _deferred[i];
            if (waiting.Reply.Task.IsCompleted)
            {
                _counters.IncrementEventCallerGone();
                _deferred.RemoveAt(i);
            }
        }

        long inFlight = 0;
        foreach (EventRecovery one in _eventRecoveries.Values)
        {
            if (one.ProducerId == producerId)
            {
                inFlight++;
            }
        }

        foreach (DeferredEvent waiting in _deferred)
        {
            if (waiting.ProducerId == producerId)
            {
                inFlight++;
            }
        }

        if (inFlight >= _settings.EventRecoveries)
        {
            _counters.IncrementEventRefused();
            _log.EventTooManyInFlight(eventId, inFlight, producerId);
            _outbox.Reply(
                reply,
                new EventRecoveryReply.Refused("too many event recoveries in flight for producer " + producerId));
            return;
        }

        long pending = PendingCompletions();
        if (pending >= _completionCapacity)
        {
            // its completion could not be queued without bound, and one accepted is never dropped
            _counters.IncrementEventRefused();
            long refusals = _refusedForCompletions.Count();
            if (Throttle.Due(refusals))
            {
                _log.EventCompletionsWarn(eventId, pending, refusals);
            }
            else
            {
                _log.EventCompletionsDebug(eventId, pending);
            }

            _outbox.Reply(reply, new EventRecoveryReply.Refused("too many completions are waiting to be told"));
            return;
        }

        if (AwaitsChannel(track, receivers))
        {
            // a session that receives it is being reset, or has lost its channel: its snapshot could
            // go to either channel, or to none
            _log.EventWaitsForChannel(eventId);
            _deferred.Add(new DeferredEvent(producerId, eventId, stateful, reply, askedAt));
            return;
        }

        long requestId = _ids.Next(InFlight);
        long wall = Wall();
        var recovery = new EventRecovery(
            requestId,
            ++_sentSeq,
            producerId,
            eventId,
            wall,
            askedAt,
            Mono(),
            ProducerNow(track),
            receivers,
            Awaited(receivers),
            reply);
        // in flight before it is requested, so the outbox does not forget its id
        _eventRecoveries.Add(requestId, recovery);
        _counters.IncrementEventRequested();
        if (!_outbox.Request(new IOutbox.Call.Event(producerId, track.Producer.Name, requestId, eventId, stateful)))
        {
            // it never went out, so no recovery began that could fail
            _eventRecoveries.Remove(requestId);
            _outbox.Reply(reply, new EventRecoveryReply.Refused("the recovery actor is closed"));
            return;
        }

        // its answer is a fact, handled after this one
        _statuses.Pending(requestId, producerId, eventId, DateTimeOffset.FromUnixTimeMilliseconds(recovery.IssuedWall));
    }

    /// <summary>
    /// The event recoveries whose completion the client has not heard yet, counted from the data that holds them, so
    /// that no path out of one can leave a count behind: those in flight, those waiting for a channel, and the
    /// completions the events thread has not delivered. An event recovery that completed on the last of its
    /// sessions' markers is told at once, so none waits here for a session. See <see cref="MaxPendingCompletions"/>.
    /// </summary>
    internal int PendingCompletions()
        => _eventRecoveries.Count + _deferred.Count + _events.UndeliveredCompletions();

    /// <summary>
    /// The outcome of an event recovery's request. An answer for an id that is not in flight, or whose
    /// caller has been answered, changes nothing: no hold of a producer, whatever the outcome.
    /// </summary>
    internal void EventAnswered(long requestId, RequestOutcome outcome)
    {
        EventRecovery? recovery = _eventRecoveries.GetValueOrDefault(requestId);
        TaskCompletionSource<EventRecoveryReply>? reply = recovery?.Reply;
        if (recovery == null || reply == null)
        {
            _log.AnsweredAfterGivenUp(requestId);
            return;
        }

        if (outcome is RequestOutcome.Accepted accepted)
        {
            recovery.Reply = null;
            EventAccepted(requestId, recovery, reply, accepted.HttpStatus, Mono());
            return;
        }

        string message = FailureMessage(outcome);
        string reason = "the API did not accept it: " + message;
        End(
            recovery,
            EventRecoveryStatus.State.Failed,
            reason,
            new EventRecoveryReply.Failed(reason, HttpStatusOf(outcome)),
            EventEnd.Refused);
        long refusals = _refusedByApi.Count();
        if (Throttle.Due(refusals))
        {
            _log.EventNotAcceptedWarn(requestId, message, refusals);
        }
        else
        {
            _log.EventNotAcceptedDebug(requestId, message);
        }
    }

    /// <summary>
    /// The API took the event recovery, as its answer, or a marker of a session it does not wait for, says: the
    /// deadline for its snapshot complete counts from now, and the caller hears its request id, which a later
    /// answer of the API no longer changes.
    /// </summary>
    private void EventAccepted(
        long requestId, EventRecovery recovery, TaskCompletionSource<EventRecoveryReply> reply, int? httpStatus,
        long mono)
    {
        recovery.HeardAt = mono;
        if (recovery.Awaited.Count == 0)
        {
            // no session takes snapshot completes: nothing will say it arrived, so it ends here. Its
            // status ends first: a caller that reads it once the future completes sees it ended
            AwaitsNoMore(recovery);
        }

        _outbox.Reply(reply, new EventRecoveryReply.Accepted(requestId, httpStatus));
    }

    /// <summary>
    /// The event recoveries that waited for a session's channel are asked for once none waits. The
    /// maximum recovery time counts from when the client asked, the wait included: one past it expires
    /// as at a tick, and is not sent.
    /// </summary>
    private void ReleaseDeferred()
    {
        foreach (DeferredEvent waiting in new List<DeferredEvent>(_deferred))
        {
            Track track = TrackOf(waiting.ProducerId);
            if (!AwaitsChannel(track, Receivers(track, waiting.EventId)))
            {
                if (!_deferred.Remove(waiting))
                {
                    // its caller stopped waiting, and the ask before it made its room free
                    continue;
                }

                if (PastMaximum(waiting.DeferredAt, Mono()))
                {
                    Expired(waiting);
                }
                else
                {
                    RecoverEvent(
                        waiting.ProducerId, waiting.EventId, waiting.Stateful, waiting.Reply, waiting.DeferredAt);
                }
            }
        }
    }

    /// <summary>A deferred event recovery whose reset never ended in time: its caller hears it was not accepted.</summary>
    private void Expired(DeferredEvent waiting)
    {
        _counters.IncrementEventExpired();
        _outbox.Reply(
            waiting.Reply,
            new EventRecoveryReply.Refused("waited for a session's channel longer than the maximum recovery time"));
        long expired = _expiredDeferred.Count();
        string limit = JavaDuration(_settings.MaxRecoveryTime);
        if (Throttle.Due(expired))
        {
            _log.EventDeferredExpiredWarn(waiting.EventId, limit, expired);
        }
        else
        {
            _log.EventDeferredExpiredDebug(waiting.EventId, limit);
        }
    }

    /// <summary>Whether a request the client made at <paramref name="askedAt"/> has waited longer than the maximum recovery time.</summary>
    private bool PastMaximum(long askedAt, long mono) => mono - askedAt > Millis(_settings.MaxRecoveryTime);

    /// <summary>
    /// Gives up the event recoveries whose snapshot complete went with a lost queue: every one, for
    /// <paramref name="session"/> null, else those waiting for that session. Whoever still waits for the API's
    /// answer hears it failed.
    /// </summary>
    private void GiveUpEvents(int? session)
    {
        foreach (EventRecovery recovery in new List<EventRecovery>(_eventRecoveries.Values))
        {
            if (session == null || (recovery.Awaited.Contains(session.Value) && !recovery.Seen.Contains(session.Value)))
            {
                End(
                    recovery,
                    EventRecoveryStatus.State.Failed,
                    "its snapshot went with a lost queue",
                    new EventRecoveryReply.Failed("its snapshot went with a lost queue", null),
                    EventEnd.Abandoned);
                _log.EventGivenUp(recovery.RequestId, recovery.EventId);
            }
        }
    }

    /// <summary>
    /// No session the event recovery awaits is left without its snapshot complete: it ends. It completed
    /// when a session it awaited saw the snapshot complete, also one that closed since; with none - no
    /// session took snapshot completes of its producer when it was asked for, as a producer no session
    /// receives, or the sessions awaited closed before it - nothing says its snapshot reached the client,
    /// and it ends as failed, with no completion reported. So it does when the only sessions that took their
    /// marker had discarded part of what it sent (<see cref="FailedDiscarded"/>). The API took it, as the caller hears.
    /// </summary>
    private void AwaitsNoMore(EventRecovery recovery)
    {
        if (recovery.SawComplete)
        {
            EventCompleted(recovery);
        }
        else if (recovery.TookOut)
        {
            FailedDiscarded(recovery);
        }
        else
        {
            NotAwaited(recovery);
        }
    }

    /// <summary>
    /// The event recovery ends as failed, as the client has not got its payload: every session that took its marker
    /// had discarded part of what it sent while the producer was disabled. The caller still hears its request id,
    /// which a message of the request says the API took.
    /// </summary>
    private void FailedDiscarded(EventRecovery recovery)
    {
        End(
            recovery,
            EventRecoveryStatus.State.Failed,
            "its snapshot was discarded while the producer was disabled",
            new EventRecoveryReply.Accepted(recovery.RequestId, null),
            EventEnd.Abandoned);
        _log.EventEndedNotCompleted(
            recovery.RequestId, recovery.EventId, "its snapshot was discarded while the producer was disabled");
    }

    /// <summary>
    /// While the feed runs, the last session that could receive the event has closed with no awaited session's
    /// snapshot complete taken without a discard: it ends as failed. The caller hears it failed if the API has not
    /// answered and no session's marker had already claimed the reply, as for a lost queue.
    /// </summary>
    private void ReceiversGone(EventRecovery recovery)
    {
        End(
            recovery,
            EventRecoveryStatus.State.Failed,
            EventRecoveryStatuses.ReceiversGone,
            new EventRecoveryReply.Failed(EventRecoveryStatuses.ReceiversGone, null),
            EventEnd.Abandoned);
        _log.EventEndedNotCompleted(recovery.RequestId, recovery.EventId, EventRecoveryStatuses.ReceiversGone);
    }

    private void NotAwaited(EventRecovery recovery)
    {
        End(
            recovery,
            EventRecoveryStatus.State.Failed,
            EventRecoveryStatuses.NotAwaited,
            new EventRecoveryReply.Accepted(recovery.RequestId, null),
            EventEnd.Abandoned);
        _log.EventEndedNotCompleted(recovery.RequestId, recovery.EventId, EventRecoveryStatuses.NotAwaited);
    }

    private void EventCompleted(EventRecovery recovery)
    {
        End(
            recovery,
            EventRecoveryStatus.State.Completed,
            null,
            new EventRecoveryReply.Accepted(recovery.RequestId, null),
            EventEnd.Completed);
        _log.EventCompleted(recovery.RequestId, recovery.EventId);
        _events.EventRecoveryCompleted(recovery.ProducerId, recovery.EventId, recovery.RequestId);
    }

    /// <summary>Which counter an end of an event recovery counts.</summary>
    private enum EventEnd
    {
        Completed,
        Refused,
        Abandoned,
        Expired
    }

    /// <summary>
    /// Ends an event recovery, whichever way: it frees its place, cancels its call, ends its status,
    /// counts (not when the feed closes), and then answers a caller still waiting.
    /// </summary>
    private void End(
        EventRecovery recovery,
        EventRecoveryStatus.State state,
        string? reason,
        EventRecoveryReply answer,
        EventEnd? counted = null)
    {
        if (state != EventRecoveryStatus.State.Completed || recovery.TookOut)
        {
            // what it sent may still be ahead of a later one; one that completed only when a session discarded part
            // of it, as that session may still take the rest
            RememberEnded(recovery);
        }

        _eventRecoveries.Remove(recovery.RequestId);
        _outbox.Cancel(recovery.RequestId);
        _statuses.Ended(
            recovery.RequestId,
            state,
            DateTimeOffset.FromUnixTimeMilliseconds(Wall()),
            reason,
            Mono());
        switch (counted)
        {
            case EventEnd.Refused:
                _counters.IncrementEventRefused();
                break;
            case EventEnd.Abandoned:
                _counters.IncrementEventAbandoned();
                break;
            case EventEnd.Expired:
                _counters.IncrementEventExpired();
                break;
        }

        TaskCompletionSource<EventRecoveryReply>? reply = recovery.Reply;
        recovery.Reply = null;
        if (reply != null)
        {
            _outbox.Reply(reply, answer);
        }
    }

    /// <summary>What an event recovery sent may still be ahead of a later one, whether it completed or not.</summary>
    private void RememberEnded(EventRecovery recovery)
    {
        Track? track = _tracks.GetValueOrDefault(recovery.ProducerId);
        if (track != null)
        {
            Remember(track.EndedEvents, new Ended(recovery.RequestId, recovery.Seq));
        }
    }

    private static int? HttpStatusOf(RequestOutcome outcome) => outcome switch
    {
        RequestOutcome.StartRejected rejected => rejected.HttpStatus,
        RequestOutcome.CredentialsRejected rejected => rejected.HttpStatus,
        RequestOutcome.RateLimited limited => limited.HttpStatus,
        RequestOutcome.Failed failed => failed.HttpStatus,
        _ => null
    };

    /// <summary>Counts repeated failures, so the log shows the first and every thousandth.</summary>
    private sealed class Throttle
    {
        private long _failures;

        internal long Count() => Interlocked.Increment(ref _failures);

        internal static bool Due(long count) => count == 1 || count % 1_000 == 0;
    }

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
            Gap? gap = track.ProducerGap;
            if (point == NoPoint && _closing && gap != null)
            {
                // every session closed at shutdown, before what the producer's gap says they
                // missed: the point the client keeps goes back to its start all the same; one
                // never published stays so, since NO_POINT is below any point
                point = Math.Min(track.Published, gap.From);
                if (point != NoPoint && OwesFullSnapshot(track))
                {
                    point = OwedPoint(point);
                }
            }

            point = Capped(track, point);
            if (point != NoPoint
                && point != track.Published
                && (!_closing || track.Published == NoPoint || point < track.Published))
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
                    LateAgain(track, lane, mono);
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
        long afterStart = Math.Min(After(track, gapStart, out bool byRejection), LatestInstant);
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
            Clamped(track, requestId, gapStart, afterStart, byRejection);
        }

        _outbox.Request(new IOutbox.Call.Snapshot(
            track.Id,
            track.Producer.Name,
            requestId,
            afterStart == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(afterStart)));
    }

    /// <summary>
    /// A recovery asked for from <paramref name="after"/>, after the producer's stateful recovery window or a start
    /// the API rejected, not from <paramref name="gapStart"/>, where its oldest gap began: what the producer sent
    /// between them is not recovered. A warning the first time for that gap, whatever the reason; the re-issues of
    /// the same request, with the window moving on, are debug.
    /// </summary>
    private void Clamped(Track track, long requestId, long gapStart, long after, bool byRejection)
    {
        string gapStartText = InstantText(gapStart);
        long windowMinutes = Window(track) / 60_000;
        string afterText = InstantText(after);
        string dropped = JavaDuration(after - gapStart);
        bool warn = track.ClampWarnedFrom != gapStart;
        if (warn)
        {
            track.ClampWarnedFrom = gapStart;
        }

        if (byRejection)
        {
            string rejectedText = InstantText(track.RejectedUpTo);
            if (warn)
            {
                _log.ClampedByRejectionWarn(requestId, track.Id, gapStartText, rejectedText, afterText, dropped);
            }
            else
            {
                _log.ClampedByRejectionDebug(requestId, track.Id, gapStartText, rejectedText, afterText, dropped);
            }
        }
        else if (warn)
        {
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
