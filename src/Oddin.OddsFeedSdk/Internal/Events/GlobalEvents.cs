using Oddin.OddsFeedSdk.Dispatch.EventArguments;

namespace Oddin.OddsFeedSdk.Internal.Events;

/// <summary>
/// The events of the feed as a whole, which the later feed forwards to and the events dispatcher
/// raises. The owner sets <see cref="Sender"/> before the dispatcher starts, so every subscriber
/// gets it as the sender.
/// </summary>
internal sealed class GlobalEvents
{
    /// <summary>The sender every event is raised with; set by the owner before the start.</summary>
    internal object? Sender { get; set; }

    // Disconnected and ConnectionException are not raised here: the feed's own close raises or decides them.

    internal event EventHandler<ProducerStatusChangeEventArgs>? ProducerDown;

    internal event EventHandler<ProducerStatusChangeEventArgs>? ProducerUp;

    internal event EventHandler<ProducerCauseChangeEventArgs>? ProducerCauseChanged;

    internal event EventHandler<EventRecoveryCompletedEventArgs>? EventRecoveryCompleted;

    internal event EventHandler<FeedCloseEventArgs>? Closed;

    internal event EventHandler<ReconnectingEndedEventArgs>? ReconnectingEnded;

    internal event EventHandler<CallbackFailureEventArgs>? CallbackFailed;

    internal EventHandler<ProducerStatusChangeEventArgs>? ProducerDownSubscribers => ProducerDown;

    internal EventHandler<ProducerStatusChangeEventArgs>? ProducerUpSubscribers => ProducerUp;

    internal EventHandler<ProducerCauseChangeEventArgs>? ProducerCauseChangedSubscribers => ProducerCauseChanged;

    internal EventHandler<EventRecoveryCompletedEventArgs>? EventRecoveryCompletedSubscribers => EventRecoveryCompleted;

    internal EventHandler<FeedCloseEventArgs>? ClosedSubscribers => Closed;

    internal EventHandler<ReconnectingEndedEventArgs>? ReconnectingEndedSubscribers => ReconnectingEnded;

    internal EventHandler<CallbackFailureEventArgs>? CallbackFailedSubscribers => CallbackFailed;
}
