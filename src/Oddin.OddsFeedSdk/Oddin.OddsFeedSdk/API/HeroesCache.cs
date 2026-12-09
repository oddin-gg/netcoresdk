using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.API.Abstractions;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.API;

// One global list of heroes (no language), fetched on first use and refreshed at most once an hour,
// the API caches it for that long. A fetch that fails or returns no heroes keeps the list already held.
internal class HeroesCache : IHeroesCache
{
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(1);
    internal static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);

    private static readonly ILogger _log = SdkLoggerFactory.GetLogger(typeof(HeroesCache));

    private readonly IHeroesApiClient _apiClient;
    private readonly Func<DateTime> _utcNow;
    private readonly object _lock = new();

    // Never changed after it is built, a refresh swaps it; callers get this read-only view.
    private ReadOnlyCollection<IHero> _heroes = new List<IHero>().AsReadOnly();
    private IReadOnlyDictionary<string, IHero> _heroesByKey = new Dictionary<string, IHero>();
    private DateTime _nextLoad = DateTime.MinValue;

    public HeroesCache(IHeroesApiClient apiClient)
        : this(apiClient, () => DateTime.UtcNow)
    {
    }

    internal HeroesCache(IHeroesApiClient apiClient, Func<DateTime> utcNow)
    {
        _apiClient = apiClient;
        _utcNow = utcNow;
    }

    public IReadOnlyCollection<IHero> GetHeroes()
    {
        lock (_lock)
        {
            RefreshIfDue();
            return _heroes;
        }
    }

    public IHero GetHeroByKey(string key)
    {
        if (key is null)
            return null;

        lock (_lock)
        {
            RefreshIfDue();
            return _heroesByKey.TryGetValue(key, out var hero) ? hero : null;
        }
    }

    private void RefreshIfDue()
    {
        if (_utcNow() < _nextLoad)
            return;

        var loaded = Load();

        // Read after the request: a slow failing request must not eat into the hold-off.
        var now = _utcNow();
        if (loaded is null)
        {
            _nextLoad = now + RetryInterval;
            return;
        }

        _heroes = loaded.AsReadOnly();
        _heroesByKey = loaded
            .Where(hero => string.IsNullOrEmpty(hero.Key) == false)
            .GroupBy(hero => hero.Key)
            .ToDictionary(group => group.Key, group => group.First());
        _nextLoad = now + RefreshInterval;
    }

    private List<IHero> Load()
    {
        HeroesModel model;
        try
        {
            model = _apiClient
                .GetHeroesAsync()
                .ConfigureAwait(false)
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception e)
        {
            _log.LogError($"Unable to get heroes from api {e}");
            return null;
        }

        if (model is { response_codeSpecified: true } && model.response_code != ResponseCode.OK)
        {
            _log.LogWarning($"The api answered the heroes with {model.response_code}, keeping the list already loaded");
            return null;
        }

        var heroes = model?.heroes?
            .Where(hero => hero is not null)
            .Select(hero => (IHero)new Hero(hero.id, hero.name, hero.key, hero.icon_path))
            .ToList();

        if (heroes is null || heroes.Count == 0)
        {
            _log.LogWarning("The api returned no heroes, keeping the list already loaded");
            return null;
        }

        return heroes;
    }
}
