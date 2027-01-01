namespace Oddin.OddsFeedSdk.Dispatch.EventArguments;

/// <summary>An exception the broker client reported from one of its callbacks.</summary>
public class ConnectionExceptionEventArgs : EventArgs
{
    /// <summary>Creates the arguments of the exception.</summary>
    /// <param name="exception">What was thrown.</param>
    /// <param name="detail">What the broker client said about it.</param>
    public ConnectionExceptionEventArgs(Exception exception, IDictionary<string, object> detail)
    {
        Exception = exception;
        Detail = detail;
    }

    /// <summary>What was thrown.</summary>
    public Exception Exception { get; }

    /// <summary>What the broker client said about it.</summary>
    public IDictionary<string, object> Detail { get; }
}
