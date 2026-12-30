using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal sealed partial class RecoveryMachine
{
    /// <summary>
    /// A session has finished a message of the producer. A live one moves the session's checkpoint;
    /// a snapshot one, from a recovery, does neither. One without a positive timestamp moves none of
    /// that, though it was delivered: the stamp would publish 0 or less as the last processed timestamp.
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
    /// The epoch of the queue it came from: one of a queue lost or replaced is handled the same.
    /// </param>
    /// <param name="requestId">The recovery's request id a snapshot message carries, 0 for a live one.</param>
    /// <param name="done">When its handling ended, the client's callback included, on the monotonic clock.</param>
    internal void Processed(
        int id, long producerId, long generatedAt, long markAt, Stamp taken, long queueEpoch, long requestId,
        long done)
    {
        SessionState? session = _sessions.GetValueOrDefault(id);
        // later (recovery-5): the session's replay time, from done
        Track? track = Known(producerId);
        Lane? lane = session == null || track == null ? null : session.Lanes.GetValueOrDefault(producerId);
        if (session == null || track == null || lane == null)
        {
            return;
        }

        _producers.SetLastMessageTimestamp(producerId, Math.Max(1, taken.Wall));
        // later (recovery-2): whether the delivery is of the current queue, and the lane's last take
        // later (recovery-5): settle the jumps the session's deliveries no longer need
        Sampled(track, generatedAt, taken);
        if (requestId != 0)
        {
            StillArriving(track, id, requestId);
        }

        if (generatedAt <= 0)
        {
            // not a time: the stamp would publish 0 or less as the last processed timestamp
            // later (recovery-3): heard(track, id, generatedAt, requestId)
            return;
        }

        _producers.SetLastProcessedMessageGenTimestamp(producerId, generatedAt);
        // later (recovery-3): heard(track, id, generatedAt, requestId)
        if (requestId == 0)
        {
            // later (recovery-5): the late delivery's start, read before the checkpoint moves
            Took(lane, generatedAt, markAt, taken);
            // later (recovery-5): observeLate
            // later (recovery-6): sample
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
        // later (recovery-2): whether the delivery is of the current queue, and the lane's last take
        // later (recovery-5): settle the jumps the session's deliveries no longer need
        Sampled(track, generatedAt, taken);
        // later (recovery-3): heard(track, id, generatedAt, 0)
        // later (recovery-5): the late delivery's start, read before the checkpoint moves
        if (subscribed)
        {
            Took(lane, generatedAt, markAt, taken);
        }

        // later (recovery-5): observeLate
        // later (recovery-6): sample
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
        if (track == null)
        {
            return;
        }

        // later (recovery-6): a snapshot complete of a queue a reset replaces is ignored
        // later (recovery-8): once the feed is closing, a snapshot complete completes nothing
        Active? active = track.ActiveRecovery;
        if (active != null && active.RequestId == requestId)
        {
            if (active.Awaited.Contains(id))
            {
                if (active.Seen.Add(id))
                {
                    // later (recovery-3): active.HeardAt = Mono()
                }

                // later (recovery-6): a pending reset the session has what the recovery sent for is cancelled
                if (!active.Accepted)
                {
                    // a snapshot complete says the API took the request, whatever it answers later
                    Accepted(track, active, Mono());
                }

                if (track.ActiveRecovery == active && active.Seen.IsSupersetOf(active.Awaited))
                {
                    Complete(track, active, Mono());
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

        // later (recovery-7): an event recovery's snapshot complete
        _counters.IncrementUnknownCompletions();
        _log.UnknownSnapshotComplete(producerId, requestId);
    }

    internal void RecoveryDiscarded(int id, long producerId, long requestId, bool eventRecovery)
        => throw new NotImplementedException();

    internal void RecoveryDiscarded(int id, long producerId, long requestId)
        => throw new NotImplementedException();

    internal void DiscardedAtClose(long producerId, long requestId) => throw new NotImplementedException();
}
