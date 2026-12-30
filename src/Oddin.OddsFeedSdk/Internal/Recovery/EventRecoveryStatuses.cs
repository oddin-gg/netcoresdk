using System.Collections.Concurrent;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>The event recoveries' statuses by request id.</summary>
internal sealed class EventRecoveryStatuses
{
    /// <summary>How long an ended recovery's status is kept.</summary>
    internal static readonly TimeSpan Retention = TimeSpan.FromMinutes(5);

    /// <summary>How many ended recoveries' statuses are kept at most.</summary>
    internal const int EndedKept = 10_000;

    /// <summary>Why a recovery the close left pending failed.</summary>
    internal const string FeedClosed = "the feed closed";

    /// <summary>Why a recovery the API accepted failed when no session awaited its snapshot complete.</summary>
    internal const string NotAwaited = "no session awaits its snapshot complete, so nothing says it arrived";

    /// <summary>Why an event recovery failed when the last session that could receive the event closed first.</summary>
    internal const string ReceiversGone = "every session that could receive the event closed before it was done";

    /// <summary>A status and the monotonic reading of when it ended.</summary>
    internal sealed record Kept(EventRecoveryStatus Status, long EndedMono);

    private readonly IDictionary<long, Kept> _statuses;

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
    {
        // What the event recoveries need of these they keep once they are written.
        _ = clock;
        _ = counters;
        _ = endedKept;
        _statuses = statuses;
    }

    /// <summary>The recovery's status, or null for an id never asked for or one that ended more than five minutes ago.</summary>
    internal EventRecoveryStatus? Get(long requestId) => throw new NotImplementedException();

    /// <summary>The feed's close gave up waiting for the actor: pending recoveries read as failed from now on.</summary>
    internal void Abandon() => throw new NotImplementedException();

    /// <summary>An event recovery asked for.</summary>
    internal void Pending(long requestId, long producerId, URN eventId, DateTimeOffset at)
        => throw new NotImplementedException();

    /// <summary>A pending recovery reached its end.</summary>
    internal void Ended(long requestId, EventRecoveryStatus.State state, DateTimeOffset at, string? reason, long mono)
        => throw new NotImplementedException();

    /// <summary>
    /// Forgets the statuses that ended more than five minutes ago. The machine calls it on every tick, so it
    /// works while there is nothing to forget; with a status kept it throws until the event recoveries are written.
    /// </summary>
    internal void Expire(long mono)
    {
        if (_statuses.Count > 0)
        {
            throw new NotImplementedException();
        }
    }

    /// <summary>How many statuses are kept, pending and ended.</summary>
    internal int Size() => _statuses.Count;
}
