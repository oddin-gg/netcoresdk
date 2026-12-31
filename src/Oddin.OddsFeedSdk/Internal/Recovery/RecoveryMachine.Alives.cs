using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal sealed partial class RecoveryMachine
{
    /// <summary>
    /// An alive from the SDK's own alive channel: the producer is there. It measures the producer's
    /// clock offset and alive interval; subscribed, it is the point everything before was sent;
    /// unsubscribed, the producer has stopped sending since the last one that was. One without a
    /// positive timestamp is ignored: as the producer's clock it would put the producer's now at or
    /// before the epoch, and every recovery and resume point capped at it with it.
    /// </summary>
    /// <param name="producerId">The producer the alive is of.</param>
    /// <param name="generatedAt">The alive's stamp, as the producer wrote it.</param>
    /// <param name="subscribed">Whether the alive says the feed is subscribed.</param>
    /// <param name="markAt">
    /// <paramref name="generatedAt"/>, or the producer's now at receipt when the alive is stamped ahead of
    /// it: the alive dispatcher's reading of the producer's clock. The points are placed by it, no later
    /// than the SDK's clock (see <see cref="PointNow"/>): the safe point is this mark, or the SDK's clock
    /// at receipt if that is earlier. The offset ages are read by is measured from
    /// <paramref name="generatedAt"/> as it is.
    /// </param>
    /// <param name="received">
    /// When the SDK received it: the wall reading is compared with the producer's clock and published, the
    /// monotonic one measures the alive interval and orders it against the recovery's acceptance.
    /// </param>
    /// <param name="epoch">
    /// The producer's enable epoch when the alive was delivered: the tick brings the producer up only when
    /// this is the epoch it has now, so an alive from before the client disabled it says nothing of it.
    /// </param>
    /// <remarks>
    /// Its offset for the stateful recovery window's start is told with <see cref="OffsetSeen"/> before,
    /// with those of the alives the actor joined with it.
    /// </remarks>
    internal void Alive(long producerId, long generatedAt, long markAt, Stamp received, bool subscribed, long epoch)
    {
        Track? track = Known(producerId);
        if (track == null)
        {
            return;
        }

        if (!Enabled(track) || !_producers.EnabledIn(producerId, epoch))
        {
            if (!subscribed && generatedAt > 0 && _producers.MayHaveBeenEnabledAt(producerId, epoch))
            {
                UnsubscribedBeforeAChange(track, Math.Min(markAt, received.Wall));
            }

            return;
        }

        if (generatedAt <= 0)
        {
            // the alive dispatcher refuses and logs it before it gets here
            return;
        }

        Sampled(track, generatedAt, received);
        long mono = Mono();
        // the alive after the one that gave a recovery up: it may be asked for again
        track.AwaitsAlive = false;
        track.AliveEpoch = epoch;
        if (track.LastAliveAt == 0 || received.Mono - track.LastAliveAt > 2 * track.AliveInterval)
        {
            // the offset was stale, or there was none: a window of stale samples from before does not count it
            track.OffsetFreshAt = received.Mono;
        }

        bool first = track.LastAliveAt == 0;
        if (!first)
        {
            // a second at least, and the maximum inactivity at most, unless that is less
            long measured = Math.Clamp(
                received.Mono - track.LastAliveAt,
                1_000,
                Math.Max(1_000, Millis(_settings.MaxInactivity)));
            track.AliveInterval += (measured - track.AliveInterval) / 4;
        }

        track.LastAliveAt = received.Mono;
        long point = Math.Min(markAt, received.Wall);
        track.LastAliveMark = point;
        // ages read the producer's clock as this alive shows it; the points as the alives of the minute show it
        track.Offset = received.Wall - generatedAt;
        track.MarkOffset = received.Wall - markAt;
        track.Skew = received.Wall - received.Mono;
        Stamp firstClock = track.FirstClock ?? received;
        if (track.FirstClock == null)
        {
            track.FirstClock = received;
            track.FirstPoint = point;
        }

        if (first)
        {
            // the producer's clock as this alive shows it at its receipt, not when the actor handles it
            long at = Math.Min(point, PointAt(track, firstClock));
            track.FirstPoint = Math.Min(track.FirstPoint, at);
            CapSeeds(track, at);
            Stamp? disabledClock = track.DisabledClock;
            if (disabledClock != null)
            {
                // disabled before this alive told the producer's clock: what it dropped came after the disable, which
                // a start ahead of that clock, kept as the disabled start, must not pass
                track.DisabledClock = null;
                track.RevisableDisable = disabledClock;
                CapSeeds(track, PointAt(track, disabledClock.Value));
            }
        }
        else if (!track.EverRecovered && track.ActiveRecovery == null)
        {
            // no recovery completed nor in flight: an alive that places the producer's clock at the first
            // alive's receipt earlier than it was placed takes the sessions' starts back to it, as the two
            // joined in one slot would; after a request refused or given up it still may, but not while one
            // is in flight nor once one has completed
            long at = PointAt(track, firstClock);
            if (at < track.FirstPoint)
            {
                track.FirstPoint = at;
                CapSeeds(track, at);
                Stamp? disabled = track.RevisableDisable;
                if (disabled != null)
                {
                    // the disable on the corrected clock, which lies before the first alive's receipt
                    CapSeeds(track, PointAt(track, disabled.Value));
                }
            }
        }
        else if (!track.EverRecovered && track.RevisableDisable != null)
        {
            // a request is in flight, asked from the disable as the first alive placed it: a later alive that shows
            // the producer's clock earlier takes the disable back to it, and what lies between is no part of the
            // request. A gap of the producer's from there, which the request does not cover, asks for it once the
            // request completes
            long at = PointAt(track, firstClock);
            if (at < track.FirstPoint)
            {
                track.FirstPoint = at;
                Active active = track.ActiveRecovery!;
                long disable = UnrecoveredStart(track, PointAt(track, track.RevisableDisable.Value));
                if (disable < RecoveryStart(track, active))
                {
                    track.ProducerGap = OpenGap(track, track.ProducerGap, disable, false);
                }
            }
        }
        else
        {
            // a later alive can no longer correct the clock: the disable stays where it was placed
            track.RevisableDisable = null;
        }

        _producers.SetLastMessageTimestamp(producerId, Math.Max(1, received.Wall));
        if (track.Inactive)
        {
            // an alive after a gap re-arms the cap at once
            track.Inactive = false;
            Rearm(track);
        }

        if (subscribed)
        {
            track.SafePoint = Math.Max(track.SafePoint, point);
        }
        else
        {
            Active? active = track.ActiveRecovery;
            if (active != null && active.Accepted && received.Mono >= active.AcceptedAt)
            {
                // before the gap is opened, which numbers the producer's own gap anew, past what the recovery covers
                AskedAgainFrom(track, active);
                OpenProducerGap(track, point);
                // still unsubscribed after the producer took the request: it lost it, restarting say,
                // and will send neither the snapshot nor its snapshot complete
                GiveUp(track, mono, "the producer says unsubscribed since it accepted it", false);
                track.AwaitsAlive = true;
            }
            else
            {
                if (active != null)
                {
                    // an alive before the API took the request: the recovery still covers the gap the alive renumbers
                    AskedAgainFrom(track, active);
                }

                OpenProducerGap(track, point);
            }

            MarkDown(track, StatusCause.Unsubscribed);
        }

        MaybeRequest(track, mono);
    }

    /// <summary>
    /// An unsubscribed alive that came while the producer was enabled and is handled after the client disabled it, or
    /// disabled and enabled it again: it is no alive of the producer as it is now, so it sets no status, brings
    /// nothing up and gives no recovery up, but the producer had stopped sending after the last subscribed alive, and a
    /// session may have taken a message after that, so the checkpoint at the disable lies past it. The producer's gap
    /// opens from there, as the alive would have opened it handled in its place, and is joined by what the enable
    /// opens; a recovery in flight does not cover it, and one more follows.
    /// </summary>
    /// <param name="track">The producer the alive is of.</param>
    /// <param name="point">
    /// The producer's clock as the alive shows it, where the gap starts when no subscribed alive came
    /// before, nor any other alive that places the producer's clock earlier.
    /// </param>
    private void UnsubscribedBeforeAChange(Track track, long point)
    {
        OpenProducerGap(track, point);
        MaybeRequest(track, Mono());
    }

    /// <summary>
    /// An alive received now and handed over alone: its offset is kept, and its epoch is the producer's
    /// now, taken before its state is read.
    /// </summary>
    internal void Alive(long producerId, long generatedAt, long markAt, Stamp received, bool subscribed)
    {
        long epoch = _producers.EnableEpoch(producerId);
        OffsetSeen(producerId, generatedAt, received);
        Alive(producerId, generatedAt, markAt, received, subscribed, epoch);
    }

    /// <summary>
    /// The offset an alive shows, kept among those of the last minute that the stateful recovery
    /// window's start is read by. The actor tells it of every alive of a slot before it hands any of
    /// them to <see cref="Alive(long, long, long, Stamp, bool, long)"/>, which gets only the few it
    /// needs: one on time joined with a later one stamped ahead holds the window's start at the
    /// producer's clock before a recovery can be asked for, as it would have alone. One without a
    /// positive stamp is ignored, as <see cref="Alive(long, long, long, Stamp, bool, long)"/> ignores
    /// it; one of a producer the list does not have is counted there.
    /// </summary>
    internal void OffsetSeen(long producerId, long generatedAt, Stamp received)
    {
        Track? track = _tracks.GetValueOrDefault(producerId);
        if (track == null || generatedAt <= 0)
        {
            return;
        }

        KeepOffset(track, ClockOffset.Measured(generatedAt, received), received.Mono);
    }

    /// <summary>An alive whose stamp is not ahead of the producer's now: its own stamp is its mark.</summary>
    internal void Alive(long producerId, long generatedAt, Stamp received, bool subscribed)
        => Alive(producerId, generatedAt, generatedAt, received, subscribed);

    /// <summary>
    /// An alive the actor joined with others in one slot and does not hand over itself: before the machine
    /// has handled an alive of the producer, the sessions' starts are capped at the producer's clock as this
    /// one shows it at its own receipt, as <see cref="Alive(long, long, long, Stamp, bool, long)"/> would
    /// have capped them had it been handled on its own, not at the receipt of the later one it does hand
    /// over. Only lowered, so the earliest wins. The earliest receipt told is the first alive's, which a
    /// later alive places again until the producer has a recovery in flight or completed. One
    /// <see cref="Alive(long, long, long, Stamp, bool, long)"/> would ignore is ignored here too, also for
    /// the enable epoch it came in; after the first alive it changes nothing. Unlike its offset
    /// (<see cref="OffsetSeen"/>), an alive of the disabled time caps nothing: a disable before the first
    /// alive is placed by the SDK's clock until an alive that counts places it on the producer's
    /// (<see cref="PublishedPoint"/>), and a start capped meanwhile at the clock of an alive that came
    /// after the disable would let the published point pass what the sessions dropped since.
    /// </summary>
    /// <param name="producerId">The producer the alive is of.</param>
    /// <param name="generatedAt">The alive's stamp, as the producer wrote it.</param>
    /// <param name="markAt">As for <see cref="Alive(long, long, long, Stamp, bool, long)"/>.</param>
    /// <param name="received">When the SDK received it, as for <see cref="Alive(long, long, long, Stamp, bool, long)"/>.</param>
    /// <param name="epoch">As for <see cref="Alive(long, long, long, Stamp, bool, long)"/>.</param>
    internal void ClockSeen(long producerId, long generatedAt, long markAt, Stamp received, long epoch)
    {
        Track? track = Known(producerId);
        if (track == null
            || !Enabled(track)
            || !_producers.EnabledIn(producerId, epoch)
            || generatedAt <= 0
            || track.LastAliveAt != 0)
        {
            return;
        }

        long point = Math.Min(markAt, received.Wall);
        Stamp? firstClock = track.FirstClock;
        if (firstClock == null || received.Mono < firstClock.Value.Mono)
        {
            // the earliest receipt is the first alive's, whichever of the slot's alives is told first
            track.FirstClock = received;
            track.FirstPoint = firstClock == null ? point : Math.Min(track.FirstPoint, point);
        }
        else
        {
            track.FirstPoint = Math.Min(track.FirstPoint, point);
        }

        CapSeeds(track, point);
    }

    /// <summary>
    /// Keeps the offset an alive shows among those of the last minute, as the alive dispatcher keeps
    /// them for its marks: the newest one older than the minute stays, as the one before a lone alive.
    /// </summary>
    private static void KeepOffset(Track track, ClockOffset offset, long mono)
    {
        List<Measured> offsets = track.Offsets;
        offsets.Add(new Measured(offset, mono));
        while (offsets.Count > MaxOffsetsKept
               || (offsets.Count > 1 && offsets[1].Mono < mono - OffsetMinute))
        {
            offsets.RemoveAt(0);
        }
    }
}
