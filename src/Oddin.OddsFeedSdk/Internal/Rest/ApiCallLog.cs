using Microsoft.Extensions.Logging;

namespace Oddin.OddsFeedSdk.Internal.Rest;

/// <summary>The API call log: one line per attempt, with the Java SDK's text.</summary>
internal sealed partial class ApiCallLog
{
    /// <summary>The name of the API call log, documented for clients: never change it.</summary>
    internal const string Category = "Oddin.OddsFeedSdk.ApiCalls";

    private readonly ILogger _logger;

    internal ApiCallLog(ILogger logger) => _logger = logger;

    /// <summary>Logs one attempt; <paramref name="why"/> it failed is empty for a success.</summary>
    internal void Call(string method, string uri, int status, long millis, int attempt, string why)
    {
        if (why.Length == 0)
            Done(method, uri, status, millis, attempt);
        else
            Failed(method, uri, status, millis, attempt, why);
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "API call {Method} {Uri}: {Status} in {Millis} ms, attempt {Attempt}")]
    private partial void Done(string method, string uri, int status, long millis, int attempt);

    [LoggerMessage(EventId = 2, Level = LogLevel.Information, Message = "API call {Method} {Uri}: {Status} in {Millis} ms, attempt {Attempt}, failed: {Failure}")]
    private partial void Failed(string method, string uri, int status, long millis, int attempt, string failure);
}
