namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>
/// Sends the recovery requests to the REST API. The actor starts each call on a worker, never on
/// its own thread, and waits for none of them: the answer comes back as a fact.
/// </summary>
/// <remarks>
/// An implementation must honour the cancellation token: a cancelled call ends, and gives back the
/// permit it holds, so calls that ignore their cancellation cannot hold up every later recovery.
/// Each call must also have a deadline of its own, so a request that never answers cannot hold a
/// permit for ever.
/// </remarks>
internal interface IRecoveryRequests
{
    /// <summary>
    /// Sends one request. The outcome is the API's answer; a failure, or a call that ends without
    /// an answer, is <see cref="RequestOutcome.Failed"/>.
    /// </summary>
    Task<RequestOutcome> SendAsync(IOutbox.Call call, CancellationToken cancellation);
}
