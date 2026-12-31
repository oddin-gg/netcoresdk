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
}
