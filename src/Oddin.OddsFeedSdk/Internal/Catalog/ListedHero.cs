using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Catalog;

/// <summary>
/// A Dota 2 hero, as the API lists it; the client's <see cref="IHero"/> as it is. Immutable.
/// </summary>
/// <param name="Id">the hero's id</param>
/// <param name="Name">its name</param>
/// <param name="Key">the key market specifiers use to name the hero</param>
/// <param name="IconPath">the full URL of the icon, or null</param>
internal sealed record ListedHero(long Id, string Name, string Key, string? IconPath) : IHero;
