using Microsoft.Extensions.Logging;

namespace Oddin.OddsFeedSdk.Internal.Rest;

/// <summary>The REST client's log lines.</summary>
internal sealed partial class RestLog
{
    /// <summary>The category of the REST client's log lines.</summary>
    internal const string Category = "Oddin.OddsFeedSdk.Rest";

    private readonly ILogger _logger;

    internal RestLog(ILogger logger) => _logger = logger;

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "The API answered 429 with Retry-After {Value}, which is over 7 days; it is ignored")]
    internal partial void RetryAfterIgnored(string value);

    [LoggerMessage(EventId = 2, Level = LogLevel.Warning, Message = "The API results queue is full; {Dropped} dropped so far")]
    internal partial void ResultsDropped(long dropped);

    [LoggerMessage(EventId = 3, Level = LogLevel.Error, Message = "An observer of the API results threw")]
    internal partial void ObserverThrew(Exception exception);
}
