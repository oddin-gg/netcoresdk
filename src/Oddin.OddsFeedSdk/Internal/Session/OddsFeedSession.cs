using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Abstractions;
using Oddin.OddsFeedSdk.AMQP.EventArguments;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Dispatch;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.Sessions.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Session;

/// <summary>
///     A feed's session: the object its builder hands out, with the session's events. The session dispatcher raises the
///     events through the internal methods; a session without one logs a failed subscriber itself.
/// </summary>
[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The interrupt probe is never disposed: a callback still running may use it, and a session lives as long as its feed.")]
internal sealed class OddsFeedSession : DispatcherBase, IOddsFeedSession
{
    private readonly SessionLog _log;
    private readonly Throttle _handlerFailures = new();
    private readonly ManualResetEvent _interruptProbe = new(true);
    private Action<string, Exception>? _handlerFailureSink;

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

    /// <summary>Whether anything listens to the raw event, so its arguments are built only then.</summary>
    internal bool HasRawFeedMessageReceivedSubscribers => OnRawFeedMessageReceived is not null;

    /// <summary>Whether anything listens to the unparsable event, so its arguments are built only then.</summary>
    internal bool HasUnparsableMessageReceivedSubscribers => OnUnparsableMessageReceived is not null;

    /// <summary>Whether anything listens to fixture changes, so one is remembered as delivered only then.</summary>
    internal bool HasFixtureChangeSubscribers => OnFixtureChange is not null;

    /// <summary>
    ///     Where a failed subscriber goes when a dispatcher raises the events: it counts, logs and reports it
    ///     once. Without one the session logs it itself.
    /// </summary>
    internal void SetHandlerFailureSink(Action<string, Exception>? sink) => _handlerFailureSink = sink;

    internal void RaiseRawFeedMessageReceived(RawMessageEventArgs args, Func<bool> stopped)
        => Raise(OnRawFeedMessageReceived, args, nameof(OnRawFeedMessageReceived), stopped);

    internal void RaiseUnparsableMessageReceived(UnparsableMessageEventArgs args, Func<bool> stopped)
        => Raise(OnUnparsableMessageReceived, args, nameof(OnUnparsableMessageReceived), stopped);

    internal void RaiseOddsChange(OddsChangeEventArgs<ISportEvent> args, Func<bool> stopped)
        => Raise(OnOddsChange, args, nameof(OnOddsChange), stopped);

    internal void RaiseBetStop(BetStopEventArgs<ISportEvent> args, Func<bool> stopped)
        => Raise(OnBetStop, args, nameof(OnBetStop), stopped);

    internal void RaiseBetSettlement(BetSettlementEventArgs<ISportEvent> args, Func<bool> stopped)
        => Raise(OnBetSettlement, args, nameof(OnBetSettlement), stopped);

    internal void RaiseRollbackBetSettlement(RollbackBetSettlementEventArgs<ISportEvent> args, Func<bool> stopped)
        => Raise(OnRollbackBetSettlement, args, nameof(OnRollbackBetSettlement), stopped);

    internal void RaiseRollbackBetCancel(RollbackBetCancelEventArgs<ISportEvent> args, Func<bool> stopped)
        => Raise(OnRollbackBetCancel, args, nameof(OnRollbackBetCancel), stopped);

    internal void RaiseBetCancel(BetCancelEventArgs<ISportEvent> args, Func<bool> stopped)
        => Raise(OnBetCancel, args, nameof(OnBetCancel), stopped);

    internal void RaiseFixtureChange(FixtureChangeEventArgs<ISportEvent> args, Func<bool> stopped)
        => Raise(OnFixtureChange, args, nameof(OnFixtureChange), stopped);

    /// <inheritdoc />
    public override string ToString() => $"session {Id} ({Interest.Name})";

    /// <summary>
    ///     Calls each subscriber on its own; the first was admitted by the caller, and the stop is checked
    ///     before each later one, as in Java: a close from one leaves the next unheard.
    /// </summary>
    private void Raise<TEventArgs>(EventHandler<TEventArgs>? handler, TEventArgs args, string name, Func<bool> stopped)
    {
        bool first = true;
        foreach (EventHandler<TEventArgs> subscriber in Delegate.EnumerateInvocationList(handler))
        {
            if (!first && stopped())
            {
                return;
            }

            first = false;
            try
            {
                subscriber(this, args);
            }
            catch (Exception exception)
            {
                HandlerFailed(name, exception);
            }
            finally
            {
                Interrupts.Consume(_interruptProbe);
            }
        }
    }

    /// <inheritdoc />
    private protected override void HandlerFailed(string eventHandlerName, Exception exception)
    {
        Action<string, Exception>? sink = _handlerFailureSink;
        if (sink is not null)
        {
            sink(eventHandlerName, exception);
            return;
        }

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
