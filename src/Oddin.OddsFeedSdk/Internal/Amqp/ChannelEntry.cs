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

    /// <summary>Times a queued hook or an at-receipt function threw; by <see cref="Interlocked"/>.</summary>
    internal long HandlerFailures;

    /// <summary>Acknowledgements skipped; by <see cref="Interlocked"/>.</summary>
    internal long SkippedAcks;
}
