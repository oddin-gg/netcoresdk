using Oddin.OddsFeedSdk.API.Entities.Abstractions;

namespace Oddin.OddsFeedSdk.Managers.Abstractions;

/// <summary>
/// The same values as <see cref="IHeroManager"/>, loaded without blocking a thread; an object the SDK
/// returns as <see cref="IHeroManager"/> can be cast to it.
/// </summary>
public interface IAsyncHeroManager
{
    /// <summary>All heroes; an empty collection when the list could not be loaded yet.</summary>
    Task<IReadOnlyCollection<IHero>> GetHeroesAsync(CancellationToken cancellationToken = default);

    /// <summary>The hero with the given key, or null when the key is unknown.</summary>
    Task<IHero?> GetHeroByKeyAsync(string key, CancellationToken cancellationToken = default);
}
