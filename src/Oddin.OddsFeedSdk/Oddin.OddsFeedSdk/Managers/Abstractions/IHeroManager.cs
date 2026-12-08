using System.Collections.Generic;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.Managers.Abstractions;

/// <summary>
///     The Dota 2 heroes. Market specifiers name a hero only by its key (e.g. hero=pudge); this maps the key to the
///     name and the icon. The list is global (no language) and is loaded once and refreshed at most hourly.
/// </summary>
public interface IHeroManager
{
    /// <summary>All heroes; an empty collection when the list could not be loaded yet.</summary>
    IReadOnlyCollection<IHero> GetHeroes();

    /// <summary>The hero with the given key, or null when the key is unknown. Never throws.</summary>
    IHero GetHeroByKey(string key);
}
