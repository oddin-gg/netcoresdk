using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Internal.Amqp;

namespace Oddin.OddsFeedSdk.Internal.Composition;

/// <summary>
/// The transport's one connection listener, telling each of the feed's in turn: the recovery actor
/// first, then the events dispatcher. Each listener takes its event in its own thread, so being told
/// first does not mean the actor's state is seen by a client's handler: a handler can still read the
/// producer's former state. One that throws is logged, and the next is told all the same.
/// </summary>
internal sealed class ConnectionTee : IConnectionEvents
{
    private readonly IReadOnlyList<IConnectionEvents> _told;
    private readonly ConnectionTeeLog _log;

    /// <param name="told">The listeners, in the order they are told.</param>
    /// <param name="logger">Where a listener that throws is logged.</param>
    internal ConnectionTee(IReadOnlyList<IConnectionEvents> told, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(told);
        _told = [.. told];
        _log = new ConnectionTeeLog(logger ?? NullLogger.Instance);
    }

    /// <summary>Who it tells, in order.</summary>
    internal IReadOnlyList<IConnectionEvents> Told => _told;

    public void Connecting() => Tell("connecting", listener => listener.Connecting());

    public void Up() => Tell("up", listener => listener.Up());

    public void Down(string reason) => Tell("down", listener => listener.Down(reason));

    public void Recovering(int attempt, TimeSpan wait, string reason)
        => Tell("recovering", listener => listener.Recovering(attempt, wait, reason));

    public void Fatal(string reason, Exception? cause) => Tell("fatal", listener => listener.Fatal(reason, cause));

    private void Tell(string eventName, Action<IConnectionEvents> tell)
    {
        foreach (IConnectionEvents listener in _told)
        {
            try
            {
                tell(listener);
            }
            catch (Exception failure)
            {
                _log.ListenerThrew(eventName, failure);
            }
        }
    }
}

/// <summary>The connection tee's log lines.</summary>
internal sealed partial class ConnectionTeeLog
{
    internal const string Category = "Oddin.OddsFeedSdk.ConnectionTee";

    private readonly ILogger _logger;

    internal ConnectionTeeLog(ILogger logger) => _logger = logger;

    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "The connection listener threw on {EventName}; the others are told")]
    internal partial void ListenerThrew(string eventName, Exception? exception);
}
