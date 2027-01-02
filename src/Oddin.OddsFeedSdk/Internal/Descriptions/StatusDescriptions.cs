using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Getters;
using IMatchStatusDescriptions = Oddin.OddsFeedSdk.Internal.Entity.IMatchStatusDescriptions;

namespace Oddin.OddsFeedSdk.Internal.Descriptions;

/// <summary>
/// What the match status ids mean, as a match's status gives them to the client:
/// <see cref="ILocalizedNamedValue"/> over the match status description catalog.
/// <para>Safe for concurrent use.</para>
/// </summary>
internal sealed class StatusDescriptions : IMatchStatusDescriptions
{
    private const string What = "match status description";

    private readonly MatchStatusDescriptions _catalog;
    private readonly Strategy _strategy;

    internal StatusDescriptions(MatchStatusDescriptions catalog, Strategy strategy)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(strategy);
        _catalog = catalog;
        _strategy = strategy;
    }

    /// <summary>
    /// The match status <paramref name="id"/> in <paramref name="languages"/>, each loaded, the ones not
    /// held in parallel; null when none of them describes it, or one cannot be fetched, under either
    /// strategy, as in 0.0.x, which read it from what it held and never failed.
    /// </summary>
    /// <param name="id">the match status id</param>
    /// <param name="languages">not empty</param>
    /// <param name="cancellation">the caller's cancellation</param>
    public ValueTask<ILocalizedNamedValue?> DescribeAsync(
        long id,
        IReadOnlyList<CultureInfo> languages,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(languages);
        if (languages.Count == 0)
        {
            throw new ArgumentException(
                "match status " + id.ToString(CultureInfo.InvariantCulture) + " asked for in no locale");
        }

        // The caller's list may change while the languages load.
        CultureInfo[] inLanguages = [.. languages];
        return _strategy.QuietlyAsync(
            () => DescribeCoreAsync(id, inLanguages, cancellation),
            What,
            id);
    }

    /// <summary>
    /// What the match status <paramref name="id"/> means in <paramref name="culture"/>; null when it
    /// cannot be fetched, as in 0.0.x.
    /// </summary>
    internal ValueTask<string?> DescriptionAsync(
        long id,
        CultureInfo culture,
        CancellationToken cancellation = default)
    {
        return _strategy.QuietlyAsync(
            () => _catalog.DescriptionAsync(id, culture, cancellation: cancellation),
            What,
            id);
    }

    private async ValueTask<ILocalizedNamedValue?> DescribeCoreAsync(
        long id,
        CultureInfo[] languages,
        CancellationToken cancellation)
    {
        IReadOnlyList<string?> descriptions = await InLanguages.AllAsync(
            languages,
            language => _catalog.DescriptionAsync(id, language, cancellation: cancellation)).ConfigureAwait(false);

        string? first = null;
        var byLanguage = new Dictionary<CultureInfo, string>();
        for (int index = 0; index < languages.Length; index++)
        {
            string? description = descriptions[index];
            if (description is null)
                continue;
            first ??= description;
            byLanguage[languages[index]] = description;
        }

        return first is null ? null : new MatchStatusView(id, first, byLanguage, this);
    }
}
