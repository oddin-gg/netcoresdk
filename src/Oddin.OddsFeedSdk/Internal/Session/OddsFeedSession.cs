using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Abstractions;
using Oddin.OddsFeedSdk.AMQP.EventArguments;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Dispatch;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.Sessions.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Session;

/// <summary>
///     A feed's session: the object its builder hands out, with the session's events. It has no behaviour of its
///     own yet; the session dispatcher raises the events.
/// </summary>
internal sealed class OddsFeedSession : DispatcherBase, IOddsFeedSession
{
    private readonly SessionLog _log;
    private readonly Throttle _handlerFailures = new();

    internal OddsFeedSession(int id, MessageInterest interest, IOddsFeed feed, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(interest);
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(logger);
        Id = id;
        Interest = interest;
        Feed = feed;
        Name = interest.Name;
        _log = new SessionLog(logger);
    }

    /// <summary>The feed's own number for the session, from 1 in the order the sessions were built.</summary>
    internal int Id { get; }

    /// <summary>What the session takes.</summary>
    internal MessageInterest Interest { get; }

    /// <inheritdoc />
    public IOddsFeed Feed { get; }

    /// <inheritdoc />
    public string Name { get; }

    // The session dispatcher raises the events; this part only declares them.
#pragma warning disable CS0067
    /// <inheritdoc />
    public event EventHandler<RawMessageEventArgs>? OnRawFeedMessageReceived;

    /// <inheritdoc />
    public event EventHandler<UnparsableMessageEventArgs>? OnUnparsableMessageReceived;

    /// <inheritdoc />
    public event EventHandler<OddsChangeEventArgs<ISportEvent>>? OnOddsChange;

    /// <inheritdoc />
    public event EventHandler<BetStopEventArgs<ISportEvent>>? OnBetStop;

    /// <inheritdoc />
    public event EventHandler<BetSettlementEventArgs<ISportEvent>>? OnBetSettlement;

    /// <inheritdoc />
    public event EventHandler<RollbackBetSettlementEventArgs<ISportEvent>>? OnRollbackBetSettlement;

    /// <inheritdoc />
    public event EventHandler<RollbackBetCancelEventArgs<ISportEvent>>? OnRollbackBetCancel;

    /// <inheritdoc />
    public event EventHandler<BetCancelEventArgs<ISportEvent>>? OnBetCancel;

    /// <inheritdoc />
    public event EventHandler<FixtureChangeEventArgs<ISportEvent>>? OnFixtureChange;
#pragma warning restore CS0067

    /// <inheritdoc />
    public override string ToString() => $"session {Id} ({Interest.Name})";

    /// <inheritdoc />
    private protected override void HandlerFailed(string eventHandlerName, Exception exception)
    {
        long count = _handlerFailures.Count();
        if (Throttle.Due(count))
        {
            _log.HandlerFailed(eventHandlerName, Id, count, exception);
        }
        else
        {
            _log.HandlerFailedDebug(eventHandlerName, Id, exception);
        }
    }
}
