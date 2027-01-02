using System.Globalization;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>
/// The same values as <see cref="IPlayer"/>, loaded without blocking a thread; an object the SDK
/// returns as <see cref="IPlayer"/> can be cast to it.
/// </summary>
public interface IAsyncPlayer
{
    /// <summary>The names of the player by culture.</summary>
    Task<IReadOnlyDictionary<CultureInfo, string>> GetNamesAsync(CancellationToken cancellationToken = default);

    /// <summary>The full names of the player by culture; the value is null where the API has no full name.</summary>
    Task<IReadOnlyDictionary<CultureInfo, string?>> GetFullNamesAsync(
        CancellationToken cancellationToken = default);

    /// <summary>The sport ids of the player by culture.</summary>
    Task<IReadOnlyDictionary<CultureInfo, string>> GetSportIDsAsync(CancellationToken cancellationToken = default);

    /// <summary>Whether the player is underage.</summary>
    Task<UnderageStatus> GetUnderageAsync(CancellationToken cancellationToken = default);

    /// <summary>The name of the player in the given culture.</summary>
    Task<string?> GetNameAsync(CultureInfo culture, CancellationToken cancellationToken = default);

    /// <summary>The full name of the player in the given culture.</summary>
    Task<string?> GetFullNameAsync(CultureInfo culture, CancellationToken cancellationToken = default);

    /// <summary>The sport id of the player in the given culture.</summary>
    Task<string?> GetSportIDAsync(CultureInfo culture, CancellationToken cancellationToken = default);
}
