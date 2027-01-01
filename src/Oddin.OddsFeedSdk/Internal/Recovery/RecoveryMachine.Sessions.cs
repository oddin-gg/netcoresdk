using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal sealed partial class RecoveryMachine
{
    /// <summary>
    /// A session has finished a message of the producer. A live one moves the session's checkpoint and
    /// says how late the session is; a snapshot one, from a recovery, does neither, and counts as the session's replay
    /// time. One without a positive timestamp moves none of that, though it was delivered: the stamp would publish 0 or less as the last processed timestamp.
    /// </summary>
    /// <param name="id">The session that finished the message.</param>
    /// <param name="producerId">The producer the message is of.</param>
    /// <param name="generatedAt">The message's stamp, as the producer wrote it.</param>
    /// <param name="markAt">
    /// The stamp the session's checkpoint is taken from: <paramref name="generatedAt"/>, or the producer's
    /// now at receipt when the message is stamped ahead of it; no later than the SDK's clock at
    /// <paramref name="taken"/>.
    /// </param>
    /// <param name="taken">
    /// When the session's dispatcher took it: the wall reading is published and compared with the
    /// producer's clock, the monotonic one is the sample's reading.
    /// </param>
    /// <param name="queueEpoch">
    /// The epoch of the queue it came from: one of a queue lost or replaced is handled the same, but is no evidence of
    /// how late the session is now.
    /// </param>
    /// <param name="requestId">The recovery's request id a snapshot message carries, 0 for a live one.</param>
    /// <param name="done">When its handling ended, the client's callback included, on the monotonic clock.</param>
    internal void Processed(
        int id, long producerId, long generatedAt, long markAt, Stamp taken, long queueEpoch, long requestId,
        long done)
    {
        SessionState? session = _sessions.GetValueOrDefault(id);
        if (session != null)
        {
            // whatever its producer and its queue: the session spent the time on it
            session.Replayed.Message(taken.Mono, requestId != 0, done);
        }

        Track? track = Known(producerId);
        Lane? lane = session == null || track == null ? null : session.Lanes.GetValueOrDefault(producerId);
        if (session == null || track == null || lane == null)
        {
            return;
        }

        _producers.SetLastMessageTimestamp(producerId, Math.Max(1, taken.Wall));
        bool current = Current(session, queueEpoch);
        if (current)
        {
            TookOn(lane, taken, queueEpoch);
        }

        Settle(session, taken.Mono);
        Sampled(track, generatedAt, taken);
        if (requestId != 0)
        {
            StillArriving(track, id, requestId);
        }

        if (generatedAt <= 0)
        {
            // not a time: the stamp would publish 0 or less as the last processed timestamp, and as
            // the sample it would read as an age from the epoch, which starts a recovery. A snapshot
            // message is still heard: the request id says it is on its way, whatever it is stamped
            if (requestId != 0)
            {
                Heard(track, id, generatedAt, requestId);
            }

            return;
        }

        _producers.SetLastProcessedMessageGenTimestamp(producerId, generatedAt);
        Heard(track, id, generatedAt, requestId);
        if (requestId == 0)
        {
            // before the checkpoint moves: what the queue may have lost lies after where it held from before this
            // delivery
            long from = StartAt(lane, taken.Mono);
            long repeat = RepeatAt(lane, taken.Mono);
            Starts asked = HeldAsked(lane);
            Took(lane, generatedAt, markAt, taken);
            if (current)
            {
                ObserveLate(session, lane, track, generatedAt, taken, from, repeat, asked);
                Sample(session, lane, track, generatedAt, taken);
            }
        }
    }

    /// <summary>With no end of its handling known: it took the session no time.</summary>
    internal void Processed(
        int id, long producerId, long generatedAt, long markAt, Stamp taken, long queueEpoch, long requestId)
        => Processed(id, producerId, generatedAt, markAt, taken, queueEpoch, requestId, taken.Mono);

    /// <summary>Of no queue the dispatcher names: taken for the session's current queue.</summary>
    internal void Processed(int id, long producerId, long generatedAt, long markAt, Stamp taken, long requestId)
        => Processed(id, producerId, generatedAt, markAt, taken, NewestQueue, requestId);

    /// <summary>A message whose stamp is not ahead of the producer's now: its own stamp is its mark.</summary>
    internal void Processed(int id, long producerId, long generatedAt, Stamp taken, long requestId)
        => Processed(id, producerId, generatedAt, generatedAt, taken, requestId);

    /// <summary>
    /// A session has finished an alive from its own queue: everything the producer sent before it is
    /// done, so a subscribed one moves the session's checkpoint. Both kinds are samples. One without
    /// a positive timestamp is ignored, as <see cref="Alive(long, long, long, Stamp, bool, long)"/> ignores it. The checkpoint is taken
    /// from <paramref name="markAt"/>, as <see cref="Processed(int, long, long, long, Stamp, long, long, long)"/>
    /// does.
    /// </summary>
    internal void SessionAlive(
        int id, long producerId, long generatedAt, long markAt, Stamp taken, long queueEpoch, bool subscribed)
    {
        if (generatedAt <= 0)
        {
            // not a time: the alive dispatcher logs the same alive on the SDK's own channel
            return;
        }

        Track? track = Known(producerId);
        SessionState? session = _sessions.GetValueOrDefault(id);
        Lane? lane = session == null || track == null ? null : session.Lanes.GetValueOrDefault(producerId);
        if (session == null || track == null || lane == null)
        {
            return;
        }

        _producers.SetLastProcessedMessageGenTimestamp(producerId, generatedAt);
        bool current = Current(session, queueEpoch);
        if (current)
        {
            TookOn(lane, taken, queueEpoch);
        }

        Settle(session, taken.Mono);
        Sampled(track, generatedAt, taken);
        Heard(track, id, generatedAt, 0);
        // before the checkpoint moves, as for a message
        long from = StartAt(lane, taken.Mono);
        long repeat = RepeatAt(lane, taken.Mono);
        Starts asked = HeldAsked(lane);
        if (subscribed)
        {
            Took(lane, generatedAt, markAt, taken);
        }

        if (current)
        {
            ObserveLate(session, lane, track, generatedAt, taken, from, repeat, asked);
            Sample(session, lane, track, generatedAt, taken);
        }
    }

    /// <summary>
    /// The session took something of the producer stamped <paramref name="generatedAt"/> and marked
    /// <paramref name="markAt"/>: its checkpoint moves to the mark, no later than the SDK's clock when
    /// it was taken (<see cref="PointNow"/>). The dispatcher gives the mark no later than the SDK's
    /// clock when the delivery arrived already, which is earlier, so a delivery that arrived before the
    /// producer's clock stepped back and was taken after does not move the checkpoint past the step. The
    /// stamp, as written, is what passes the mark of a completed recovery: see <see cref="OwedUntil"/>;
    /// one more than a day past the SDK's clock does not, as it is no sample of the producer's clock
    /// either.
    /// </summary>
    private static void Took(Lane lane, long generatedAt, long markAt, Stamp taken)
    {
        lane.Checkpoint = Math.Max(lane.Checkpoint, Math.Min(markAt, taken.Wall));
        if (unchecked(generatedAt - taken.Wall) <= FarAhead)
        {
            // a bad value, not a clock: it would pass every later mark, as it is no sample of the clock either
            lane.Stamped = Math.Max(lane.Stamped, generatedAt);
        }
    }

    /// <summary>Of no queue the dispatcher names: taken for the session's current queue.</summary>
    internal void SessionAlive(int id, long producerId, long generatedAt, long markAt, Stamp taken, bool subscribed)
        => SessionAlive(id, producerId, generatedAt, markAt, taken, NewestQueue, subscribed);

    /// <summary>An alive whose stamp is not ahead of the producer's now: its own stamp is its mark.</summary>
    internal void SessionAlive(int id, long producerId, long generatedAt, Stamp taken, bool subscribed)
        => SessionAlive(id, producerId, generatedAt, generatedAt, taken, subscribed);

    /// <summary>A session has seen a snapshot complete, whatever its queue's epoch.</summary>
    internal void SnapshotComplete(int id, long producerId, long requestId, long queueEpoch)
        => SnapshotComplete(id, producerId, requestId);

    /// <summary>
    /// A session has seen a snapshot complete; an id the actor has not in flight is counted, and
    /// ignored. Its queue's epoch changes nothing.
    /// </summary>
    internal void SnapshotComplete(int id, long producerId, long requestId)
    {
        Track? track = Known(producerId);
        SessionState? session = _sessions.GetValueOrDefault(id);
        if (track == null || (session != null && session.Underway != 0))
        {
            // from the queue the reset replaces: what it completes is asked for again once it is done
            return;
        }

        if (_closing)
        {
            // as a session's close does: at shutdown no recovery completes, no event recovery is told and no
            // producer comes up on a marker; an event recovery fails as the machine closes
            _log.SnapshotCompleteAtClose(producerId, requestId);
            return;
        }

        Active? active = track.ActiveRecovery;
        if (active != null && active.RequestId == requestId)
        {
            if (active.Awaited.Contains(id))
            {
                if (active.Seen.Add(id))
                {
                    // a session's first snapshot complete is a sign of life for the sessions still awaited, as an event
                    // recovery's is; a second one is not
                    active.HeardAt = Mono();
                }

                PendingReset? pending = session == null ? null : session.Pending;
                if (session != null && pending != null && pending.Asked.ContainsKey(producerId))
                {
                    // the session has what the recovery sent: a reset now would drop it
                    CancelResetQuietly(session, Mono());
                }

                if (!active.Accepted)
                {
                    // a snapshot complete says the API took the request, whatever it answers later
                    Accepted(track, active, Mono());
                }

                if (track.ActiveRecovery == active && active.Seen.IsSupersetOf(active.Awaited))
                {
                    Complete(track, active, Mono(), true);
                }
            }
            else if (!active.Accepted && session != null)
            {
                // a session taken out of the recovery, or one it never waited for, changes nothing for itself,
                // but its marker still says the API took the request
                Accepted(track, active, Mono());
            }

            return;
        }

        EventRecovery? recovery = _eventRecoveries.GetValueOrDefault(requestId);
        if (recovery != null && recovery.ProducerId == producerId)
        {
            if (recovery.Awaited.Contains(id))
            {
                // a session's second snapshot complete is no sign of life for the sessions still awaited
                bool first = recovery.Seen.Add(id);
                // a session that discarded part of the replay has not delivered it all: its marker ends its wait,
                // and says nothing of the payload
                if (!recovery.Discarded.Contains(id))
                {
                    recovery.SawComplete = true;
                }
                if (recovery.Seen.IsSupersetOf(recovery.Awaited))
                {
                    // its status ends before a caller still waiting hears the API took it
                    AwaitsNoMore(recovery);
                }
                else
                {
                    if (first)
                    {
                        recovery.HeardAt = Mono();
                    }

                    TaskCompletionSource<EventRecoveryReply>? reply = recovery.Reply;
                    if (reply != null)
                    {
                        // a snapshot complete says the API took the request: the caller hears so now
                        recovery.Reply = null;
                        _outbox.Reply(reply, new EventRecoveryReply.Accepted(requestId, null));
                    }
                }
            }
            else if (session != null && recovery.Receivers.Contains(id))
            {
                // a session taken out of it, or one it never waited for, changes nothing for itself, but its marker
                // still says the API took the request. A session that cannot receive the event says nothing of
                // it: its marker is ignored
                TaskCompletionSource<EventRecoveryReply>? reply = recovery.Reply;
                if (reply != null)
                {
                    recovery.Reply = null;
                    EventAccepted(requestId, recovery, reply, null, Mono());
                }
            }

            return;
        }

        _counters.IncrementUnknownCompletions();
        _log.UnknownSnapshotComplete(producerId, requestId);
    }

    internal void RecoveryDiscarded(int id, long producerId, long requestId, bool eventRecovery)
    {
        Track? track = Known(producerId);
        if (track == null || requestId == 0)
        {
            return;
        }

        if (_closing)
        {
            // the feed closes its sessions before their dispatchers are done: this one may have closed already
            DiscardedAtClose(track, requestId);
        }

        SessionState? session = _sessions.GetValueOrDefault(id);
        if (session == null)
        {
            DiscardedByLeftSession(track, id, requestId);
            return;
        }

        if (!session.Lanes.ContainsKey(producerId))
        {
            return;
        }

        Active? active = track.ActiveRecovery;
        if (active != null && active.RequestId == requestId)
        {
            if (active.Awaited.Contains(id))
            {
                if (!active.Seen.Contains(id))
                {
                    TakeOutOfRecovery(track, active, session);
                }
            }
            else if (!session.Info.TakesSnapshotComplete())
            {
                if (active.Discarded.Add(id))
                {
                    RetryWhatWasDropped(track, session, RecoveryStart(track, active), Starts.Of(active.After));
                }
                else
                {
                    DroppedAgain(track, session, RecoveryStart(track, active));
                }

                DownWhileDropped(track);
            }

            return;
        }

        EventRecovery? recovery = _eventRecoveries.GetValueOrDefault(requestId);
        if (recovery != null)
        {
            if (recovery.ProducerId == producerId && recovery.Awaited.Contains(id) && !recovery.Seen.Contains(id))
            {
                // the session stays awaited: it takes its marker, in its place in the queue, after whatever it still
                // runs of the replay, and the event recovery is not told before. Its dispatcher dropped a message of
                // it, so the session is alive: the first discard of a session puts off the deadline like a message
                // it delivered, and one told again does not
                if (recovery.Discarded.Add(id))
                {
                    recovery.HeardAt = Mono();
                }
            }

            return;
        }

        if (session.Info.TakesSnapshotComplete())
        {
            return;
        }

        Finished? finished = FinishedOf(track, requestId);
        if (finished != null)
        {
            if (finished.Discarded.Add(id))
            {
                RetryWhatWasDropped(track, session, finished.From, Starts.Of(finished.Asked));
                DownWhileDropped(track);
                MaybeRequest(track, Mono());
            }
            else
            {
                DroppedAgain(track, session, finished.From);
                DownWhileDropped(track);
            }
        }
        else if (!eventRecovery && !HasEnded(track.EndedList, requestId) && !HasEnded(track.EndedEvents, requestId))
        {
            ForgottenDiscarded(track, session, requestId);
        }
    }

    internal void RecoveryDiscarded(int id, long producerId, long requestId)
        => RecoveryDiscarded(id, producerId, requestId, false);

    internal void DiscardedAtClose(long producerId, long requestId)
    {
        Track? track = _tracks.GetValueOrDefault(producerId);
        if (track != null)
        {
            DiscardedAtClose(track, requestId);
        }
    }

    /// <summary>
    /// A session discarded a message of the recovery, or its snapshot complete, once the feed is closing: the
    /// published resume point goes back to where the recovery's messages began, if it is past that, whether the
    /// session has closed since and whether the actor handled the discard or closed with it still queued. So the
    /// point a client persists at shutdown never passes what a session did not get. Which session it was, and
    /// whether it had the marker already, are not looked at: the point only goes back, and the cost is at most a
    /// larger recovery at the next start. A request neither in flight nor among the producer's last completed ones
    /// needs nothing here: the gaps of one that ended without completing are still open, and a completed one the
    /// machine no longer remembers began no earlier than where a lane may still hold what it sent (<see
    /// cref="HeldFrom"/>), which the published point has not passed; a session still open gets its gap from there in
    /// <see cref="RecoveryDiscarded(int, long, long, bool)"/>. A discarded full snapshot publishes the point <see
    /// cref="OwedPoint"/> gives: 0, a full snapshot, or, with an initial snapshot interval, the timed start of its messages.
    /// </summary>
    private void DiscardedAtClose(Track track, long requestId)
    {
        Active? active = track.ActiveRecovery;
        Finished? finished = FinishedOf(track, requestId);
        bool full;
        if (active != null && active.RequestId == requestId)
        {
            full = active.After == 0;
        }
        else
        {
            full = finished != null && finished.Asked == 0;
        }

        long from = active != null && active.RequestId == requestId
            ? RecoveryStart(track, active)
            : finished != null ? finished.From : NoPoint;
        // NO_POINT is below any point: one never published stays so
        if (!_started || from == NoPoint)
        {
            return;
        }

        if (full)
        {
            from = OwedPoint(from);
        }

        if (from >= track.Published)
        {
            return;
        }

        string fromText = from == 0 ? "a full snapshot" : InstantText(from);
        _log.DiscardedAtClose(requestId, track.Id, fromText);
        track.Published = from;
        _producers.SetResumePoint(track.Id, from);
    }

    /// <summary>
    /// A discard of a session that has left, which a dispatcher posts after its session's close when the feed is
    /// closing: the session was not taken out of the recoveries it still awaits, as a close at shutdown leaves them,
    /// so it is now, and its marker, which follows, completes nothing. An event recovery with no session left ends
    /// as failed, as any whose snapshot was discarded; a recovery of the producer goes on without the session and is
    /// not completed here, as a close at shutdown completes none.
    /// </summary>
    private void DiscardedByLeftSession(Track track, int id, long requestId)
    {
        Active? active = track.ActiveRecovery;
        if (active != null && active.RequestId == requestId)
        {
            if (!active.Seen.Contains(id) && active.Awaited.Remove(id))
            {
                active.TookOut = true;
            }

            return;
        }

        EventRecovery? recovery = _eventRecoveries.GetValueOrDefault(requestId);
        if (recovery != null && recovery.ProducerId == track.Id && recovery.Awaited.Contains(id) && !recovery.Seen.Contains(id))
        {
            LeaveEventRecovery(recovery, id);
        }
    }

    /// <summary>
    /// A session that closed at shutdown, and discarded a message of the event recovery, leaves it: it cannot take its
    /// marker any more. The feed is closing, so nothing is told here: with no session left the event recovery ends as
    /// failed, as the client has not got its payload, and the caller still hears its request id, which a message of
    /// the request says the API took; with sessions left it waits for the close, which fails it. A session that is
    /// open is not taken out by a discard: it is awaited until its marker or its close.
    /// </summary>
    private void LeaveEventRecovery(EventRecovery recovery, int id)
    {
        recovery.Awaited.Remove(id);
        recovery.Discarded.Add(id);
        if (recovery.Awaited.Count == 0)
        {
            FailedDiscarded(recovery);
        }
    }

    /// <summary>
    /// Whether a delivery of the queue of <paramref name="queueEpoch"/> is evidence of how the session reads
    /// its current queue: it is of a queue not known to be gone, and while a reset is under way of one later
    /// than the newest the machine was told bound, the replacement, since the one it knows is the queue being
    /// replaced. What a queue that is gone had in flight is handled all the same, for the checkpoint and for
    /// the recovery it is heard for, but it says nothing of the queue that took its place: it moves no last
    /// take and is no sample. The epoch says which queue a fact is of, in whatever order the facts are handled.
    /// </summary>
    private static bool Current(SessionState session, long queueEpoch)
    {
        return queueEpoch > session.DeadQueueEpoch && (session.Underway == 0 || queueEpoch > session.QueueEpoch);
    }

    /// <summary>
    /// Whether what a session took says the recovery in flight is still on its way to it: a message
    /// of its snapshot, or one the snapshot and its snapshot complete queue behind - a live message or
    /// an alive sent before the request, or a snapshot message of an earlier recovery of the producer
    /// that failed, was given up or completed - a session taken out of it for what it discarded takes
    /// the rest of it once the producer is enabled again - or of an event recovery asked for before it,
    /// in flight, ended without completing, or completed after a session had discarded a part of it. Any
    /// of them puts off the deadline for its snapshot complete. An event recovery asked for since does
    /// not: one after another, they would hold a recovery whose snapshot complete is lost for the
    /// maximum recovery time. An event recovery's deadline is put off the same way, by its own snapshot
    /// and by what queues ahead of it: a recovery asked for before it, in flight or ended, or an event
    /// recovery asked for before it, in flight, ended without completing, or completed after a session
    /// had discarded a part of it. Before is the order the requests were sent in,
    /// <see cref="_sentSeq"/>: two sent at one clock reading are still one before the other.
    /// </summary>
    private void Heard(Track track, int id, long generatedAt, long requestId)
    {
        foreach (EventRecovery recovery in _eventRecoveries.Values)
        {
            if (recovery.ProducerId == track.Id
                && recovery.Awaited.Contains(id)
                && !recovery.Seen.Contains(id)
                && Ahead(track, recovery, generatedAt, requestId))
            {
                recovery.HeardAt = Mono();
            }
        }

        Active? active = track.ActiveRecovery;
        if (active != null
            && active.Awaited.Contains(id)
            && !active.Seen.Contains(id)
            && (requestId == 0 ? generatedAt < active.RequestedAt : Ahead(track, active, requestId)))
        {
            active.HeardAt = Mono();
        }
    }

    /// <summary>
    /// Whether what a session took is the event recovery's own snapshot, or queued ahead of it: a
    /// live message or an alive generated before it was asked for, or a snapshot message of a
    /// recovery of the producer asked for before it, in flight still or ended, or of an event recovery
    /// of the producer asked for before it, in flight still, ended without completing, or completed after a session
    /// had discarded a part of it.
    /// </summary>
    private bool Ahead(Track track, EventRecovery recovery, long generatedAt, long requestId)
    {
        if (requestId == 0)
        {
            return generatedAt < recovery.RequestedAt;
        }

        if (requestId == recovery.RequestId)
        {
            return true;
        }

        Active? active = track.ActiveRecovery;
        if (active != null && active.RequestId == requestId)
        {
            return active.Seq < recovery.Seq;
        }

        EventRecovery? other = _eventRecoveries.GetValueOrDefault(requestId);
        if (other != null)
        {
            return other.ProducerId == track.Id && other.Seq < recovery.Seq;
        }

        Finished? finished = FinishedOf(track, requestId);
        if (finished != null)
        {
            return finished.Seq < recovery.Seq;
        }

        return AskedBefore(track.EndedList, requestId, recovery.Seq)
               || AskedBefore(track.EndedEvents, requestId, recovery.Seq);
    }

    /// <summary>Whether the request id is one of <paramref name="ended"/>, sent before the request numbered <paramref name="seq"/>.</summary>
    private static bool AskedBefore(LinkedList<Ended> ended, long requestId, long seq)
    {
        foreach (Ended one in ended)
        {
            if (one.RequestId == requestId)
            {
                return one.Seq < seq;
            }
        }

        return false;
    }

    /// <summary>Whether a snapshot message of <paramref name="requestId"/> is the recovery's own, or queued ahead of it.</summary>
    private bool Ahead(Track track, Active active, long requestId)
    {
        if (requestId == active.RequestId)
        {
            return true;
        }

        EventRecovery? recovery = _eventRecoveries.GetValueOrDefault(requestId);
        if (recovery != null)
        {
            return recovery.ProducerId == track.Id && recovery.Seq < active.Seq;
        }

        // what ended or completed before the one in flight was asked for: the one in flight is the only one at a time
        return HasEnded(track.EndedList, requestId)
               || FinishedOf(track, requestId) != null
               || AskedBefore(track.EndedEvents, requestId, active.Seq);
    }

    /// <summary>
    /// The lane took a delivery of its session's current queue, of <paramref name="queueEpoch"/>: its last
    /// take, and the evidence of that queue. An epoch the dispatcher did not name (<see cref="NewestQueue"/>)
    /// is evidence of no queue in particular, so a loss of any queue takes it.
    /// </summary>
    private static void TookOn(Lane lane, Stamp taken, long queueEpoch)
    {
        lane.LastAt = Math.Max(lane.LastAt, taken.Mono);
        if (queueEpoch != NewestQueue)
        {
            lane.EvidenceEpoch = Math.Max(lane.EvidenceEpoch, queueEpoch);
        }
    }

    /// <summary>
    /// The machine has handled every delivery the session took up to <paramref name="taken"/>, on the
    /// monotonic clock: the dispatcher hands the session's deliveries to the client one at a time and posts
    /// each once it is done, in the order it took them, into the one queue of the samples. A completion's
    /// jump that only an earlier delivery could need is forgotten; a quiet lane keeps the jumps after its own
    /// last take, whatever its session's other lanes take, as it is late from the checkpoint it had then. A
    /// jump in the millisecond of <paramref name="taken"/> stays: a delivery taken in it may still come, and
    /// counts as taken before it (<see cref="CheckpointAt"/>). A sample the full queue dropped is never
    /// handled; this passes it all the same.
    /// </summary>
    private static void Settle(SessionState session, long taken)
    {
        if (taken <= session.Settled)
        {
            return;
        }

        session.Settled = taken;
        foreach (Lane lane in session.Lanes.Values)
        {
            long bound = lane.LastAt != 0 ? Math.Min(taken, lane.LastAt) : taken;
            for (int i = lane.Jumps.Count - 1; i >= 0; i--)
            {
                if (lane.Jumps[i].At < bound)
                {
                    lane.Jumps.RemoveAt(i);
                }
            }
        }
    }
}
