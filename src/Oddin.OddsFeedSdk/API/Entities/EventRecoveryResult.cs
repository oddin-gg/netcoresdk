using System.Net;

namespace Oddin.OddsFeedSdk.API.Entities;

/// <summary>What one call for an event recovery returned.</summary>
public sealed record EventRecoveryResult
{
    internal EventRecoveryResult(
        EventRecoveryOutcome outcome,
        long? requestId,
        HttpStatusCode? httpStatus,
        string? reason)
    {
        Outcome = outcome;
        RequestId = requestId;
        HttpStatus = httpStatus;
        Reason = reason;
    }

    /// <summary>What became of the ask.</summary>
    public EventRecoveryOutcome Outcome { get; }

    /// <summary>The request id, only when accepted.</summary>
    public long? RequestId { get; }

    /// <summary>The HTTP status the API answered with, when it answered.</summary>
    public HttpStatusCode? HttpStatus { get; }

    /// <summary>Why it was refused, failed or timed out; null when accepted.</summary>
    public string? Reason { get; }
}
