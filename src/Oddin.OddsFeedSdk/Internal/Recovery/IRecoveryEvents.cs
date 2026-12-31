using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>
/// Where the recovery actor reports what the client hears about. Every method runs on the actor's
/// thread, so an implementation hands the event over and returns; it must not block or throw.
/// </summary>
internal interface IRecoveryEvents
{
    /// <summary>Reports nothing.</summary>
    static readonly IRecoveryEvents None = new NoneEvents();

    /// <summary>The producer went down or came back, or is down for another public reason than before.</summary>
    void ProducerStatus(ProducerStatusChange change)
    {
    }

    /// <summary>Every change of the producer's status, down or up or its cause.</summary>
    void ProducerCause(ProducerStatusChange change)
    {
    }

    /// <summary>Every session that receives the producer has seen the snapshot complete of an event recovery.</summary>
    void EventRecoveryCompleted(long producerId, URN eventId, long requestId)
    {
    }

    /// <summary>How many completions of event recoveries were told and not delivered to the client yet.</summary>
    int UndeliveredCompletions() => 0;

    /// <summary>The safety net replaced a session's channel.</summary>
    void SafetyNetReset(int session, long producerId, long ageMillis)
    {
    }

    /// <summary>The safety net asked for recoveries and did not reset.</summary>
    void SafetyNetRequestFailed(int session, long producerId, string reason)
    {
    }

    /// <summary>
    /// A session has fallen behind and no reset helps - they are spent, or its messages reach back beyond a
    /// producer's recovery window - or it has caught up again.
    /// </summary>
    void Lagging(int session, bool lagging)
    {
    }

    private sealed class NoneEvents : IRecoveryEvents
    {
    }
}
