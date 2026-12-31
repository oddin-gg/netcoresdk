namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>The outcome of a recovery request, as the REST worker tells it.</summary>
internal abstract record RequestOutcome
{
    private RequestOutcome()
    {
    }

    /// <summary>The API took the request.</summary>
    internal sealed record Accepted(int? HttpStatus) : RequestOutcome;

    /// <summary>The API rejected the request's start as outside its range.</summary>
    internal sealed record StartRejected(int? HttpStatus, string Message) : RequestOutcome;

    /// <summary>
    /// The API refused the credentials at <paramref name="AtMono"/> on the monotonic clock, as the
    /// client saw the answer; no re-issue until a call succeeds.
    /// </summary>
    internal sealed record CredentialsRejected(int? HttpStatus, string Message, long AtMono) : RequestOutcome;

    /// <summary>The API limited the pace; no re-issue before <paramref name="NotBeforeMono"/>.</summary>
    internal sealed record RateLimited(int? HttpStatus, string Message, long NotBeforeMono) : RequestOutcome;

    /// <summary>The request failed transiently.</summary>
    internal sealed record Failed(int? HttpStatus, string Message) : RequestOutcome;
}
