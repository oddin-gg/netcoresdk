using System.Globalization;
using System.Text;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal sealed partial class RecoveryMachine
{
    // ---- producer status

    /// <summary>
    /// Down for <paramref name="cause"/>, the status carrying the track's delayed flag: reported at the cause's
    /// level when the producer was up or down for another cause, and to the Java SDK 0.0.x's callback only when it
    /// was up or down for another public reason.
    /// </summary>
    private void MarkDown(Track track, StatusCause cause) => MarkDown(track, cause, track.Delayed);

    /// <summary>As above, the status carrying <paramref name="delayed"/> without changing the track's flag.</summary>
    private void MarkDown(Track track, StatusCause cause, bool delayed)
    {
        if (!EnabledAsHeard(track) || (track.Down && track.Cause == cause))
        {
            return;
        }

        Active? active = track.ActiveRecovery;
        if (active != null)
        {
            active.Causes.Add(cause);
        }

        // the callback of the Java SDK 0.0.x fires when the down flag or the public reason changes, not for a cause alone
        bool publicChange = !track.Down || track.Cause.Reason() != cause.Reason();
        track.Down = true;
        track.Cause = cause;
        _producers.SetDown(track.Id, true);
        _log.ProducerDown(track.Id, cause);
        Tell(track, new ProducerStatusChange(track.Id, true, delayed, cause, Wall()), publicChange);
    }

    /// <summary>
    /// Up for <paramref name="given"/>; the first time since the feed opened, whatever brought it up, it
    /// is up for its first recovery, which the client hears of once per producer, as in the Java SDK 0.0.x.
    /// </summary>
    private void MarkUp(Track track, StatusCause given)
    {
        if (!EnabledAsHeard(track) || !track.Down)
        {
            return;
        }

        StatusCause cause = track.ReportedUp ? given : StatusCause.FirstRecoveryCompleted;
        track.ReportedUp = true;
        track.Down = false;
        track.Cause = cause;
        _producers.SetDown(track.Id, false);
        _log.ProducerUp(track.Id, cause);
        Tell(track, new ProducerStatusChange(track.Id, false, track.Delayed, cause, Wall()), true);
    }

    /// <summary>A status change: the cause-level event always, the public one when the flag or reason changed.</summary>
    private void Tell(Track track, ProducerStatusChange change, bool publicChange)
    {
        track.Told = true;
        track.ToldDelayed = change.Delayed;
        if (publicChange)
        {
            _producers.StatusTold(
                change.ProducerId, change.Down, change.Delayed, change.Reason(), change.Timestamp);
            _events.ProducerStatus(change);
        }

        _events.ProducerCause(change);
    }

    /// <summary>
    /// Nothing is missing any more: the producer is up, unless a session processes it late, or keeps where it was
    /// late from (a late delivery since the last tick, a clock offset that lapsed), which holds it down for that until
    /// the session is on time again and what its queue may have lost is recovered. The status then says whether a
    /// session is late now, not what the last tick saw. Every way up but the delay check's own, which reads the same,
    /// comes through here.
    /// </summary>
    private void BringUp(Track track, StatusCause cause)
    {
        if (track.Delayed || AnyLateStart(track))
        {
            MarkDown(track, StatusCause.ProcessingDelay, AnyLate(track, Mono()));
        }
        else
        {
            MarkUp(track, cause);
        }
    }

    /// <summary>A producer down only for gaps that went away with a closed session comes back.</summary>
    private void UpIfNothingMissing(Track track)
    {
        if (track.Down
            && _connected
            && track.EverRecovered
            && track.ActiveRecovery == null
            && track.Cause != StatusCause.ProcessingDelay
            && !HasDownGaps(track))
        {
            // nothing is missing: what failed before does not count against what comes next
            Rearm(track);
            ClearRejectionsIfNothingMissing(track);
            BringUp(track, StatusCause.RecoveryCompleted);
        }
    }

    /// <summary>
    /// A producer that is down comes up at the tick once nothing is missing, however it got there.
    /// <see cref="UpIfNothingMissing"/> decides: connected, the first recovery done, no recovery in
    /// flight and no gap. This holds for every cause but a processing delay, and for three the condition
    /// that put the producer down must have ended as well: an unsubscribed producer is not waiting for an
    /// alive after it lost the request, a silent one has sent an alive since, and a failed one has no streak
    /// of failures left, with its cap spent and its cool-down running. A producer the client
    /// has disabled and enabled since the last alive the machine read waits for the first alive it reads
    /// after that, whether or not anything saw it disabled: the alives it ignored meanwhile may have said
    /// it unsubscribed, and a producer told up on nothing known would be put down by its next alive. A
    /// producer never disabled has the epoch it started with, so the rule does not touch it.
    /// </summary>
    private void UpIfNothingKeepsItDown(Track track)
    {
        if (track.Down
            && !_closing
            && track.AliveEpoch == _producers.EnableEpoch(track.Id)
            && (track.Cause switch
            {
                StatusCause.Unsubscribed => !track.AwaitsAlive,
                StatusCause.AliveIntervalViolation => !track.Inactive,
                StatusCause.RecoveryFailed => track.CapSpentAt == 0,
                StatusCause.ProcessingDelay => false,
                _ => true
            }))
        {
            UpIfNothingMissing(track);
        }
    }

    // ---- small things

    private bool AliveRecent(Track track, long mono)
        => track.LastAliveAt != 0
           && !track.Inactive
           && mono - track.LastAliveAt <= Millis(_settings.MaxInactivity);

    private bool Enabled(Track track) => _enabledView(track.Id);

    /// <summary>
    /// Whether the producer is enabled and the machine has handled every change of its state the client made: from
    /// a change until the machine has handled its fact, which comes next, the producer counts as disabled, so no
    /// recovery goes out, no status is told and the tick does not judge its silence before an enable has opened the
    /// gaps of the disabled time. That holds also when the client disabled and enabled it again and the machine has
    /// handled neither: the producer reads enabled then, but its epoch is ahead of the one the machine heard. A
    /// recovery asked meanwhile would cover none of the disabled time, and one more would follow it; a producer told
    /// up meanwhile would go down again at the enable. The epoch and the state are read together, in one reading: a
    /// disable and an enable between two separate readings would leave the epoch the machine heard and the state
    /// enabled. The view of the state is read before it, so a change after that view is in the one reading.
    /// </summary>
    private bool EnabledAsHeard(Track track)
    {
        return Enabled(track) && _producers.EnabledStillIn(track.Id, track.StateEpoch) && !track.Disabled;
    }

    /// <summary>
    /// Whether a session that receives the producer has no bound queue to send to yet: its reset is
    /// with the transport, or its lost channel has not been opened again.
    /// </summary>
    private bool AwaitsChannel(Track track)
    {
        foreach (SessionState session in _sessions.Values)
        {
            if ((session.Underway != 0 || session.Lost) && session.Lanes.ContainsKey(track.Id))
            {
                return true;
            }
        }

        return false;
    }

    private int Receivers(Track track)
    {
        int receivers = 0;
        foreach (SessionState session in _sessions.Values)
        {
            if (session.Lanes.ContainsKey(track.Id))
            {
                receivers++;
            }
        }

        return receivers;
    }

    /// <summary>
    /// The sessions that can receive the messages of one event of the producer: those that receive the producer and
    /// are not of specified matches, or are and were given the event. A session that is not among them gets no
    /// replay of the event, so its snapshot complete says nothing of it.
    /// </summary>
    private HashSet<int> Receivers(Track track, URN eventId)
    {
        var receivers = new HashSet<int>();
        foreach (SessionState session in _sessions.Values)
        {
            if (session.Lanes.ContainsKey(track.Id) && session.Info.Receives(eventId))
            {
                receivers.Add(session.Info.Id());
            }
        }

        return receivers;
    }

    /// <summary>The sessions an event recovery waits for: those among its receivers that take snapshot completes.</summary>
    private HashSet<int> Awaited(HashSet<int> receivers)
    {
        var awaited = new HashSet<int>();
        foreach (int id in receivers)
        {
            if (_sessions[id].Info.TakesSnapshotComplete())
            {
                awaited.Add(id);
            }
        }

        return awaited;
    }

    /// <summary>
    /// Whether a session among <paramref name="receivers"/>, the ones the event's messages can reach, has no bound queue
    /// to send to yet: its reset is with the transport, or its lost channel has not been opened again. One that
    /// cannot receive the event does not hold it back.
    /// </summary>
    private bool AwaitsChannel(Track track, HashSet<int> receivers)
    {
        foreach (int id in receivers)
        {
            SessionState? session = _sessions.GetValueOrDefault(id);
            if (session != null && (session.Underway != 0 || session.Lost) && session.Lanes.ContainsKey(track.Id))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The sessions a recovery of the producer waits for: those that receive it and take completions.</summary>
    private HashSet<int> Awaited(Track track)
    {
        var awaited = new HashSet<int>();
        foreach (SessionState session in _sessions.Values)
        {
            if (session.Info.TakesSnapshotComplete() && session.Lanes.ContainsKey(track.Id))
            {
                awaited.Add(session.Info.Id());
            }
        }

        return awaited;
    }

    /// <summary>The track of a producer of the list, or null, counted, for one the list does not have.</summary>
    private Track? Known(long producerId)
    {
        Track? track = _tracks.GetValueOrDefault(producerId);
        if (track == null)
        {
            long unknown = _counters.IncrementUnknownProducers();
            // the first, then one in a thousand: a feed of such a producer would flood the log
            if (unknown == 1 || unknown % 1_000 == 0)
            {
                _log.UnknownProducer(producerId, unknown);
            }
        }

        return track;
    }

    /// <summary>The track of a producer a session or a request already named.</summary>
    private Track TrackOf(long producerId)
    {
        Track? track = _tracks.GetValueOrDefault(producerId);
        if (track == null)
        {
            throw new InvalidOperationException("no producer " + producerId);
        }

        return track;
    }

    /// <summary>Millis on the monotonic clock: for every duration between two local events, never published.</summary>
    private long Mono() => _clock.MonoMillis();

    /// <summary>Epoch millis by the SDK's wall clock: for what is published, and for comparisons with a producer's clock.</summary>
    private long Wall() => _clock.WallMillis();

    private static long Millis(TimeSpan duration) => duration.Ticks / TimeSpan.TicksPerMillisecond;

    /// <summary>A duration as Java's <c>Duration.toString</c> writes it: zeros at the end of the fraction are dropped.</summary>
    internal static string JavaDuration(TimeSpan duration) => JavaDuration(Millis(duration));

    /// <summary>As above, from a duration in millis.</summary>
    private static string JavaDuration(long totalMillis)
    {
        long seconds = totalMillis / 1000;
        long millis = totalMillis % 1000;
        long hours = seconds / 3600;
        long minutes = seconds % 3600 / 60;
        long secs = seconds % 60;
        var text = new StringBuilder("PT");
        if (hours != 0)
        {
            text.Append(hours.ToString(CultureInfo.InvariantCulture)).Append('H');
        }

        if (minutes != 0)
        {
            text.Append(minutes.ToString(CultureInfo.InvariantCulture)).Append('M');
        }

        if (secs != 0 || millis != 0 || (hours == 0 && minutes == 0))
        {
            text.Append(secs.ToString(CultureInfo.InvariantCulture));
            if (millis != 0)
            {
                text.Append('.')
                    .Append(millis.ToString("000", CultureInfo.InvariantCulture).TrimEnd('0'));
            }

            text.Append('S');
        }

        return text.ToString();
    }

    /// <summary>An instant as Java's <c>Instant.toString</c> writes it, from epoch millis.</summary>
    private static string InstantText(long millis)
    {
        DateTime time = DateTimeOffset.FromUnixTimeMilliseconds(millis).UtcDateTime;
        string format = millis % 1000 == 0 ? "yyyy-MM-dd'T'HH:mm:ss'Z'" : "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
        return time.ToString(format, CultureInfo.InvariantCulture);
    }

}
