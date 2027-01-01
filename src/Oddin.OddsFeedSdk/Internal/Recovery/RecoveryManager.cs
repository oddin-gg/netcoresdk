using System.Globalization;
using System.Net;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using PublicEventRecoveryStatus = Oddin.OddsFeedSdk.API.Entities.EventRecoveryStatus;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>
/// The client's event recovery calls: one ask of the recovery actor, one result, at the latest when the
/// caller's wait ends.
/// </summary>
internal sealed class RecoveryManager : IRecoveryManager, IEventRecoveryManager
{
    /// <summary>The extra time the caller waits past the HTTP client timeout, so the REST call's result comes first.</summary>
    private static readonly TimeSpan WaitMargin = TimeSpan.FromSeconds(1);

    private readonly Func<RecoveryActor?> _actor;
    private readonly TimeSpan _httpClientTimeout;
    private readonly ExceptionHandlingStrategy _strategy;
    private readonly TimeProvider _time;
    private readonly RecoveryManagerLog _log;
    private readonly Throttle _refusals = new();
    private readonly Throttle _failures = new();

    internal RecoveryManager(
        Func<RecoveryActor?> actor,
        TimeSpan httpClientTimeout,
        ExceptionHandlingStrategy strategy,
        TimeProvider time,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(actor);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _actor = actor;
        _httpClientTimeout = httpClientTimeout;
        _strategy = strategy;
        _time = time;
        _log = new RecoveryManagerLog(logger);
    }

    public HttpStatusCode InitiateEventOddsMessagesRecovery(IProducer producer, URN eventId)
        => Recover(producer, eventId, false);

    public HttpStatusCode InitiateEventStatefulMessagesRecovery(IProducer producer, URN eventId)
        => Recover(producer, eventId, true);

    public Task<EventRecoveryResult> RecoverEventOddsMessagesAsync(
        IProducer producer, URN eventId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(producer);
        ArgumentNullException.ThrowIfNull(eventId);
        return RecoverAsync(producer, eventId, false, cancellationToken);
    }

    public Task<EventRecoveryResult> RecoverEventStatefulMessagesAsync(
        IProducer producer, URN eventId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(producer);
        ArgumentNullException.ThrowIfNull(eventId);
        return RecoverAsync(producer, eventId, true, cancellationToken);
    }

    public PublicEventRecoveryStatus? GetEventRecoveryStatus(long requestId)
    {
        RecoveryActor? actor = _actor();
        if (actor == null)
        {
            return null;
        }

        EventRecoveryStatus? status = actor.RecoveryStatus(requestId);
        if (status == null)
        {
            return null;
        }

        return new PublicEventRecoveryStatus(
            status.RequestId,
            (int)status.ProducerId,
            status.EventId,
            ToPublic(status.StateValue),
            status.StartedAt,
            status.EndedAt,
            status.Reason);
    }

    private HttpStatusCode Recover(IProducer producer, URN eventId, bool stateful)
    {
        ArgumentNullException.ThrowIfNull(producer);
        ArgumentNullException.ThrowIfNull(eventId);
#pragma warning disable VSTHRD002 // The old methods block the caller's thread, as in 1.1.39; the wait has its own deadline.
        EventRecoveryResult result =
            RecoverAsync(producer, eventId, stateful, CancellationToken.None).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
        return Translate(producer, eventId, result);
    }

    /// <summary>
    /// The work of all four calls: asks the actor, waits for its reply up to the HTTP client timeout plus one
    /// second, and leaves by cancelling the reply when the wait ends or the token is cancelled.
    /// </summary>
    private async Task<EventRecoveryResult> RecoverAsync(
        IProducer producer, URN eventId, bool stateful, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        RecoveryActor? actor = _actor();
        if (actor == null)
        {
            return Refused("the feed is not open");
        }

        var reply = new TaskCompletionSource<EventRecoveryReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        long waitMillis = WaitMillis(_httpClientTimeout);
        int left = 0;
        using ITimer timer = _time.CreateTimer(
            _ =>
            {
                if (Interlocked.CompareExchange(ref left, 1, 0) == 0)
                {
                    reply.TrySetCanceled();
                }
            },
            null,
            TimeSpan.FromMilliseconds(waitMillis),
            Timeout.InfiniteTimeSpan);
        using CancellationTokenRegistration registration = cancellationToken.Register(
            () =>
            {
                if (Interlocked.CompareExchange(ref left, 2, 0) == 0)
                {
                    reply.TrySetCanceled(cancellationToken);
                }
            });
        cancellationToken.ThrowIfCancellationRequested();

        actor.RecoverEvent(producer.Id, eventId, stateful, reply);

        EventRecoveryReply answer;
        try
        {
            answer = await reply.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (Volatile.Read(ref left) == 2)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            return TimedOut(string.Create(
                CultureInfo.InvariantCulture,
                $"no answer within {waitMillis / 1000} s"));
        }

        return ToResult(answer);
    }

    private HttpStatusCode Translate(IProducer producer, URN eventId, EventRecoveryResult result)
    {
        if (result.HttpStatus is { } status)
        {
            return status;
        }

        switch (result.Outcome)
        {
            case EventRecoveryOutcome.Accepted:
                return HttpStatusCode.Accepted;
            case EventRecoveryOutcome.Refused:
                LogRefused(eventId, producer.Id, result.Reason ?? string.Empty);
                return HttpStatusCode.ServiceUnavailable;
            case EventRecoveryOutcome.Failed:
            case EventRecoveryOutcome.TimedOut:
                if (_strategy == ExceptionHandlingStrategy.THROW)
                {
                    throw new CommunicationException(result.Reason ?? string.Empty);
                }

                LogFailed(eventId, producer.Id, result.Reason ?? string.Empty);
                return HttpStatusCode.InternalServerError;
            default:
                throw new ArgumentOutOfRangeException(nameof(result), result.Outcome, "unknown event recovery outcome");
        }
    }

    private void LogRefused(URN eventId, int producerId, string reason)
    {
        long count = _refusals.Count();
        if (Throttle.Due(count))
        {
            _log.RefusedWarn(eventId, producerId, reason, count);
        }
        else
        {
            _log.RefusedDebug(eventId, producerId, reason);
        }
    }

    private void LogFailed(URN eventId, int producerId, string reason)
    {
        long count = _failures.Count();
        if (Throttle.Due(count))
        {
            _log.FailedWarn(eventId, producerId, reason, count);
        }
        else
        {
            _log.FailedDebug(eventId, producerId, reason);
        }
    }

    private static long WaitMillis(TimeSpan httpClientTimeout)
    {
        long ticks = httpClientTimeout.Ticks;
        long maxTicks = (long)int.MaxValue * TimeSpan.TicksPerMillisecond;
        if (ticks >= maxTicks - WaitMargin.Ticks)
        {
            return int.MaxValue;
        }

        long withMargin = ticks + WaitMargin.Ticks;
        return withMargin <= 0 ? 0 : withMargin / TimeSpan.TicksPerMillisecond;
    }

    private static EventRecoveryResult ToResult(EventRecoveryReply reply) => reply switch
    {
        EventRecoveryReply.Accepted accepted => new EventRecoveryResult(
            EventRecoveryOutcome.Accepted,
            accepted.RequestId,
            accepted.HttpStatus is { } status ? (HttpStatusCode)status : null,
            null),
        EventRecoveryReply.Refused refused => Refused(refused.Reason),
        EventRecoveryReply.Failed failed => new EventRecoveryResult(
            EventRecoveryOutcome.Failed,
            null,
            failed.HttpStatus is { } status ? (HttpStatusCode)status : null,
            failed.Reason),
        _ => throw new InvalidOperationException("unknown event recovery reply")
    };

    private static EventRecoveryResult Refused(string reason)
        => new(EventRecoveryOutcome.Refused, null, null, reason);

    private static EventRecoveryResult TimedOut(string reason)
        => new(EventRecoveryOutcome.TimedOut, null, null, reason);

    private static EventRecoveryState ToPublic(EventRecoveryStatus.State state) => state switch
    {
        EventRecoveryStatus.State.Pending => EventRecoveryState.Pending,
        EventRecoveryStatus.State.Completed => EventRecoveryState.Completed,
        EventRecoveryStatus.State.Failed => EventRecoveryState.Failed,
        EventRecoveryStatus.State.TimedOut => EventRecoveryState.TimedOut,
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "unknown event recovery state")
    };
}
