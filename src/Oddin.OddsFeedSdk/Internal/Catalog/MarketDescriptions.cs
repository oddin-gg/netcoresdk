using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.Internal.Rest;

namespace Oddin.OddsFeedSdk.Internal.Catalog;

/// <summary>
/// The market descriptions, kept apart by where they came from.
/// <list type="bullet">
/// <item>Listed: each locale's list, fetched whole from the list endpoint. A refresh replaces the
/// locale's list, so a market removed upstream is gone after it; a market missing from a list fetches
/// the list again when it is a minute old, and the read waits for it, so one added upstream is found
/// within about a minute of being asked for; while the list's last fetch failed, it is refreshed in
/// the background instead.</item>
/// <item>Fetched on their own: the dynamic-outcome variants, one per market, variant and locale, from
/// the variant's endpoint. A list refresh leaves them alone; each refreshes on its own age.</item>
/// </list>
/// Both refresh after <see cref="RefreshAge"/> and serve what they hold while a refresh runs and for as
/// long as refreshes fail; see <see cref="Catalog{TKey,TValue}"/>. Safe for concurrent use.
/// </summary>
internal sealed class MarketDescriptions
{
    /// <summary>How old a list or a variant gets before a read refreshes it.</summary>
    internal static readonly TimeSpan RefreshAge = TimeSpan.FromHours(1);

    /// <summary>How many locales' lists are kept.</summary>
    internal const int Languages = 100;

    /// <summary>How many variants are kept, over all locales: the long tail of dynamic outcomes.</summary>
    internal const int Variants = 5_000;

    private readonly ApiClient _client;
    private readonly Catalog<CultureInfo, MarketList> _lists;
    private readonly Catalog<VariantKey, LocalizedMarket> _variants;

    /// <param name="client">the REST client the fetches use</param>
    /// <param name="timeout">the HTTP client timeout, each fetch's deadline</param>
    /// <param name="clock">the feed's clock</param>
    internal MarketDescriptions(ApiClient client, TimeSpan timeout, FeedClock clock)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(clock);
        _client = client;
        _lists = new Catalog<CultureInfo, MarketList>(
            "market descriptions",
            Languages,
            RefreshAge,
            FetchListAsync,
            timeout,
            clock,
            () => client.IsClosed);
        _variants = new Catalog<VariantKey, LocalizedMarket>(
            "market variants",
            Variants,
            RefreshAge,
            FetchVariantAsync,
            timeout,
            clock,
            () => client.IsClosed);
    }

    /// <summary>
    /// The market's description in <paramref name="culture"/>: a dynamic-outcome variant's own, else the
    /// one the locale's list has. Null when the list does not have it, or the variant's endpoint does not
    /// know the variant. Fails with a <see cref="CommunicationException"/> when it is not held and cannot
    /// be fetched.
    /// </summary>
    internal ValueTask<LocalizedMarket?> MarketAsync(
        int id,
        string? variant,
        CultureInfo culture,
        Deadline? within = null,
        CancellationToken cancellation = default)
    {
        var key = MarketKey.Of(id, variant);
        if (!key.IsDynamic)
            return _lists.FindAsync(culture, key, static (list, wanted) => list.Get(wanted), within, cancellation);
        ValueTask<LocalizedMarket> getting = _variants.GetAsync(new VariantKey(key, culture), within, cancellation);
        if (getting.IsCompletedSuccessfully)
        {
#pragma warning disable VSTHRD103 // The value task has completed.
            return new ValueTask<LocalizedMarket?>(getting.Result);
#pragma warning restore VSTHRD103
        }

        return new ValueTask<LocalizedMarket?>(MarketAfterGetAsync(getting));
    }

    /// <summary>
    /// Whether what the market's description in <paramref name="culture"/> is read from is held, however
    /// old: a read of it then waits for no fetch, unless the market is missing from the list.
    /// </summary>
    internal bool Holds(int id, string? variant, CultureInfo culture)
    {
        var key = MarketKey.Of(id, variant);
        return key.IsDynamic
            ? _variants.Peek(new VariantKey(key, culture)) is not null
            : _lists.Peek(culture) is not null;
    }

    /// <summary>
    /// The market's description in <paramref name="culture"/> as <see cref="MarketsAsync"/> lists it: a
    /// dynamic-outcome variant fetched on its own when one is held, else the locale's list row, so that
    /// reading what the listing gave asks no variant's endpoint for a row the list has. A dynamic variant
    /// the list has no row for is read from its own endpoint, as <see cref="MarketAsync"/> reads it. Null
    /// when it is not there. Fails with a <see cref="CommunicationException"/> when what it is read from is
    /// not held and cannot be fetched.
    /// </summary>
    internal ValueTask<LocalizedMarket?> ListedAsync(
        int id,
        string? variant,
        CultureInfo culture,
        Deadline? within = null,
        CancellationToken cancellation = default)
    {
        var key = MarketKey.Of(id, variant);
        if (!key.IsDynamic)
            return _lists.FindAsync(culture, key, static (list, wanted) => list.Get(wanted), within, cancellation);
        // served as a read by id serves it: refreshed when old, and counted stale
        LocalizedMarket? own = _variants.GetHeld(new VariantKey(key, culture));
        if (own is not null)
            return new ValueTask<LocalizedMarket?>(own);
        // a variant missing from the list is no market new upstream: the list is not fetched again
        ValueTask<MarketList> getting = _lists.GetAsync(culture, within, cancellation);
        if (getting.IsCompletedSuccessfully)
        {
#pragma warning disable VSTHRD103 // The value task has completed.
            LocalizedMarket? row = getting.Result.Get(key);
#pragma warning restore VSTHRD103
            if (row is not null)
                return new ValueTask<LocalizedMarket?>(row);
            return MarketAsync(id, variant, culture, within, cancellation);
        }

        return new ValueTask<LocalizedMarket?>(ListedAfterGetAsync(getting, key, culture, within, cancellation));
    }

    /// <summary>
    /// Whether what <see cref="ListedAsync"/> reads the market's description in <paramref name="culture"/>
    /// from is held, however old: a read of it then waits for no fetch, unless a listed market is missing
    /// from the list.
    /// </summary>
    internal bool HoldsListed(int id, string? variant, CultureInfo culture)
    {
        var key = MarketKey.Of(id, variant);
        MarketList? list = _lists.Peek(culture);
        if (!key.IsDynamic)
            return list is not null;
        return _variants.Peek(new VariantKey(key, culture)) is not null
            || (list is not null && list.Get(key) is not null);
    }

    /// <summary>
    /// Every market description in <paramref name="culture"/>: the locale's list, in its order, and the
    /// variants fetched on their own in that locale, as 0.0.x listed what it held. Fails with a
    /// <see cref="CommunicationException"/> when the list is not held and cannot be fetched.
    /// </summary>
    internal ValueTask<IReadOnlyList<LocalizedMarket>> MarketsAsync(
        CultureInfo culture,
        Deadline? within = null,
        CancellationToken cancellation = default)
    {
        ValueTask<MarketList> getting = _lists.GetAsync(culture, within, cancellation);
        if (getting.IsCompletedSuccessfully)
        {
#pragma warning disable VSTHRD103 // The value task has completed.
            return new ValueTask<IReadOnlyList<LocalizedMarket>>(Listed(getting.Result, culture));
#pragma warning restore VSTHRD103
        }

        return new ValueTask<IReadOnlyList<LocalizedMarket>>(MarketsAfterGetAsync(getting, culture));
    }

    /// <summary>
    /// Fetches the market descriptions of <paramref name="culture"/> unless they are held, for no reader: a
    /// failure backs off no read.
    /// </summary>
    internal Task PreloadAsync(CultureInfo culture, CancellationToken cancellation = default) =>
        _lists.PreloadAsync(culture, cancellation);

    /// <summary>
    /// Drops the market's description in every locale, so the next read fetches it again: a variant fetched
    /// on its own by itself, a listed market with every list it is in.
    /// </summary>
    internal void Clear(int id, string? variant)
    {
        var key = MarketKey.Of(id, variant);
        if (key.IsDynamic)
            _variants.Clear(held => held.Market == key);
        else
            _lists.Clear();
    }

    /// <summary>Drops every market description.</summary>
    internal void Clear()
    {
        _lists.Clear();
        _variants.Clear();
    }

    /// <summary>The lists' health and the variants'.</summary>
    internal IReadOnlyList<CatalogHealth> Health() =>
        Array.AsReadOnly(new[] { _lists.Health(), _variants.Health() });

    /// <summary>For tests: what runs a background refresh in place of the catalog itself.</summary>
    internal Action<Func<Task>>? RunRefresh
    {
        set
        {
            _lists.RunRefresh = value;
            _variants.RunRefresh = value;
        }
    }

    private static async Task<LocalizedMarket?> MarketAfterGetAsync(ValueTask<LocalizedMarket> getting)
    {
        try
        {
            return await getting.ConfigureAwait(false);
        }
        catch (CommunicationException failed) when (CatalogFetch.StatusOf(failed) == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    private async Task<LocalizedMarket?> ListedAfterGetAsync(
        ValueTask<MarketList> getting,
        MarketKey key,
        CultureInfo culture,
        Deadline? within,
        CancellationToken cancellation)
    {
        MarketList list = await getting.ConfigureAwait(false);
        LocalizedMarket? row = list.Get(key);
        if (row is not null)
            return row;
        return await MarketAsync(key.Id, key.Variant, culture, within, cancellation).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<LocalizedMarket>> MarketsAfterGetAsync(
        ValueTask<MarketList> getting,
        CultureInfo culture)
    {
        MarketList list = await getting.ConfigureAwait(false);
        return Listed(list, culture);
    }

    private ReadOnlyCollection<LocalizedMarket> Listed(MarketList list, CultureInfo culture)
    {
        var all = new Dictionary<MarketKey, LocalizedMarket>(list.ByKey);
        foreach (var (key, market) in _variants.PeekAll())
        {
            if (key.Locale.Equals(culture))
                all[key.Market] = market;
        }

        return Array.AsReadOnly(all.Values.ToArray());
    }

    /// <summary>A locale's list; an empty one does not replace one with markets in it, and counts as failed.</summary>
    private async Task<MarketList> FetchListAsync(CultureInfo locale, MarketList? previous, LoadScope scope)
    {
        market_descriptions answer = await CatalogFetch.ReadAsync(
            token => _client.GetMarketDescriptionsCoreAsync(locale, token),
            scope.Token).ConfigureAwait(false);
        MarketList list = MarketList.Of(answer.market);
        // what is held now: a preload or a reload may have filled it since this fetch began
        int held = (_lists.Peek(locale) ?? previous)?.Size ?? 0;
        CatalogFetch.RefuseEmpty(
            list.Size,
            held,
            "market descriptions in " + locale.Name + ": an empty list does not replace one of "
                + held + " markets");
        return list;
    }

    /// <summary>
    /// One variant: of the rows of the variant's market in the answer, the one with the variant, else
    /// one with no variant. A row of another variant describes other outcomes, such as another
    /// match's players, so an answer with only those does not describe the variant.
    /// </summary>
    private async Task<LocalizedMarket> FetchVariantAsync(
        VariantKey key,
        LocalizedMarket? previous,
        LoadScope scope)
    {
        int id = key.Market.Id;
        string variant = key.Market.Variant!;
        market_descriptions answer = await CatalogFetch.ReadAsync(
            token => _client.GetMarketDescriptionsWithDynamicOutcomesCoreAsync(id, variant, key.Locale, token),
            scope.Token).ConfigureAwait(false);
        market_description? described = null;
        foreach (market_description market in answer.market)
        {
            if (market.id != id)
                continue;
            string? rowVariant = MarketKey.Of(id, market.variant).Variant;
            if (string.Equals(variant, rowVariant, StringComparison.Ordinal))
            {
                described = market;
                break;
            }

            if (rowVariant is null && described is null)
                described = market;
        }

        if (described is null)
        {
            throw new CommunicationException(
                "market descriptions: the answer for " + Quoted.Short(key.ToString())
                    + " does not describe market " + id + " with that variant or none",
                null,
                null);
        }

        return LocalizedMarket.From(described, variant);
    }

    /// <summary>A variant in a locale: what a variant is fetched for.</summary>
    private readonly record struct VariantKey(MarketKey Market, CultureInfo Locale)
    {
        public override string ToString() => Market + " in " + Locale.Name;
    }
}
