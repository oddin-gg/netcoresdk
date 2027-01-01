using System.Diagnostics.CodeAnalysis;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Dispatch.EventArguments;

/// <summary>The arguments of an event recovery's completion.</summary>
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix",
    Justification = "The public name from 1.1.39; it is not an EventArgs.")]
public class EventRecoveryCompletedEventArgs
{
    private readonly URN _eventId;
    private readonly long _requestId;

    internal EventRecoveryCompletedEventArgs(long requestId, URN eventId)
    {
        ArgumentNullException.ThrowIfNull(eventId);

        _requestId = requestId;
        _eventId = eventId;
    }

    /// <summary>The request id of the recovery.</summary>
    public long GetRequestId() => _requestId;

    /// <summary>The event whose recovery completed.</summary>
    public URN GetEventId() => _eventId;
}
