using System.Collections.ObjectModel;
using Oddin.OddsFeedSdk.API.Models;

namespace Oddin.OddsFeedSdk.Internal.Catalog;

/// <summary>One locale's list of market descriptions, as the list endpoint sent it. Immutable.</summary>
internal sealed class MarketList
{
    private readonly Dictionary<MarketKey, LocalizedMarket> _byKey;
    private readonly ReadOnlyDictionary<MarketKey, LocalizedMarket> _readOnly;

    private MarketList(Dictionary<MarketKey, LocalizedMarket> byKey)
    {
        _byKey = byKey;
        _readOnly = new ReadOnlyDictionary<MarketKey, LocalizedMarket>(byKey);
    }

    /// <summary>The markets of a list in its order; of two under one key the later.</summary>
    internal static MarketList Of(IEnumerable<market_description> markets)
    {
        ArgumentNullException.ThrowIfNull(markets);
        var byKey = new Dictionary<MarketKey, LocalizedMarket>();
        foreach (market_description market in markets)
        {
            LocalizedMarket described = LocalizedMarket.From(market, market.variant);
            byKey[described.Key] = described;
        }

        return new MarketList(byKey);
    }

    internal LocalizedMarket? Get(MarketKey key) =>
        _byKey.TryGetValue(key, out LocalizedMarket? market) ? market : null;

    /// <summary>By key, in the order of the list.</summary>
    internal IReadOnlyDictionary<MarketKey, LocalizedMarket> ByKey => _readOnly;

    internal int Size => _byKey.Count;
}
