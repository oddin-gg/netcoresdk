using System.Collections.Concurrent;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>
/// The event recoveries' statuses by request id, as the Go SDK keeps them: from the request until
/// five minutes after the recovery ended, then forgotten. The recovery actor's thread writes them;
/// any thread reads them, and sees each status whole.
/// <para>
/// The five minutes are a duration between two local events, so they run on the feed clock's
/// monotonic side: a step of the wall clock neither forgets a status early nor keeps it longer. The
/// instants a status publishes, <see cref="EventRecoveryStatus.StartedAt"/> and
/// <see cref="EventRecoveryStatus.EndedAt"/>, are wall time, as the caller gave them.
/// </para>
/// <para>
/// Bounded: the pending ones are the event recoveries in flight, at most
/// <see cref="RecoverySettings.EventRecoveries"/> per producer; of the ended ones it keeps
/// <see cref="EndedKept"/> at most, and one more drops the one that ended first, before its five
/// minutes, counted. The actor forgets the ended ones on its ticks, and a read never shows one past
/// its five minutes, so between two ticks nothing is shown longer than it should be.
/// </para>
/// <para>
/// A feed whose close gave up waiting for the actor <see cref="Abandon"/>s them: the actor may not
/// run again, so a pending one reads failed from then on, whenever the actor ends it.
/// </para>
/// </summary>
internal sealed class EventRecoveryStatuses
{
    /// <summary>How long an ended recovery's status is kept: the Go SDK's grace period.</summary>
    internal static readonly TimeSpan Retention = TimeSpan.FromMinutes(5);

    /// <summary>How many ended recoveries' statuses are kept at most.</summary>
    internal const int EndedKept = 10_000;

    /// <summary>Why a recovery the close left pending failed.</summary>
    internal const string FeedClosed = "the feed closed";

    /// <summary>Why a recovery the API accepted failed when no session awaited its snapshot complete.</summary>
    internal const string NotAwaited = "no session awaits its snapshot complete, so nothing says it arrived";

    /// <summary>Why an event recovery failed when the last session that could receive the event closed first.</summary>
    internal const string ReceiversGone = "every session that could receive the event closed before it was done";

    private static readonly string RetentionText = RecoveryMachine.JavaDuration(Retention);

    /// <summary>A status and the monotonic reading of when it ended.</summary>
    internal sealed record Kept(EventRecoveryStatus Status, long EndedMono);

    /// <summary>When the feed's close gave up waiting for the actor, on both sides of the clock.</summary>
    private sealed record Abandoned(DateTimeOffset At, long Mono);

    private readonly IDictionary<long, Kept> _statuses;

    /// <summary>The ended statuses, in the order they ended; the actor's thread's only.</summary>
    private readonly Queue<Kept> _ended = new();

    /// <summary>Orders <see cref="Abandon"/> and <see cref="Ended"/>: nothing ends well after it, or a read sees it undone.</summary>
    private readonly Lock _lock = new();

    /// <summary>Null before the close gave up waiting for the actor.</summary>
    private volatile Abandoned? _abandoned;

    private readonly FeedClock _clock;
    private readonly RecoveryCounters _counters;
    private readonly int _endedKept;
    private readonly RecoveryLog _log;

    internal EventRecoveryStatuses(FeedClock clock, RecoveryCounters counters)
        : this(clock, counters, EndedKept)
    {
    }

    /// <summary>With a bound a test sets.</summary>
    internal EventRecoveryStatuses(FeedClock clock, RecoveryCounters counters, int endedKept)
        : this(clock, counters, endedKept, new ConcurrentDictionary<long, Kept>())
    {
    }

    /// <summary>With the map a test reads through, to act between a read of it and the next.</summary>
    internal EventRecoveryStatuses(
        FeedClock clock, RecoveryCounters counters, int endedKept, IDictionary<long, Kept> statuses)
        : this(clock, counters, endedKept, statuses, null)
    {
    }

    /// <summary>With the log the warning of a status forgotten early goes to.</summary>
    internal EventRecoveryStatuses(
        FeedClock clock, RecoveryCounters counters, int endedKept, IDictionary<long, Kept> statuses, RecoveryLog? log)
    {
        _clock = clock;
        _counters = counters;
        _endedKept = endedKept;
        _statuses = statuses;
        _log = log ?? new RecoveryLog(NullLogger.Instance);
    }

    /// <summary>With the log the warning of a status forgotten early goes to.</summary>
    internal EventRecoveryStatuses(FeedClock clock, RecoveryCounters counters, RecoveryLog log)
        : this(clock, counters, EndedKept, new ConcurrentDictionary<long, Kept>(), log)
    {
    }

    /// <summary>The recovery's status, or null for an id never asked for or one that ended more than five minutes ago.</summary>
    internal EventRecoveryStatus? Get(long requestId)
    {
        // abandoned before the map: the other way round, a status read pending, then completed and
        // abandoned before the next line, would read failed, and the read after it completed
        Abandoned? gone = _abandoned;
        if (!_statuses.TryGetValue(requestId, out Kept? kept))
        {
            return null;
        }

        EventRecoveryStatus status = kept.Status;
        long endedMono = kept.EndedMono;
        if (gone != null && status.StateValue == EventRecoveryStatus.State.Pending)
        {
            status = status.Ended(EventRecoveryStatus.State.Failed, gone.At, FeedClosed);
            endedMono = gone.Mono;
        }

        return Expired(status, endedMono, _clock.MonoMillis()) ? null : status;
    }

    /// <summary>The feed's close gave up waiting for the actor: pending recoveries read as failed from now on.</summary>
    internal void Abandon()
    {
        lock (_lock)
        {
            if (_abandoned == null)
            {
                _abandoned = new Abandoned(_clock.Wall().GetUtcNow(), _clock.MonoMillis());
            }
        }
    }

    /// <summary>An event recovery asked for.</summary>
    internal void Pending(long requestId, long producerId, URN eventId, DateTimeOffset at)
    {
        _statuses[requestId] = new Kept(EventRecoveryStatus.Pending(requestId, producerId, eventId, at), 0);
    }

    /// <summary>
    /// A pending recovery reached its end, at <paramref name="at"/> by the wall clock, which is what it
    /// publishes, and <paramref name="mono"/> by the monotonic one, which its retention counts from; one not
    /// pending - unknown, or ended already - stays as it is. The actor's thread only.
    /// </summary>
    internal void Ended(long requestId, EventRecoveryStatus.State state, DateTimeOffset at, string? reason, long mono)
    {
        if (!_statuses.TryGetValue(requestId, out Kept? kept)
            || kept.Status.StateValue != EventRecoveryStatus.State.Pending)
        {
            return;
        }

        Kept done;
        lock (_lock)
        {
            Abandoned? gone = _abandoned;
            // what a read has shown since the close gave up is what it stays
            done = gone == null
                ? new Kept(kept.Status.Ended(state, at, reason), mono)
                : new Kept(
                    kept.Status.Ended(EventRecoveryStatus.State.Failed, gone.At, FeedClosed), gone.Mono);
            _statuses[requestId] = done;
        }

        _ended.Enqueue(done);
        if (_ended.Count > _endedKept)
        {
            Forget(_ended.Dequeue());
            long dropped = _counters.IncrementEventStatusesDropped();
            if (dropped == 1 || dropped % 1_000 == 0)
            {
                _log.EventStatusesDropped(_endedKept, RetentionText, dropped);
            }
        }
    }

    /// <summary>Forgets the statuses that ended more than five minutes ago. The actor's thread only.</summary>
    internal void Expire(long mono)
    {
        while (_ended.TryPeek(out Kept? oldest) && Expired(oldest.Status, oldest.EndedMono, mono))
        {
            _ended.Dequeue();
            Forget(oldest);
        }
    }

    /// <summary>How many statuses are kept, pending and ended.</summary>
    internal int Size() => _statuses.Count;

    /// <summary>Removes the status, unless its id has been asked for again since.</summary>
    private void Forget(Kept kept)
    {
        ((ICollection<KeyValuePair<long, Kept>>)_statuses).Remove(
            new KeyValuePair<long, Kept>(kept.Status.RequestId, kept));
    }

    private static bool Expired(EventRecoveryStatus status, long endedMono, long mono)
        => status.EndedAt != null && mono - endedMono > Millis(Retention);

    private static long Millis(TimeSpan duration) => duration.Ticks / TimeSpan.TicksPerMillisecond;
}
