using System.Collections.ObjectModel;
using System.Globalization;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.Internal.Rest;

namespace Oddin.OddsFeedSdk.Internal.Catalog;

/// <summary>
/// What each match status id means, per locale: each locale's list fetched whole, refreshed after
/// the refresh age and served while a refresh runs and for as long as refreshes fail; see
/// <see cref="Catalog{TKey,TValue}"/>. A refresh replaces the locale's list; an id missing from it
/// fetches the list again when it is a minute old. Safe for concurrent use.
/// </summary>
internal sealed class MatchStatusDescriptions
{
    /// <summary>How old a locale's list gets before a read refreshes it.</summary>
    internal static readonly TimeSpan RefreshAge = TimeSpan.FromHours(1);

    /// <summary>How many locales' lists are kept.</summary>
    internal const int Languages = 100;

    private readonly ApiClient _client;
    private readonly Catalog<CultureInfo, IReadOnlyDictionary<long, string>> _lists;

    /// <param name="client">the REST client the fetches use</param>
    /// <param name="timeout">the HTTP client timeout, each fetch's deadline</param>
    /// <param name="clock">the feed's clock</param>
    internal MatchStatusDescriptions(ApiClient client, TimeSpan timeout, FeedClock clock)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(clock);
        _client = client;
        _lists = new Catalog<CultureInfo, IReadOnlyDictionary<long, string>>(
            "match status descriptions",
            Languages,
            RefreshAge,
            FetchListAsync,
            timeout,
            clock,
            () => client.IsClosed);
    }

    /// <summary>
    /// What the match status <paramref name="id"/> means in <paramref name="culture"/>, or null when the
    /// list does not say.
    /// </summary>
    internal ValueTask<string?> DescriptionAsync(
        long id,
        CultureInfo culture,
        Deadline? within = null,
        CancellationToken cancellation = default) =>
        _lists.FindAsync(
            culture,
            id,
            static (descriptions, wanted) =>
                descriptions.TryGetValue(wanted, out string? description) ? description : null,
            within,
            cancellation);

    /// <summary>
    /// Fetches the list of <paramref name="culture"/> unless it is held, for no reader: a failure backs off
    /// no read.
    /// </summary>
    internal Task PreloadAsync(CultureInfo culture, CancellationToken cancellation = default) =>
        _lists.PreloadAsync(culture, cancellation);

    /// <summary>
    /// Whether the list of <paramref name="culture"/> is held, however old: a read of it then waits for no
    /// fetch, unless the id is missing from it.
    /// </summary>
    internal bool Holds(CultureInfo culture) => _lists.Peek(culture) is not null;

    /// <summary>Drops every locale's list.</summary>
    internal void Clear() => _lists.Clear();

    internal CatalogHealth Health() => _lists.Health();

    /// <summary>For tests: what runs a background refresh in place of the catalog itself.</summary>
    internal Action<Func<Task>>? RunRefresh
    {
        set
        {
            _lists.RunRefresh = value;
        }
    }

    /// <summary>A locale's list; an empty one does not replace one with statuses in it, and counts as failed.</summary>
    private async Task<IReadOnlyDictionary<long, string>> FetchListAsync(
        CultureInfo locale,
        IReadOnlyDictionary<long, string>? previous,
        LoadScope scope)
    {
        match_status_descriptions answer = await CatalogFetch.ReadAsync(
            token => _client.GetMatchStatusDescriptionsCoreAsync(locale, token),
            scope.Token).ConfigureAwait(false);
        var descriptions = new Dictionary<long, string>();
        foreach (var status in answer.match_status)
        {
            if (status.description is not null)
                descriptions[status.id] = status.description;
        }

        // what is held now: a preload or a reload may have filled it since this fetch began
        int held = (_lists.Peek(locale) ?? previous)?.Count ?? 0;
        CatalogFetch.RefuseEmpty(
            descriptions.Count,
            held,
            "match status descriptions in " + locale.Name + ": an empty list does not replace one of " + held);
        return new ReadOnlyDictionary<long, string>(descriptions);
    }
}
