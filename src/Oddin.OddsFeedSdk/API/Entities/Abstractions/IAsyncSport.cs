using System.Globalization;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>
/// The same values as <see cref="ISport"/>, loaded without blocking a thread; an object the SDK
/// returns as <see cref="ISport"/> can be cast to it.
/// </summary>
public interface IAsyncSport
{
    /// <summary>The names of the sport by culture.</summary>
    Task<IReadOnlyDictionary<CultureInfo, string>> GetNamesAsync(CancellationToken cancellationToken = default);

    /// <summary>The name of the sport in the given culture.</summary>
    Task<string?> GetNameAsync(CultureInfo culture, CancellationToken cancellationToken = default);

    /// <summary>The tournaments of the sport.</summary>
    Task<IEnumerable<ITournament>?> GetTournamentsAsync(CancellationToken cancellationToken = default);

    /// <summary>The path of the sport's icon.</summary>
    Task<string?> GetIconPathAsync(CancellationToken cancellationToken = default);
}
