using System.Globalization;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Getters;

namespace Oddin.OddsFeedSdk.Internal.Descriptions;

/// <summary>
/// How the market description views read: through the catalog, failing as the strategy says, the
/// languages not held loading in parallel.
/// </summary>
internal sealed class MarketReads
{
    private readonly MarketDescriptions _catalog;
    private readonly Strategy _strategy;

    internal MarketReads(MarketDescriptions catalog, Strategy strategy)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(strategy);
        _catalog = catalog;
        _strategy = strategy;
    }

    internal MarketDescriptions Catalog => _catalog;

    internal Strategy Strategy => _strategy;

    /// <summary>
    /// The market's description in the first of <paramref name="languages"/> that has it, every language
    /// loaded; null when none has it.
    /// </summary>
    /// <param name="id">the market's id</param>
    /// <param name="variant">the market's variant, or null for none</param>
    /// <param name="languages">the languages to read it in</param>
    /// <param name="listed">whether to read it as the listing gave it, rather than as a market got by id</param>
    /// <param name="cancellation">the caller's cancellation</param>
    /// <exception cref="Oddin.OddsFeedSdk.Exceptions.CommunicationException">
    /// when a language is not held and cannot be fetched
    /// </exception>
    internal async ValueTask<LocalizedMarket?> FirstAsync(
        int id,
        string? variant,
        IReadOnlyList<CultureInfo> languages,
        bool listed,
        CancellationToken cancellation = default)
    {
        IReadOnlyList<LocalizedMarket?> all = await InLanguages.AllAsync(
            languages,
            language => InAsync(id, variant, language, listed, cancellation)).ConfigureAwait(false);
        foreach (LocalizedMarket? market in all)
        {
            if (market is not null)
                return market;
        }

        return null;
    }

    /// <summary>
    /// The market's description in <paramref name="culture"/>, null when it is not there.
    /// </summary>
    /// <param name="id">the market's id</param>
    /// <param name="variant">the market's variant, or null for none</param>
    /// <param name="culture">the language to read it in</param>
    /// <param name="listed">whether to read it as the listing gave it, rather than as a market got by id</param>
    /// <param name="cancellation">the caller's cancellation</param>
    internal ValueTask<LocalizedMarket?> InAsync(
        int id,
        string? variant,
        CultureInfo culture,
        bool listed,
        CancellationToken cancellation = default)
    {
        return listed
            ? _catalog.ListedAsync(id, variant, culture, cancellation: cancellation)
            : _catalog.MarketAsync(id, variant, culture, cancellation: cancellation);
    }
}
