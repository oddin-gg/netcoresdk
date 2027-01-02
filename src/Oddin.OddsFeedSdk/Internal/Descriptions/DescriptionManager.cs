using System.Globalization;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Getters;
using Oddin.OddsFeedSdk.Managers.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Descriptions;

/// <summary>
/// The client's <see cref="IMarketDescriptionManager"/>, over the market description and void reason
/// catalogs, answering an outage as 0.0.x did: the market descriptions are an empty list and a market
/// description is null under either strategy, while the void reasons fail under THROW, with the API's
/// own exception, and are null under CATCH. A market the catalog does not have is null under either, as
/// in 0.0.x; a list is never one with only part of what it should have, and always a new one, the
/// caller's own.
/// <para>Safe for concurrent use.</para>
/// </summary>
internal sealed class DescriptionManager : IMarketDescriptionManager, IAsyncMarketDescriptionManager
{
    private readonly MarketDescriptions _markets;
    private readonly VoidReasons _voidReasons;
    private readonly CultureInfo _defaultCulture;
    private readonly Strategy _strategy;
    private readonly MarketReads _reads;

    internal DescriptionManager(
        MarketDescriptions markets,
        VoidReasons voidReasons,
        CultureInfo defaultCulture,
        ExceptionHandlingStrategy strategy,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(markets);
        ArgumentNullException.ThrowIfNull(voidReasons);
        ArgumentNullException.ThrowIfNull(defaultCulture);
        ArgumentNullException.ThrowIfNull(logger);
        _markets = markets;
        _voidReasons = voidReasons;
        _defaultCulture = defaultCulture;
        _strategy = new Strategy(strategy, logger);
        _reads = new MarketReads(markets, _strategy);
    }

    /// <summary>Every market description in the given culture, or in the default culture when none is given.</summary>
    public IEnumerable<IMarketDescription> GetMarketDescriptions(CultureInfo? culture = null)
    {
        CultureInfo inCulture = culture ?? _defaultCulture;
        return Blocking.Wait(GetMarketDescriptionsCoreAsync(inCulture, CancellationToken.None));
    }

    /// <summary>
    /// The market's description in the default culture; null when the catalog does not have it, or
    /// cannot be loaded, under either strategy, as in 0.0.x.
    /// </summary>
    public IMarketDescription? GetMarketDescriptionByIdAndVariant(int marketId, string? variant)
    {
        return Blocking.Wait(GetMarketDescriptionByIdAndVariantCoreAsync(marketId, variant, CancellationToken.None));
    }

    /// <summary>
    /// Drops the market's description in every language, so the next read fetches it again: a
    /// dynamic-outcome variant by itself, a listed market with the lists it is in.
    /// </summary>
    public void DeleteVariantMarketDescriptionFromCache(int marketId, string variantValue)
    {
        _markets.Clear(marketId, variantValue);
    }

    /// <summary>Every void reason, by id. A new list each time, as 0.0.x gave; the API's failure as it is.</summary>
    public IEnumerable<IMarketVoidReason>? GetMarketVoidReasons()
    {
        return Blocking.Wait(GetMarketVoidReasonsCoreAsync(CancellationToken.None));
    }

    /// <summary>Every market description in the given culture, or in the default culture when none is given.</summary>
    public Task<IEnumerable<IMarketDescription>> GetMarketDescriptionsAsync(
        CultureInfo? culture = null,
        CancellationToken cancellationToken = default)
    {
        CultureInfo inCulture = culture ?? _defaultCulture;
        return GetMarketDescriptionsCoreAsync(inCulture, cancellationToken).AsTask();
    }

    /// <summary>
    /// The market's description in the default culture; null when the catalog does not have it, or
    /// cannot be loaded, under either strategy, as in 0.0.x.
    /// </summary>
    public Task<IMarketDescription?> GetMarketDescriptionByIdAndVariantAsync(
        int marketId,
        string? variant,
        CancellationToken cancellationToken = default)
    {
        return GetMarketDescriptionByIdAndVariantCoreAsync(marketId, variant, cancellationToken).AsTask();
    }

    /// <summary>Every void reason, by id. A new list each time, as 0.0.x gave; the API's failure as it is.</summary>
    public Task<IEnumerable<IMarketVoidReason>?> GetMarketVoidReasonsAsync(
        CancellationToken cancellationToken = default)
    {
        return GetMarketVoidReasonsCoreAsync(cancellationToken).AsTask();
    }

    /// <summary>
    /// The market's description in <paramref name="languages"/>, each loaded, the ones not held in
    /// parallel; null when none of them has it, or one cannot be loaded, under either strategy, as in
    /// 0.0.x.
    /// </summary>
    /// <param name="id">the market's id</param>
    /// <param name="variant">the market's variant, or null for none</param>
    /// <param name="languages">none for the default language</param>
    /// <param name="cancellation">the caller's cancellation</param>
    internal ValueTask<IMarketDescription?> GetMarketDescriptionAsync(
        int id,
        string? variant,
        IReadOnlyList<CultureInfo> languages,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(languages);
        IReadOnlyList<CultureInfo> inLanguages = languages.Count == 0 ? [_defaultCulture] : [.. languages];
        return _strategy.QuietlyAsync(
            () => DescribeCoreAsync(id, variant, inLanguages, cancellation),
            "market description",
            IdText(id, variant));
    }

    /// <summary>Drops the void reasons, so the next read fetches them again.</summary>
    internal void ClearMarketVoidReasons()
    {
        _voidReasons.Clear();
    }

    /// <summary>The void reasons fetched now, whatever is held; what was held stays when the fetch fails.</summary>
    internal ValueTask<IEnumerable<IMarketVoidReason>?> ReloadMarketVoidReasonsAsync(
        CancellationToken cancellation = default)
    {
        return _strategy.CallAsync<IEnumerable<IMarketVoidReason>>(
            async () =>
            {
                IReadOnlyList<VoidReason> reasons = await _voidReasons.ReloadAsync(cancellation).ConfigureAwait(false);
                return ReasonsOf(reasons);
            },
            "void reasons",
            "reloaded");
    }

    private ValueTask<IMarketDescription?> GetMarketDescriptionByIdAndVariantCoreAsync(
        int marketId,
        string? variant,
        CancellationToken cancellation)
    {
        return GetMarketDescriptionAsync(marketId, variant, [_defaultCulture], cancellation);
    }

    /// <summary>
    /// Every market description in <paramref name="culture"/>: the culture's list, and the
    /// dynamic-outcome variants held in it. Each reads as the listing does: a row the list has asks no
    /// variant's endpoint. A new list each time, as 0.0.x gave; an empty one when the list cannot be
    /// loaded, under either strategy, as 0.0.x gave too.
    /// </summary>
    private async ValueTask<IEnumerable<IMarketDescription>> GetMarketDescriptionsCoreAsync(
        CultureInfo culture,
        CancellationToken cancellation)
    {
        IReadOnlyList<LocalizedMarket>? described = await _strategy.QuietlyAsync(
            () => ReadMarketsAsync(culture, cancellation),
            "market descriptions in",
            culture).ConfigureAwait(false);
        var all = new List<IMarketDescription>(described?.Count ?? 0);
        if (described is null)
            return all;
        IReadOnlyList<CultureInfo> languages = [culture];
        foreach (LocalizedMarket market in described)
            all.Add(new MarketDescriptionView(_reads, market, languages, true));
        return all;
    }

    private ValueTask<IEnumerable<IMarketVoidReason>?> GetMarketVoidReasonsCoreAsync(CancellationToken cancellation)
    {
        return _strategy.CallAsync<IEnumerable<IMarketVoidReason>>(
            async () =>
            {
                IReadOnlyList<VoidReason> reasons = await _voidReasons.AllAsync(cancellation: cancellation)
                    .ConfigureAwait(false);
                return ReasonsOf(reasons);
            },
            "void reasons",
            "");
    }

    private async ValueTask<IReadOnlyList<LocalizedMarket>?> ReadMarketsAsync(
        CultureInfo culture,
        CancellationToken cancellation)
    {
        return await _markets.MarketsAsync(culture, cancellation: cancellation).ConfigureAwait(false);
    }

    private async ValueTask<IMarketDescription?> DescribeCoreAsync(
        int id,
        string? variant,
        IReadOnlyList<CultureInfo> languages,
        CancellationToken cancellation)
    {
        LocalizedMarket? described = await _reads.FirstAsync(id, variant, languages, false, cancellation)
            .ConfigureAwait(false);
        return described is null ? null : new MarketDescriptionView(_reads, described, languages, false);
    }

    private static List<IMarketVoidReason> ReasonsOf(IReadOnlyList<VoidReason> reasons)
    {
        var list = new List<IMarketVoidReason>(reasons.Count);
        foreach (VoidReason reason in reasons)
            list.Add(reason);
        return list;
    }

    private static string IdText(int id, string? variant) =>
        id.ToString(CultureInfo.InvariantCulture) + (variant is null ? "" : " " + variant);
}
