using System.Collections.ObjectModel;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.Internal.Rest;

namespace Oddin.OddsFeedSdk.Internal.Catalog;

/// <summary>
/// The Dota 2 heroes: one list, in no locale, fetched whole, refreshed after the refresh age and
/// served while a refresh runs and for as long as refreshes fail; see
/// <see cref="Catalog{TKey,TValue}"/>. A refresh replaces the list. A key missing from it fetches
/// nothing: the API serves the same list for up to an hour, so a fetch sooner finds no hero new
/// upstream. Safe for concurrent use.
/// </summary>
internal sealed class Heroes
{
    /// <summary>How old the list gets before a read refreshes it.</summary>
    internal static readonly TimeSpan RefreshAge = TimeSpan.FromHours(1);

    private readonly ApiClient _client;
    private readonly Catalog<Whole, Listed> _list;

    /// <param name="client">the REST client the fetches use</param>
    /// <param name="timeout">the HTTP client timeout, each fetch's deadline</param>
    /// <param name="clock">the feed's clock</param>
    internal Heroes(ApiClient client, TimeSpan timeout, FeedClock clock)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(clock);
        _client = client;
        _list = new Catalog<Whole, Listed>(
            "heroes",
            1,
            RefreshAge,
            FetchListAsync,
            timeout,
            clock,
            () => client.IsClosed);
    }

    /// <summary>Every hero, by id.</summary>
    internal ValueTask<IReadOnlyList<IHero>> AllAsync(
        Deadline? within = null,
        CancellationToken cancellation = default)
    {
        ValueTask<Listed> getting = _list.GetAsync(Whole.List, within, cancellation);
        if (getting.IsCompletedSuccessfully)
        {
#pragma warning disable VSTHRD103 // The value task has completed.
            return new ValueTask<IReadOnlyList<IHero>>(getting.Result.Heroes);
#pragma warning restore VSTHRD103
        }

        return new ValueTask<IReadOnlyList<IHero>>(AllAfterGetAsync(getting));
    }

    /// <summary>
    /// The hero with this key, or null when the list held does not have it. A key the list does not
    /// have fetches nothing.
    /// </summary>
    internal ValueTask<IHero?> HeroAsync(
        string key,
        Deadline? within = null,
        CancellationToken cancellation = default)
    {
        ValueTask<Listed> getting = _list.GetAsync(Whole.List, within, cancellation);
        if (getting.IsCompletedSuccessfully)
        {
#pragma warning disable VSTHRD103 // The value task has completed.
            return new ValueTask<IHero?>(HeroIn(getting.Result, key));
#pragma warning restore VSTHRD103
        }

        return new ValueTask<IHero?>(HeroAfterGetAsync(getting, key));
    }

    /// <summary>Fetches the list unless it is held, for no reader: a failure backs off no read.</summary>
    internal Task PreloadAsync(CancellationToken cancellation = default) =>
        _list.PreloadAsync(Whole.List, cancellation);

    /// <summary>Drops the list.</summary>
    internal void Clear() => _list.Clear();

    internal CatalogHealth Health() => _list.Health();

    /// <summary>For tests: what runs a background refresh in place of the catalog itself.</summary>
    internal Action<Func<Task>>? RunRefresh
    {
        set
        {
            _list.RunRefresh = value;
        }
    }

    private static ListedHero? HeroIn(Listed listed, string key) =>
        listed.ByKey.TryGetValue(key, out ListedHero? hero) ? hero : null;

    private static async Task<IReadOnlyList<IHero>> AllAfterGetAsync(ValueTask<Listed> getting) =>
        (await getting.ConfigureAwait(false)).Heroes;

    private static async Task<IHero?> HeroAfterGetAsync(ValueTask<Listed> getting, string key) =>
        HeroIn(await getting.ConfigureAwait(false), key);

    /// <summary>The list; an empty one does not replace one with heroes in it, and counts as failed.</summary>
    private async Task<Listed> FetchListAsync(Whole whole, Listed? previous, LoadScope scope)
    {
        heroes answer = await CatalogFetch.ReadAsync(
            token => _client.GetHeroesAsync(token),
            scope.Token).ConfigureAwait(false);
        var items = new List<ListedHero>();
        foreach (var hero in answer.hero)
        {
            // the key is what a hero is found by: one without it or with an empty one cannot be named,
            // as 1.1.39 left it out of its lookup by key
            if (!string.IsNullOrEmpty(hero.key))
            {
                items.Add(new ListedHero(
                    hero.id,
                    hero.name ?? "",
                    hero.key,
                    hero.icon_path));
            }
        }

        // what is held now: a preload may have filled it since this fetch began
        int held = (_list.Peek(whole) ?? previous)?.Heroes.Count ?? 0;
        CatalogFetch.RefuseEmpty(
            items.Count,
            held,
            "heroes: an empty list does not replace one of " + held);
        // two with one id stay in the order they were sent, as Java's sort leaves them
        ListedHero[] sorted = [.. items.OrderBy(static hero => hero.Id)];
        var byKey = new Dictionary<string, ListedHero>();
        foreach (ListedHero hero in sorted)
            byKey.TryAdd(hero.Key, hero);
        return new Listed(Array.AsReadOnly<IHero>(sorted), new ReadOnlyDictionary<string, ListedHero>(byKey));
    }

    /// <summary>The one key of the one list.</summary>
    private enum Whole
    {
        List,
    }

    /// <summary>The list in id order, and by key.</summary>
    private sealed record Listed(IReadOnlyList<IHero> Heroes, IReadOnlyDictionary<string, ListedHero> ByKey);
}
