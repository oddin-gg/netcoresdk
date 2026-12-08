using System.Collections.Generic;
using Oddin.OddsFeedSdk.API.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Managers.Abstractions;

namespace Oddin.OddsFeedSdk.Managers;

internal class HeroManager : IHeroManager
{
    private readonly IHeroesCache _heroesCache;

    public HeroManager(IHeroesCache heroesCache) => _heroesCache = heroesCache;

    public IReadOnlyCollection<IHero> GetHeroes() => _heroesCache.GetHeroes();

    public IHero GetHeroByKey(string key) => _heroesCache.GetHeroByKey(key);
}
