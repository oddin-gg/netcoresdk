namespace Oddin.OddsFeedSdk.Dispatch;

/// <summary>
///     Raises the events of a dispatcher: each subscriber of a handler is called on its own, in the order it
///     subscribed, and one that throws does not stop the next.
/// </summary>
public abstract class DispatcherBase
{
    /// <summary>
    ///     Calls each subscriber of <paramref name="handler" /> on its own, in its order. What one throws does not
    ///     stop the next and never leaves this method; it goes to <see cref="HandlerFailed" />.
    /// </summary>
    /// <typeparam name="TEventArgs">The type of the event's arguments.</typeparam>
    /// <param name="handler">The event handler whose subscribers to call; null when the event has none.</param>
    /// <param name="eventArgs">The arguments of the event.</param>
    /// <param name="eventHandlerName">The name of the event, for the failure report.</param>
    public void Dispatch<TEventArgs>(EventHandler<TEventArgs>? handler, TEventArgs eventArgs, string eventHandlerName)
    {
        foreach (EventHandler<TEventArgs> subscriber in Delegate.EnumerateInvocationList(handler))
        {
            try
            {
                subscriber(this, eventArgs);
            }
            catch (Exception exception)
            {
                HandlerFailed(eventHandlerName, exception);
            }
        }
    }

    /// <summary>
    ///     Called when a subscriber of an event threw. It does nothing here: a class a client derives has no
    ///     logger of a feed, so it cannot log the failure.
    /// </summary>
    /// <param name="eventHandlerName">The name of the event.</param>
    /// <param name="exception">What the subscriber threw.</param>
    private protected virtual void HandlerFailed(string eventHandlerName, Exception exception)
    {
    }
}
