using Oddin.OddsFeedSdk.AMQP.EventArguments;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.Dispatch.Abstractions;

/// <summary>Raises the typed feed messages of the events of type <typeparamref name="T"/>.</summary>
/// <typeparam name="T">The type of the events of the messages.</typeparam>
public interface IEntityDispatcher<T>
    where T : ISportEvent
{
    /// <summary>A message with changed odds.</summary>
    event EventHandler<OddsChangeEventArgs<T>>? OnOddsChange;

    /// <summary>A message that stops betting on the event.</summary>
    event EventHandler<BetStopEventArgs<T>>? OnBetStop;

    /// <summary>A message that settles the bets on the event.</summary>
    event EventHandler<BetSettlementEventArgs<T>>? OnBetSettlement;

    /// <summary>A message that rolls back a settlement.</summary>
    event EventHandler<RollbackBetSettlementEventArgs<T>>? OnRollbackBetSettlement;

    /// <summary>A message that rolls back a cancellation.</summary>
    event EventHandler<RollbackBetCancelEventArgs<T>>? OnRollbackBetCancel;

    /// <summary>A message that cancels the bets on the event.</summary>
    event EventHandler<BetCancelEventArgs<T>>? OnBetCancel;

    /// <summary>A message that the event's schedule changed.</summary>
    event EventHandler<FixtureChangeEventArgs<T>>? OnFixtureChange;
}
