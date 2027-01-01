using Microsoft.Extensions.Logging;

namespace Oddin.OddsFeedSdk.Internal.Session;

/// <summary>The session's log lines.</summary>
internal sealed partial class SessionLog
{
    private readonly ILogger _logger;

    internal SessionLog(ILogger logger) => _logger = logger;

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "A subscriber of {EventHandlerName} on session {Session} threw; the dispatch goes on, {Count} so far")]
    internal partial void HandlerFailed(string eventHandlerName, int session, long count, Exception exception);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "A subscriber of {EventHandlerName} on session {Session} threw; the dispatch goes on")]
    internal partial void HandlerFailedDebug(string eventHandlerName, int session, Exception exception);
}
