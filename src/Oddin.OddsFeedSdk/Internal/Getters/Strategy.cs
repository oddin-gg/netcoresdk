using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;

namespace Oddin.OddsFeedSdk.Internal.Getters;

/// <summary>
/// What a getter does when it cannot load what it returns, as the client's
/// <see cref="ExceptionHandlingStrategy"/> says: under <see cref="ExceptionHandlingStrategy.THROW"/> the
/// failure reaches the caller, as the exception 0.0.x threw there, under
/// <see cref="ExceptionHandlingStrategy.CATCH"/> it is logged and the getter returns null. What 0.0.x
/// read from what it held, and so never failed, fails under neither.
/// </summary>
internal sealed partial class Strategy
{
    private readonly ExceptionHandlingStrategy _strategy;
    private readonly ILogger _logger;

    internal Strategy(ExceptionHandlingStrategy strategy, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _strategy = strategy;
        _logger = logger;
    }

    /// <summary>
    /// What <paramref name="read"/> returns; when it fails, under
    /// <see cref="ExceptionHandlingStrategy.THROW"/> an <see cref="ItemNotFoundException"/> with the
    /// API's failure as its cause, the exception 0.0.x threw for a description it could not load, or
    /// another failure as it is; under <see cref="ExceptionHandlingStrategy.CATCH"/> null.
    /// </summary>
    /// <param name="read">what is read</param>
    /// <param name="what">what is read, such as <c>market description</c>, for the log</param>
    /// <param name="of">what is read, for the log</param>
    internal async ValueTask<T?> ReadAsync<T>(Func<ValueTask<T?>> read, string what, object of)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(read);
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception failed) when (Decides(failed))
        {
            Exception failure = failed is CommunicationException api
                ? new ItemNotFoundException(
                    of.ToString(),
                    Text(what, of) + " could not be loaded: " + api.Message,
                    api)
                : failed;
            return NotRead<T>(failure, what, of);
        }
    }

    /// <summary>
    /// The same for a read 0.0.x let fail with the API's own exception, the void reasons: under
    /// <see cref="ExceptionHandlingStrategy.THROW"/> its failure is thrown as it is.
    /// </summary>
    internal async ValueTask<T?> CallAsync<T>(Func<ValueTask<T?>> call, string what, object of)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(call);
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (Exception failed) when (Decides(failed))
        {
            return NotRead<T>(failed, what, of);
        }
    }

    /// <summary>
    /// What <paramref name="read"/> returns, null when it fails, under either strategy: for a getter
    /// that 0.0.x answered from what it held, which never failed and was null when it held nothing.
    /// </summary>
    internal async ValueTask<T?> QuietlyAsync<T>(Func<ValueTask<T?>> read, string what, object of)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(read);
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception failed) when (Decides(failed))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                string text = Text(what, of) + " not read, null returned as in 0.0.x";
                LogNotRead(_logger, text, failed);
            }

            return null;
        }
    }

    /// <summary>
    /// <paramref name="value"/>, which a getter must find: when it is null, an
    /// <see cref="ItemNotFoundException"/> under <see cref="ExceptionHandlingStrategy.THROW"/>, as in
    /// 0.0.x, and null under <see cref="ExceptionHandlingStrategy.CATCH"/>.
    /// </summary>
    /// <param name="value">the value that must be found</param>
    /// <param name="what">what is looked for, for the exception's message</param>
    /// <param name="of">what is looked for, for the exception's message</param>
    /// <param name="in">where it is looked for, for the exception's message</param>
    internal T? Found<T>(T? value, string what, object of, object @in)
        where T : class
    {
        if (value is null && _strategy == ExceptionHandlingStrategy.THROW)
            throw new ItemNotFoundException(of.ToString(), Text(what, of) + " not found in " + @in);
        return value;
    }

    /// <summary>
    /// Whether the strategy decides what becomes of <paramref name="failed"/>. That the client is
    /// closed, or that the caller cancelled, reaches the caller all three ways under either strategy.
    /// </summary>
    internal static bool Decides(Exception failed) =>
        failed is not ObjectDisposedException and not OperationCanceledException;

    private T? NotRead<T>(Exception failure, string what, object of)
        where T : class
    {
        if (_strategy == ExceptionHandlingStrategy.THROW)
            ExceptionDispatchInfo.Capture(failure).Throw();

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            string text = Text(what, of) + " not read, null returned as the exception handling strategy is CATCH";
            LogNotRead(_logger, text, failure);
        }

        return null;
    }

    private static string Text(string what, object of) =>
        what + " " + Quoted.Short(of.ToString() ?? string.Empty);

    [LoggerMessage(EventId = 1, Level = LogLevel.Debug, Message = "{Text}")]
    private static partial void LogNotRead(ILogger logger, string text, Exception? exception);
}
