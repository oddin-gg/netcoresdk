namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>One channel the transport opens: the SDK's alive channel or a session's.</summary>
internal sealed class ChannelEntry
{
    internal ChannelEntry(
        IReadOnlyList<string> bindings,
        SessionQueue queue,
        bool isSession,
        ISessionChannelEvents? events,
        Action<string>? queued,
        Func<long>? atReceipt)
    {
        Bindings = bindings;
        Queue = queue;
        IsSession = isSession;
        Events = events;
        Queued = queued;
        AtReceipt = atReceipt;
    }

    internal IReadOnlyList<string> Bindings { get; }

    internal SessionQueue Queue { get; }

    internal bool IsSession { get; }

    internal ISessionChannelEvents? Events { get; }

    internal Action<string>? Queued { get; }

    internal Func<long>? AtReceipt { get; }

    /// <summary>The queue's lock, which also guards the fields below.</summary>
    internal object Gate => Queue.Gate;

    internal long Epoch;

    internal BrokerLink? Current;

    internal readonly List<BrokerLink> Retired = [];

    internal bool LossTold;

    internal bool ClosedForGood;

    internal bool OpenWanted;

    internal string? OrphanQueue;

    /// <summary>A reset moved the epoch and no link has used it yet: the next open keeps it.</summary>
    internal bool EpochMovedByReset;

    /// <summary>Whether a link was made for the current epoch.</summary>
    internal bool EpochUsed;

    /// <summary>When the next open is due, by the feed clock's monotonic millis; 0 means at once.</summary>
    internal long DueAtMono;

    /// <summary>Reopens that failed in a row: the next pause grows with it.</summary>
    internal long FailedReopens;

    /// <summary>Reopens that failed since the channel was built: the streak starts again, this never does.</summary>
    internal long Refusals;

    /// <summary>The refusal streak as it stands; 0 for none.</summary>
    internal long StreakCount;

    internal long StreakSinceMono;

    internal string? StreakLast;

    /// <summary>The connection the streak happened on, or null.</summary>
    internal ConnectionState? StreakOn;

    /// <summary>Times a queued hook or an at-receipt function threw; by <see cref="Interlocked"/>.</summary>
    internal long HandlerFailures;

    /// <summary>Acknowledgements skipped; by <see cref="Interlocked"/>.</summary>
    internal long SkippedAcks;
}
