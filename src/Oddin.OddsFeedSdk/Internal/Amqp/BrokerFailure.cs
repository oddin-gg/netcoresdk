using System.Net.Sockets;
using System.Text.RegularExpressions;
using Oddin.OddsFeedSdk.Internal.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>What kind of failure a failed connection or a lost one is, which decides what reconnecting does.</summary>
internal enum Failure
{
    /// <summary>Anything else: the network, a restart, a lost heartbeat; retried with backoff.</summary>
    Network,

    /// <summary>
    /// The broker refused the login or the virtual host. Permanent once refusals, three at least, have gone on
    /// for a minute with no connection in between; until then it can be the broker's auth backend being deployed,
    /// or a virtual host being written.
    /// </summary>
    Refused,

    /// <summary>The broker is at a limit of connections or queues: transient, retried with a long pause.</summary>
    Resources
}

/// <summary>What kind of failure a failed or lost connection or channel is, and its text without the token.</summary>
internal sealed record BrokerFailure(Failure Kind, int ReplyCode, string Reason, Exception? Exception);

/// <summary>What every method of the broker port throws; its message, inner exception and text hold no token.</summary>
internal sealed class BrokerException : Exception
{
    internal BrokerException(BrokerFailure failure, bool timedOut, bool connectionLost)
        : base(failure?.Reason ?? string.Empty, failure?.Exception)
    {
        Failure = failure ?? throw new ArgumentNullException(nameof(failure));
        TimedOut = timedOut;
        ConnectionLost = connectionLost;
    }

    internal BrokerFailure Failure { get; }

    /// <summary>Whether the step ran out of time, by the library's clock or the SDK's step limit.</summary>
    internal bool TimedOut { get; }

    /// <summary>Whether the connection is gone, or only the channel's step failed.</summary>
    internal bool ConnectionLost { get; }
}

/// <summary>What each failure counts as when reconnecting, and its text without the access token.</summary>
internal static class Failures
{
    private static readonly Regex Quoted = new("'[^']*'", RegexOptions.CultureInvariant);

    /// <summary>
    /// The kind of <paramref name="failure"/>, from its cause chain. The client's "possible authentication
    /// failure" is any close during the login, a broker shutting down included, so only the broker's own
    /// reply decides: a limit is resources; 403 or 530 otherwise a refusal.
    /// </summary>
    internal static Failure Of(Exception? failure)
    {
        foreach (Exception cause in Causes(failure))
        {
            if (cause is AuthenticationFailureException)
                return Failure.Refused;
            if (cause is OperationInterruptedException operation &&
                operation.ShutdownReason is { Initiator: ShutdownInitiator.Peer } reason)
            {
                Failure kind = KindOf(reason.ReplyCode, reason.ReplyText);
                if (kind != Failure.Network)
                    return kind;
            }
        }

        return Failure.Network;
    }

    /// <summary>
    /// A line for the events and exceptions: the broker's reason when it gave one, with the access token
    /// taken out - the broker quotes the user, and the user is the token.
    /// </summary>
    internal static string Describe(Exception? failure, TokenMask? mask)
    {
        if (failure is null)
            return Text(mask, "null");
        foreach (Exception cause in Causes(failure))
        {
            if (cause is OperationInterruptedException operation &&
                operation.ShutdownReason is { Initiator: ShutdownInitiator.Peer } reason)
            {
                return Text(mask, reason.ReplyCode + " " + reason.ReplyText);
            }

            if (cause.Message is not null && !HasInner(cause))
                return Text(mask, cause.Message);
        }

        return Text(mask, SafeToString(failure));
    }

    /// <summary>
    /// Whether <paramref name="failure"/> is a timeout of the library or the network rather than a refusal:
    /// a <see cref="TimeoutException"/>, or the library's own <see cref="OperationCanceledException"/> when
    /// the caller did not cancel, or the library's <see cref="IOException"/> when the connection start never
    /// arrived and the exception has no inner cause, or a socket that timed out.
    /// </summary>
    internal static bool IsTimeout(Exception? failure, CancellationToken callerToken)
    {
        foreach (Exception cause in Causes(failure))
        {
            if (cause is TimeoutException)
                return true;
            if (cause is SocketException { SocketErrorCode: SocketError.TimedOut })
                return true;
            if (cause is OperationCanceledException && !callerToken.IsCancellationRequested)
                return true;
            if (cause is IOException &&
                cause.InnerException is null &&
                cause.Message.Contains("never received", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static BrokerFailure FromException(Exception exception, TokenMask mask)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentNullException.ThrowIfNull(mask);
        return new BrokerFailure(
            Of(exception),
            ReplyCodeOf(exception),
            Describe(exception, mask),
            mask.Exception(exception));
    }

    internal static BrokerFailure FromShutdown(ShutdownEventArgs reason, TokenMask mask)
    {
        ArgumentNullException.ThrowIfNull(reason);
        ArgumentNullException.ThrowIfNull(mask);
        if (reason.Initiator == ShutdownInitiator.Peer)
        {
            var exception = new OperationInterruptedException(reason);
            return new BrokerFailure(
                KindOf(reason.ReplyCode, reason.ReplyText),
                reason.ReplyCode,
                mask.Text(reason.ReplyCode + " " + reason.ReplyText),
                mask.Exception(exception));
        }

        if (reason.Exception is { } cause)
            return FromException(cause, mask);

        var libraryException = new OperationInterruptedException(reason);
        string text = string.IsNullOrEmpty(reason.ReplyText) ? "the connection was lost" : reason.ReplyText;
        return new BrokerFailure(Failure.Network, 0, mask.Text(text), mask.Exception(libraryException));
    }

    private static Failure KindOf(int code, string? text)
    {
        // what the broker quotes - the user, which is the token, a queue, a virtual host - is left out,
        // so a token with "limit" in it does not read as a limit
        string withoutQuotes = Quoted.Replace(text ?? string.Empty, "''").ToLowerInvariant();
        if (withoutQuotes.Contains("limit", StringComparison.Ordinal))
            return Failure.Resources;
        if (code is 403 or 530)
            return Failure.Refused;
        return Failure.Network;
    }

    private static int ReplyCodeOf(Exception failure)
    {
        foreach (Exception cause in Causes(failure))
        {
            if (cause is OperationInterruptedException operation &&
                operation.ShutdownReason is { Initiator: ShutdownInitiator.Peer } reason)
            {
                return reason.ReplyCode;
            }
        }

        return 0;
    }

    private static IEnumerable<Exception> Causes(Exception? failure)
    {
        if (failure is null)
            yield break;
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<Exception>();
        queue.Enqueue(failure);
        while (queue.Count > 0)
        {
            Exception next = queue.Dequeue();
            if (!seen.Add(next))
                continue;
            yield return next;
            if (next is AggregateException aggregate)
            {
                foreach (Exception inner in aggregate.InnerExceptions)
                    queue.Enqueue(inner);
            }
            else if (next.InnerException is { } inner)
            {
                queue.Enqueue(inner);
            }
        }
    }

    private static bool HasInner(Exception exception) =>
        exception is AggregateException aggregate
            ? aggregate.InnerExceptions.Count > 0
            : exception.InnerException is not null;

    private static string Text(TokenMask? mask, string text) => mask is null ? text : mask.Text(text);

    private static string SafeToString(Exception exception)
    {
        try
        {
            return exception.ToString() ?? exception.GetType().FullName ?? exception.GetType().Name;
        }
        catch (Exception)
        {
            return exception.GetType().FullName ?? exception.GetType().Name;
        }
    }
}
