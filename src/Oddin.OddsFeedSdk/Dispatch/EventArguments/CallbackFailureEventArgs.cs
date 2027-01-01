using Oddin.OddsFeedSdk.Sessions.Abstractions;

namespace Oddin.OddsFeedSdk.Dispatch.EventArguments;

/// <summary>
///     A callback of the client's threw, or a step of the SDK's own handling of a message failed. Either way the
///     SDK went on: a message it was handling was acknowledged, and the next one is handled as usual. New in 2.0.
/// </summary>
public sealed class CallbackFailureEventArgs : EventArgs
{
    internal CallbackFailureEventArgs(
        string callback,
        bool isClientCode,
        Exception exception,
        IOddsFeedSession? session,
        DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(callback);
        ArgumentNullException.ThrowIfNull(exception);
        Callback = callback;
        IsClientCode = isClientCode;
        Exception = exception;
        Session = session;
        At = at;
    }

    /// <summary>
    ///     The callback that threw, such as <c>OnOddsChange</c>, or the step of the SDK that failed, such as
    ///     <c>build</c>.
    /// </summary>
    public string Callback { get; }

    /// <summary>Whether the client's own code threw; false when the SDK failed.</summary>
    public bool IsClientCode { get; }

    /// <summary>What was thrown.</summary>
    public Exception Exception { get; }

    /// <summary>The session whose message it was; null for a callback of the feed as a whole.</summary>
    public IOddsFeedSession? Session { get; }

    /// <summary>When it was caught, by the SDK's clock.</summary>
    public DateTimeOffset At { get; }
}
