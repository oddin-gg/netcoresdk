using Microsoft.Extensions.Logging;

namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>The transport's log lines, with the token masked by the caller.</summary>
internal sealed partial class BrokerTransportLog
{
    private readonly ILogger _logger;

    internal BrokerTransportLog(ILogger logger) => _logger = logger;

    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "A listener threw on {EventName}; the transport goes on")]
    internal partial void ListenerThrew(string eventName, Exception? exception);

    [LoggerMessage(EventId = 2, Level = LogLevel.Error, Message = "The transport's loop failed; the transport is closed")]
    internal partial void LoopFailed(Exception? exception);

    [LoggerMessage(EventId = 3, Level = LogLevel.Warning, Message = "{Which} could not be opened again on the live connection, and is tried again: {Why}")]
    internal partial void ReopenFailedWarning(string which, string why);

    [LoggerMessage(EventId = 4, Level = LogLevel.Debug, Message = "{Which} could not be opened again on the live connection, and is tried again: {Why}")]
    internal partial void ReopenFailedDebug(string which, string why);

    [LoggerMessage(EventId = 5, Level = LogLevel.Warning, Message = "While reconnecting, a connection did not end within its limit: {NotEnded}")]
    internal partial void ConnectionDidNotEndWhileReconnecting(string notEnded);
}
