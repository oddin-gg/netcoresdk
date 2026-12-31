using System.Collections.ObjectModel;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Internal.Messages;

internal sealed class MappedOddsChange<T> : MappedMarketMessage<IMarketWithOdds, T>, IOddsChange<T>
    where T : ISportEvent
{
    internal MappedOddsChange(
        IProducer producer,
        IMessageTimestamp timestamps,
        T sportEvent,
        long? requestId,
        byte[] rawMessage,
        List<IMarketWithOdds>? markets)
        : base(producer, timestamps, sportEvent, requestId, rawMessage, markets)
    {
    }

    public int? BetStopReason => null;

    public int? BettingStatus => null;
}

internal sealed class MappedBetStop<T> : MappedEventMessage<T>, IBetStop<T>
    where T : ISportEvent
{
    private readonly ReadOnlyCollection<string>? _groups;

    internal MappedBetStop(
        IProducer producer,
        IMessageTimestamp timestamps,
        T sportEvent,
        long? requestId,
        byte[] rawMessage,
        MarketStatus marketStatus,
        string[]? groups)
        : base(producer, timestamps, sportEvent, requestId, rawMessage)
    {
        MarketStatus = marketStatus;
        _groups = groups is null ? null : Array.AsReadOnly(groups);
    }

    public MarketStatus MarketStatus { get; }

    public IEnumerable<string>? Groups => _groups;
}

internal sealed class MappedBetSettlement<T> : MappedMarketMessage<IMarketWithSettlement, T>, IBetSettlement<T>
    where T : ISportEvent
{
    internal MappedBetSettlement(
        IProducer producer,
        IMessageTimestamp timestamps,
        T sportEvent,
        long? requestId,
        byte[] rawMessage,
        List<IMarketWithSettlement>? markets)
        : base(producer, timestamps, sportEvent, requestId, rawMessage, markets)
    {
    }

    public BetSettlementCertainty Certainty => BetSettlementCertainty.Unknown;
}

internal sealed class MappedBetCancel<T> : MappedMarketMessage<IMarketCancel, T>, IBetCancel<T>
    where T : ISportEvent
{
    internal MappedBetCancel(
        IProducer producer,
        IMessageTimestamp timestamps,
        T sportEvent,
        long? requestId,
        byte[] rawMessage,
        List<IMarketCancel>? markets,
        long? startTime,
        long? endTime)
        : base(producer, timestamps, sportEvent, requestId, rawMessage, markets)
    {
        StartTime = startTime;
        EndTime = endTime;
    }

    public long? StartTime { get; }

    public long? EndTime { get; }

    public URN? SupersededBy => null;
}

internal sealed class MappedRollbackBetSettlement<T> : MappedMarketMessage<IMarket, T>, IRollbackBetSettlement<T>
    where T : ISportEvent
{
    internal MappedRollbackBetSettlement(
        IProducer producer,
        IMessageTimestamp timestamps,
        T sportEvent,
        long? requestId,
        byte[] rawMessage,
        List<IMarket>? markets)
        : base(producer, timestamps, sportEvent, requestId, rawMessage, markets)
    {
    }
}

internal sealed class MappedRollbackBetCancel<T> : MappedMarketMessage<IMarket, T>, IRollbackBetCancel<T>
    where T : ISportEvent
{
    internal MappedRollbackBetCancel(
        IProducer producer,
        IMessageTimestamp timestamps,
        T sportEvent,
        long? requestId,
        byte[] rawMessage,
        List<IMarket>? markets,
        long? startTime,
        long? endTime)
        : base(producer, timestamps, sportEvent, requestId, rawMessage, markets)
    {
        StartTime = startTime;
        EndTime = endTime;
    }

    public long? StartTime { get; }

    public long? EndTime { get; }
}

internal sealed class MappedFixtureChange<T> : MappedEventMessage<T>, IFixtureChange<T>
    where T : ISportEvent
{
    internal MappedFixtureChange(
        IProducer producer,
        IMessageTimestamp timestamps,
        T sportEvent,
        long? requestId,
        byte[] rawMessage,
        FixtureChangeType? changeType)
        : base(producer, timestamps, sportEvent, requestId, rawMessage) =>
        ChangeType = changeType;

    public FixtureChangeType? ChangeType { get; }

    public long StartTime => 0;

    public long? NextLiveTime => null;
}
