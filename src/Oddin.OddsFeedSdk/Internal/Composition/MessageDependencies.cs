using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Internal.Messages;
using Oddin.OddsFeedSdk.Managers;

namespace Oddin.OddsFeedSdk.Internal.Composition;

/// <summary>
/// What the message mapper asks of the feed: the producer by id, the event the routing key names in
/// the default locale when no locale is given, and the names of a market and its outcomes.
/// </summary>
internal sealed class MessageDependencies : IMessageDependencies
{
    private readonly ProducerManager _producers;
    private readonly Entities _entities;
    private readonly MarketNaming _naming;
    private readonly CultureInfo _defaultLocale;

    internal MessageDependencies(
        ProducerManager producers,
        Entities entities,
        MarketNaming naming,
        CultureInfo defaultLocale)
    {
        ArgumentNullException.ThrowIfNull(producers);
        ArgumentNullException.ThrowIfNull(entities);
        ArgumentNullException.ThrowIfNull(naming);
        ArgumentNullException.ThrowIfNull(defaultLocale);
        _producers = producers;
        _entities = entities;
        _naming = naming;
        _defaultLocale = defaultLocale;
    }

    public IProducer Producer(int id) => _producers.Get(id);

    public ISportEvent Event(URN id, URN? sport, IEnumerable<CultureInfo> cultures)
    {
        List<CultureInfo> locales = cultures is null ? [] : cultures.ToList();
        if (locales.Count == 0)
            locales = [_defaultLocale];
        return _entities.Event(id, sport, locales);
    }

    public IMarketNames Names(int marketId, IReadOnlyDictionary<string, string> specifiers, ISportEvent sportEvent) =>
        _naming.Of(marketId, specifiers, sportEvent);
}
