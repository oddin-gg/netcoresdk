using System.Globalization;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>A competitor of the feed.</summary>
public interface ICompetitor
{
    /// <summary>The id of the competitor.</summary>
    URN Id { get; }

    /// <summary>The old id of the competitor.</summary>
    [Obsolete("Do not use this field, it will be removed in future.")]
    URN? RefId { get; }

    /// <summary>The names of the competitor by culture.</summary>
    IReadOnlyDictionary<CultureInfo, string> Names { get; }

    /// <summary>The countries of the competitor by culture.</summary>
    IReadOnlyDictionary<CultureInfo, string> Countries { get; }

    /// <summary>The abbreviations of the competitor by culture.</summary>
    IReadOnlyDictionary<CultureInfo, string> Abbreviations { get; }

    /// <summary>Whether the competitor is virtual.</summary>
    bool? IsVirtual { get; }

    /// <summary>The country code of the competitor.</summary>
    string? CountryCode { get; }

    /// <summary>Whether the competitor is underage.</summary>
    string? Underage { get; }

    /// <summary>The short name of the competitor.</summary>
    string? ShortName => null;

    /// <summary>The path of the competitor's icon.</summary>
    string? IconPath { get; }

    /// <summary>The name of the competitor in the given culture.</summary>
    string? GetName(CultureInfo culture);

    /// <summary>The country of the competitor in the given culture.</summary>
    string? GetCountry(CultureInfo culture);

    /// <summary>The abbreviation of the competitor in the given culture.</summary>
    string? GetAbbreviation(CultureInfo culture);

    [Obsolete(
        "GetSportAsync() is deprecated, please use GetSports() instead. Method GetSportAsync() will be removed in the future.")]
    Task<ISport?> GetSportAsync();

    /// <summary>The sports of the competitor.</summary>
    IEnumerable<ISport>? GetSports();

    /// <summary>The players of the competitor; empty when it has none.</summary>
    IEnumerable<IPlayer> GetPlayers();
}

/// <summary>A competitor of a match, with the qualifier the match gives it.</summary>
public interface ITeamCompetitor : ICompetitor
{
    /// <summary>The qualifier of the competitor in the match, such as home or away.</summary>
    string? Qualifier { get; }
}
