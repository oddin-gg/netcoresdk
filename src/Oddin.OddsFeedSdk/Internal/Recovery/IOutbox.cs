using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>
/// The work the state machine posts out: recovery requests for a REST worker and channel resets for
/// the transport. Called on the actor's thread, so an implementation hands the work over and returns.
/// </summary>
internal interface IOutbox
{
    /// <summary>
    /// When the API last answered a call of the feed with success, on the monotonic clock in
    /// milliseconds; 0 for never. See <see cref="IRecoveryRequests.LastSuccessAt"/>.
    /// </summary>
    long LastSuccessAt { get; }

    /// <summary>
    /// Hands the call to a worker, whose answer comes back as a fact. False once the actor is closed, while it
    /// finishes what is queued: the call is dropped, and no answer comes.
    /// </summary>
    bool Request(Call call);

    /// <summary>
    /// Asks for one who-am-I call on a worker, at most one at a time. Nothing comes back to the
    /// machine: the call's only result is <see cref="LastSuccessAt"/>.
    /// </summary>
    void CheckCredentials();

    /// <summary>
    /// The machine no longer tracks this request, so its call ends without sending again. Does
    /// nothing for a call that ended, or for an id it never sent.
    /// </summary>
    void Cancel(long requestId);

    /// <summary>Replaces the session's channel; what its queue holds is dropped.</summary>
    void Reset(int session, long number);

    /// <summary>Completes a caller's reply elsewhere, so its continuations do not run on the actor's thread.</summary>
    void Reply(TaskCompletionSource<EventRecoveryReply> reply, EventRecoveryReply answer);

    /// <summary>One recovery request.</summary>
    internal abstract record Call
    {
        private Call()
        {
        }

        public abstract long ProducerId { get; init; }

        public abstract string Producer { get; init; }

        public abstract long RequestId { get; init; }

        /// <summary>Everything since <see cref="After"/>, or a full snapshot when it is null.</summary>
        internal sealed record Snapshot(long ProducerId, string Producer, long RequestId, DateTimeOffset? After) : Call;

        /// <summary>One event's odds, or with <see cref="Stateful"/> its stateful messages.</summary>
        internal sealed record Event(
            long ProducerId, string Producer, long RequestId, URN EventId, bool Stateful) : Call;
    }
}
