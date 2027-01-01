namespace Oddin.OddsFeedSdk.Dispatch.EventArguments;

/// <summary>
///     The SDK has stopped reconnecting for good: the feed has to be closed and made again. New in 2.0.
/// </summary>
public sealed class ReconnectingEndedEventArgs : EventArgs
{
    internal ReconnectingEndedEventArgs(string reason, Exception? exception)
    {
        ArgumentNullException.ThrowIfNull(reason);
        Reason = reason;
        Exception = exception;
    }

    /// <summary>Why reconnecting ended.</summary>
    public string Reason { get; }

    /// <summary>The failure that ended it, if any.</summary>
    public Exception? Exception { get; }
}
