using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Exceptions;
using static System.FormattableString;

namespace Oddin.OddsFeedSdk.Internal.Messages;

/// <summary>
/// Turns a decoded feed message into the public message types. Everything is mapped before the message
/// is handed out; the dependency is asked only for the producer and the event, and for a name when one
/// is asked for.
/// </summary>
internal sealed class MessageMapper
{
    private readonly IMessageDependencies _dependencies;
    private readonly TimeProvider _timeProvider;

    internal MessageMapper(IMessageDependencies dependencies, TimeProvider timeProvider)
    {
        _dependencies = dependencies ?? throw new ArgumentNullException(nameof(dependencies));
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    internal IOddsChange<T> MapOddsChange<T>(
        odds_change message,
        RoutingKeyInfo routingKey,
        byte[] rawMessage,
        MessageTimes times,
        IEnumerable<CultureInfo> cultures)
        where T : ISportEvent =>
        Guard("cannot map the odds change message", () =>
        {
            ArgumentNullException.ThrowIfNull(message);
            var context = CreateContext(message.product, message.event_id, routingKey, cultures);
            var markets = message.odds is null || message.odds.market.Count == 0
                ? null
                : message.odds.market.Select(market => (IMarketWithOdds)MapMarketWithOdds(market, context)).ToList();
            return (IOddsChange<T>)new MappedOddsChange<T>(
                context.Producer,
                MapTimestamp(times),
                As<T>(context.Event),
                RequestId(message.request_idSpecified, message.request_id),
                rawMessage,
                markets);
        });

    internal IBetStop<T> MapBetStop<T>(
        bet_stop message,
        RoutingKeyInfo routingKey,
        byte[] rawMessage,
        MessageTimes times,
        IEnumerable<CultureInfo> cultures)
        where T : ISportEvent =>
        Guard("cannot map the bet stop message", () =>
        {
            ArgumentNullException.ThrowIfNull(message);
            var context = CreateContext(message.product, message.event_id, routingKey, cultures);
            var status = message.market_statusSpecified
                ? ParseMarketStatus(message.market_status)
                : MarketStatus.SUSPENDED;
            return (IBetStop<T>)new MappedBetStop<T>(
                context.Producer,
                MapTimestamp(times),
                As<T>(context.Event),
                RequestId(message.request_idSpecified, message.request_id),
                rawMessage,
                status,
                message.groups?.Split('|'));
        });

    internal IBetSettlement<T> MapBetSettlement<T>(
        bet_settlement message,
        RoutingKeyInfo routingKey,
        byte[] rawMessage,
        MessageTimes times,
        IEnumerable<CultureInfo> cultures)
        where T : ISportEvent =>
        Guard("cannot map the bet settlement message", () =>
        {
            ArgumentNullException.ThrowIfNull(message);
            var context = CreateContext(message.product, message.event_id, routingKey, cultures);
            if (message.outcomes is null)
                throw new MappingException(
                    "the bet settlement message has no outcomes",
                    new ArgumentException("outcomes is missing"));
            var markets = message.outcomes.market
                .Select(market => (IMarketWithSettlement)MapMarketWithSettlement(market, context))
                .ToList();
            return (IBetSettlement<T>)new MappedBetSettlement<T>(
                context.Producer,
                MapTimestamp(times),
                As<T>(context.Event),
                RequestId(message.request_idSpecified, message.request_id),
                rawMessage,
                markets);
        });

    internal IBetCancel<T> MapBetCancel<T>(
        bet_cancel message,
        RoutingKeyInfo routingKey,
        byte[] rawMessage,
        MessageTimes times,
        IEnumerable<CultureInfo> cultures)
        where T : ISportEvent =>
        Guard("cannot map the bet cancel message", () =>
        {
            ArgumentNullException.ThrowIfNull(message);
            var context = CreateContext(message.product, message.event_id, routingKey, cultures);
            if (message.market.Count == 0)
                throw new MappingException(
                    "the bet cancel message has no market",
                    new ArgumentException("market is missing"));
            var markets = message.market.Select(market => (IMarketCancel)MapMarketCancel(market, context)).ToList();
            return (IBetCancel<T>)new MappedBetCancel<T>(
                context.Producer,
                MapTimestamp(times),
                As<T>(context.Event),
                RequestId(message.request_idSpecified, message.request_id),
                rawMessage,
                markets,
                message.start_timeSpecified ? message.start_time : 0L,
                message.end_timeSpecified ? message.end_time : 0L);
        });

    internal IRollbackBetSettlement<T> MapRollbackBetSettlement<T>(
        rollback_bet_settlement message,
        RoutingKeyInfo routingKey,
        byte[] rawMessage,
        MessageTimes times,
        IEnumerable<CultureInfo> cultures)
        where T : ISportEvent =>
        Guard("cannot map the rollback bet settlement message", () =>
        {
            ArgumentNullException.ThrowIfNull(message);
            var context = CreateContext(message.product, message.event_id, routingKey, cultures);
            var markets = message.market
                .Select(market => (IMarket)MapRollbackMarket(market.id, market.specifiers, context))
                .ToList();
            return (IRollbackBetSettlement<T>)new MappedRollbackBetSettlement<T>(
                context.Producer,
                MapTimestamp(times),
                As<T>(context.Event),
                RequestId(message.request_idSpecified, message.request_id),
                rawMessage,
                markets);
        });

    internal IRollbackBetCancel<T> MapRollbackBetCancel<T>(
        rollback_bet_cancel message,
        RoutingKeyInfo routingKey,
        byte[] rawMessage,
        MessageTimes times,
        IEnumerable<CultureInfo> cultures)
        where T : ISportEvent =>
        Guard("cannot map the rollback bet cancel message", () =>
        {
            ArgumentNullException.ThrowIfNull(message);
            var context = CreateContext(message.product, message.event_id, routingKey, cultures);
            var markets = message.market
                .Select(market => (IMarket)MapRollbackMarket(market.id, market.specifiers, context))
                .ToList();
            return (IRollbackBetCancel<T>)new MappedRollbackBetCancel<T>(
                context.Producer,
                MapTimestamp(times),
                As<T>(context.Event),
                RequestId(message.request_idSpecified, message.request_id),
                rawMessage,
                markets,
                message.start_timeSpecified ? message.start_time : null,
                message.end_timeSpecified ? message.end_time : null);
        });

    internal IFixtureChange<T> MapFixtureChange<T>(
        fixture_change message,
        RoutingKeyInfo routingKey,
        byte[] rawMessage,
        MessageTimes times,
        IEnumerable<CultureInfo> cultures)
        where T : ISportEvent =>
        Guard("cannot map the fixture change message", () =>
        {
            ArgumentNullException.ThrowIfNull(message);
            var context = CreateContext(message.product, message.event_id, routingKey, cultures);
            return (IFixtureChange<T>)new MappedFixtureChange<T>(
                context.Producer,
                MapTimestamp(times),
                As<T>(context.Event),
                RequestId(message.request_idSpecified, message.request_id),
                rawMessage,
                message.change_typeSpecified ? MapChangeType(message.change_type) : null);
        });

    private static TResult Guard<TResult>(string what, Func<TResult> map)
    {
        try
        {
            return map();
        }
        catch (Exception exception) when (exception is not MappingException)
        {
            throw new MappingException(what, exception);
        }
    }

    private static long? RequestId(bool specified, long value) => specified ? value : null;

    private static FixtureChangeType? MapChangeType(int value) => value switch
    {
        1 => FixtureChangeType.NEW,
        2 => FixtureChangeType.DATE_TIME,
        3 => FixtureChangeType.CANCELLED,
        4 => FixtureChangeType.FORMAT,
        5 => FixtureChangeType.COVERAGE,
        106 => FixtureChangeType.STREAM_URL,
        _ => null,
    };

    private static MarketStatus ParseMarketStatus(int value)
    {
        try
        {
            return EnumParsingHelper.GetEnumFromInt<MarketStatus>(value);
        }
        catch (ArgumentException exception)
        {
            throw new MappingException(Invariant($"market status {value} is not a known market status"), exception);
        }
    }

    private static T As<T>(ISportEvent sportEvent)
        where T : ISportEvent
    {
        if (sportEvent is T typed)
            return typed;
        throw new MappingException(
            $"the event is a {sportEvent.GetType().Name}, not a {typeof(T).Name}",
            new InvalidCastException($"the event is a {sportEvent.GetType().Name}, not a {typeof(T).Name}"));
    }

    private MapContext CreateContext(
        int product,
        string? eventId,
        RoutingKeyInfo routingKey,
        IEnumerable<CultureInfo>? cultures)
    {
        var producer = MapProducer(product);
        var sportEvent = MapEvent(eventId, routingKey, cultures?.ToList() ?? []);
        return new MapContext(producer, sportEvent);
    }

    private IProducer MapProducer(int id)
    {
        var producer = _dependencies.Producer(id);
        if (producer is null)
            throw new MappingException(
                Invariant($"the dependency returned no producer for {id}"),
                new InvalidOperationException(Invariant($"no producer {id}")));
        return producer;
    }

    private ISportEvent MapEvent(string? eventId, RoutingKeyInfo routingKey, IReadOnlyList<CultureInfo> cultures)
    {
        if (string.IsNullOrEmpty(eventId))
            throw new MappingException("the message has no event_id", new ArgumentException("event_id is missing"));

        URN id;
        try
        {
            id = new URN(eventId);
        }
        catch (ArgumentException exception)
        {
            throw new MappingException($"event_id '{Quoted.Short(eventId)}' is not a valid URN", exception);
        }

        if (id.Type != URN.TypeMatch && id.Type != URN.TypeTournament)
            throw new MappingException(
                $"event type '{Quoted.Short(id.Type)}' is not supported",
                new ArgumentException($"event type '{Quoted.Short(id.Type)}' is not supported"));

        var sport = routingKey.SportId;
        if (id.Type == URN.TypeTournament && sport is null)
            throw new MappingException(
                $"tournament '{Quoted.Short(eventId)}' has no sport in the routing key",
                new ArgumentException($"tournament '{Quoted.Short(eventId)}' has no sport in the routing key"));


        var mapped = _dependencies.Event(id, sport, cultures);
        if (mapped is null)
            throw new MappingException(
                $"the dependency returned no event for '{Quoted.Short(eventId)}'",
                new InvalidOperationException($"no event '{Quoted.Short(eventId)}'"));
        return mapped;
    }

    private MappedTimestamp MapTimestamp(MessageTimes times) =>
        new MappedTimestamp(
            times.Created,
            times.Sent ?? times.Created,
            times.Received,
            _timeProvider.GetUtcNow().ToUnixTimeMilliseconds());

    private MappedMarketWithOdds MapMarketWithOdds(oddsChangeMarket market, MapContext context)
    {
        var specifiers = Specifiers.Parse(market.specifiers);
        var status = market.statusSpecified ? ParseMarketStatus(market.status) : MarketStatus.SUSPENDED;
        var outcomes = market.outcome.Count == 0
            ? null
            : market.outcome
                .Select(outcome => (IOutcomeOdds)MapOutcomeOdds(outcome, market.id, specifiers, context))
                .ToList();
        return new MappedMarketWithOdds(
            market.id,
            specifiers,
            context.Event,
            _dependencies,
            status,
            market.favouriteSpecified && market.favourite == 1,
            outcomes);
    }

    private MappedOutcomeOdds MapOutcomeOdds(
        oddsChangeMarketoutcome outcome,
        int marketId,
        Specifiers specifiers,
        MapContext context) =>
        new(
            outcome.id,
            _dependencies,
            marketId,
            specifiers,
            context.Event,
            outcome.oddsSpecified ? outcome.odds : 0,
            outcome.activeSpecified && outcome.active == 1,
            outcome.probabilitiesSpecified ? outcome.probabilities : 0);

    private MappedMarketWithSettlement MapMarketWithSettlement(betSettlementMarket market, MapContext context)
    {
        if (market.outcome.Count == 0)
            throw new MappingException(
                Invariant($"settlement market {market.id} has no outcome"),
                new ArgumentException(Invariant($"settlement market {market.id} has no outcome")));
        var specifiers = Specifiers.Parse(market.specifiers);
        var outcomes = market.outcome
            .Select(outcome => (IOutcomeSettlement)MapOutcomeSettlement(outcome, market.id, specifiers, context))
            .ToList();
        return new MappedMarketWithSettlement(
            market.id,
            specifiers,
            context.Event,
            _dependencies,
            outcomes,
            0,
            0,
            null);
    }

    private MappedOutcomeSettlement MapOutcomeSettlement(
        betSettlementMarketoutcome outcome,
        int marketId,
        Specifiers specifiers,
        MapContext context)
    {
        var id = outcome.id;
        var quotedId = Quoted.Short(id ?? string.Empty);
        if (!outcome.resultSpecified)
            throw new MappingException(
                $"settlement outcome '{quotedId}' has no result",
                new ArgumentException($"settlement outcome '{quotedId}' has no result"));
        var result = outcome.result switch
        {
            0 => OutcomeResult.Lost,
            1 => OutcomeResult.Won,
            -1 => OutcomeResult.UndecidedYet,
            _ => throw new MappingException(
                Invariant($"settlement outcome '{quotedId}' has an unknown result {outcome.result}"),
                new ArgumentOutOfRangeException(nameof(outcome), outcome.result, "unknown result")),
        };
        VoidFactor? voidFactor = null;
        if (outcome.void_factorSpecified)
        {
            voidFactor = outcome.void_factor switch
            {
                1 => VoidFactor.One,
                0.5 => VoidFactor.Half,
                _ => null,
            };
        }

        return new MappedOutcomeSettlement(
            id,
            _dependencies,
            marketId,
            specifiers,
            context.Event,
            voidFactor,
            result);
    }

    private MappedMarketCancel MapMarketCancel(market market, MapContext context)
    {
        var specifiers = Specifiers.Parse(market.specifiers);
        return new MappedMarketCancel(
            market.id,
            specifiers,
            context.Event,
            _dependencies,
            market.void_reasonSpecified ? market.void_reason : 0,
            market.void_reason_idSpecified ? market.void_reason_id : 0,
            market.void_reason_params);
    }

    private MappedMarket MapRollbackMarket(int id, string? specifiers, MapContext context) =>
        new(id, Specifiers.Parse(specifiers), context.Event, _dependencies);

    private sealed record MapContext(IProducer Producer, ISportEvent Event);
}
