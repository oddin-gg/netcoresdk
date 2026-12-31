using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Internal.Logging;
using RabbitMQ.Client.Events;

namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>
/// The client library's reports of what failed in its callbacks, logged with the access token taken out.
/// Nothing is closed: reconnecting and reopening channels is the transport's. A failure of a callback
/// repeats per message, so the first is an error and then one in a thousand, with its stack, and the rest
/// are debug.
/// </summary>
internal sealed class BrokerCallbackHandler
{
    private readonly TokenMask _mask;
    private readonly BrokerCallbackLog _log;
    private readonly Throttle _failures = new();

    internal BrokerCallbackHandler(ILogger logger, TokenMask mask)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _mask = mask ?? throw new ArgumentNullException(nameof(mask));
        _log = new BrokerCallbackLog(logger);
    }

    internal Task OnCallbackExceptionAsync(object? sender, CallbackExceptionEventArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        Log(What(args), args.Exception);
        return Task.CompletedTask;
    }

    internal void Log(string what, Exception? exception)
    {
        string maskedWhat = _mask.Text(what);
        Exception? maskedException = _mask.Exception(exception);
        long count = _failures.Count();
        if (Throttle.Due(count))
            _log.Error(maskedWhat, maskedException);
        else
            _log.Debug(maskedWhat, maskedException);
    }

    private static string What(CallbackExceptionEventArgs args)
    {
        string? context = null;
        string? consumer = null;
        if (args.Detail.TryGetValue("context", out object? contextValue))
            context = contextValue?.ToString();
        if (args.Detail.TryGetValue("consumer", out object? consumerValue))
            consumer = consumerValue?.ToString();
        string what = context ?? "callback";
        return consumer is null ? what : what + " for " + consumer;
    }
}

/// <summary>The callback failure log lines, with the token masked by the caller.</summary>
internal sealed partial class BrokerCallbackLog
{
    private readonly ILogger _logger;

    internal BrokerCallbackLog(ILogger logger) => _logger = logger;

    [LoggerMessage(EventId = 1, Level = LogLevel.Error, Message = "A callback of the broker client threw: {What}")]
    internal partial void Error(string what, Exception? exception);

    [LoggerMessage(EventId = 2, Level = LogLevel.Debug, Message = "A callback of the broker client threw: {What}")]
    internal partial void Debug(string what, Exception? exception);
}
