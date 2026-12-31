namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>
/// Sends the recovery requests to the REST API. The actor starts each call on a worker, never on
/// its own thread, and waits for none of them: the answer comes back as a fact, and the outcome of
/// a check of the credentials only as <see cref="LastSuccessAt"/>.
/// </summary>
/// <remarks>
/// An implementation must honour the cancellation token: a cancelled call ends, and gives back the
/// permit it holds, so calls that ignore their cancellation cannot hold up every later recovery.
/// Each call must also have a deadline of its own, so a request that never answers cannot hold a
/// permit for ever. Once the API answered with a status, the call returns the outcome of that
/// status - <see cref="RequestOutcome.RateLimited"/> with its time, or
/// <see cref="RequestOutcome.CredentialsRejected"/> - also when it is cancelled, or the body fails,
/// after that.
/// </remarks>
internal interface IRecoveryRequests
{
    /// <summary>
    /// When the API last answered any call of the feed with success, on the monotonic clock in
    /// milliseconds; 0 for never. A success is a 2xx answer, read whole when the call needs its
    /// body, that tells no failure. Its time and the time of a refusal are both taken as the client
    /// sees the end of the attempt, so that they can be compared. The actor's thread reads it while
    /// a worker writes it, so an implementation must make it safe for that, and never let it go back.
    /// </summary>
    long LastSuccessAt { get; }

    /// <summary>
    /// Sends one request. The outcome is the API's answer; a failure, or a call that ends without
    /// an answer, is <see cref="RequestOutcome.Failed"/>.
    /// </summary>
    Task<RequestOutcome> SendAsync(IOutbox.Call call, CancellationToken cancellation);

    /// <summary>
    /// One who-am-I call, never from a cache. Its only result is <see cref="LastSuccessAt"/>. The
    /// rules of the remarks hold for it too: it honours the token and has a deadline of its own.
    /// </summary>
    Task CheckCredentialsAsync(CancellationToken cancellation);
}
