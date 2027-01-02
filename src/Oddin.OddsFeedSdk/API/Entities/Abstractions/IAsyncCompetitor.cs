using System.Globalization;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>
/// The same values as <see cref="ICompetitor"/>, loaded without blocking a thread; an object the SDK
/// returns as <see cref="ICompetitor"/> can be cast to it.
/// </summary>
public interface IAsyncCompetitor
{
    /// <summary>The names of the competitor by culture.</summary>
    Task<IReadOnlyDictionary<CultureInfo, string>> GetNamesAsync(CancellationToken cancellationToken = default);

    /// <summary>The countries of the competitor by culture.</summary>
    Task<IReadOnlyDictionary<CultureInfo, string>> GetCountriesAsync(CancellationToken cancellationToken = default);

    /// <summary>The abbreviations of the competitor by culture.</summary>
    Task<IReadOnlyDictionary<CultureInfo, string>> GetAbbreviationsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>Whether the competitor is virtual.</summary>
    Task<bool?> GetIsVirtualAsync(CancellationToken cancellationToken = default);

    /// <summary>The country code of the competitor.</summary>
    Task<string?> GetCountryCodeAsync(CancellationToken cancellationToken = default);

    /// <summary>Whether the competitor is underage.</summary>
    Task<string?> GetUnderageAsync(CancellationToken cancellationToken = default);

    /// <summary>The path of the competitor's icon.</summary>
    Task<string?> GetIconPathAsync(CancellationToken cancellationToken = default);

    /// <summary>The name of the competitor in the given culture.</summary>
    Task<string?> GetNameAsync(CultureInfo culture, CancellationToken cancellationToken = default);

    /// <summary>The country of the competitor in the given culture.</summary>
    Task<string?> GetCountryAsync(CultureInfo culture, CancellationToken cancellationToken = default);

    /// <summary>The abbreviation of the competitor in the given culture.</summary>
    Task<string?> GetAbbreviationAsync(CultureInfo culture, CancellationToken cancellationToken = default);

    /// <summary>The sports of the competitor.</summary>
    Task<IEnumerable<ISport>?> GetSportsAsync(CancellationToken cancellationToken = default);

    /// <summary>The players of the competitor; empty when it has none.</summary>
    Task<IEnumerable<IPlayer>> GetPlayersAsync(CancellationToken cancellationToken = default);
}
