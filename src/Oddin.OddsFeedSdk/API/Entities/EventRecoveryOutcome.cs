namespace Oddin.OddsFeedSdk.API.Entities;

/// <summary>What became of an event recovery the client asked for.</summary>
public enum EventRecoveryOutcome
{
    /// <summary>
    /// The API took the request, or a session's snapshot complete came before its answer; the result has the
    /// request id.
    /// </summary>
    Accepted = 0,

    /// <summary>The SDK made no request.</summary>
    Refused = 1,

    /// <summary>The request was made and is not known to be accepted.</summary>
    Failed = 2,

    /// <summary>
    /// The caller's own wait ended; an ask that had to wait may have become a request, and then it goes on.
    /// </summary>
    TimedOut = 3
}
