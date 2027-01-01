namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>What the machine answers a caller that asked for one event's messages again.</summary>
internal abstract record EventRecoveryReply
{
    private EventRecoveryReply()
    {
    }

    /// <summary>The API took the request; the HTTP status of its answer when it answered.</summary>
    internal sealed record Accepted(long RequestId, int? HttpStatus) : EventRecoveryReply;

    /// <summary>No request was made.</summary>
    internal sealed record Refused(string Reason) : EventRecoveryReply;

    /// <summary>The request was handed to the REST client and is not known to be accepted.</summary>
    internal sealed record Failed(string Reason, int? HttpStatus) : EventRecoveryReply;
}
