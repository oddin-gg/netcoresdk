namespace Oddin.OddsFeedSdk.API.Entities;

/// <summary>The states of an event recovery, as the Go SDK has them.</summary>
public enum EventRecoveryState
{
    /// <summary>
    /// Asked for: the API has not answered yet, or not every session that awaits its snapshot has seen it complete.
    /// </summary>
    Pending = 0,

    /// <summary>
    /// Every session that awaits its snapshot has seen it complete, and there was one to see it. Only the sessions
    /// that can receive the event are awaited: one of specified matches only, given other events, is not. That
    /// does not say each session held messages of the event: a session of a priority interest awaits the
    /// snapshot complete, which has no priority, and an odds event recovery replays high-priority messages, a
    /// stateful one low-priority ones, so a session of the other priority takes the marker and none of the
    /// replay. With only a low-priority session open, an odds event recovery can complete with nothing delivered.
    /// </summary>
    Completed = 1,

    /// <summary>
    /// The API did not accept it, its snapshot went with a lost queue, was discarded while the producer was
    /// disabled, no session awaited its snapshot complete (none receives the producer's snapshot completes, or
    /// the last one that did closed first), every session that could receive the event closed, or the feed
    /// closed first. A lost queue fails it also when the session that lost it is of the priority the replay
    /// did not go to. A producer going down for another reason fails none, since the snapshot can still come.
    /// </summary>
    Failed = 2,

    /// <summary>
    /// Nothing of its snapshot came for five minutes after the API accepted it or after the last
    /// of it came - nor anything the snapshot queues behind, as the snapshot of the producer's
    /// recovery in flight, or a message sent before the request - or its snapshot did not
    /// complete within the maximum recovery time. The five minutes do not end one whose snapshot keeps
    /// arriving, or is still queued behind one that does; the maximum recovery time does.
    /// </summary>
    TimedOut = 3
}
