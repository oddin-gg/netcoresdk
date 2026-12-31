using System.Globalization;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>A player of the feed.</summary>
public interface IPlayer
{
    /// <summary>The id of the player.</summary>
    URN Id { get; }

    /// <summary>The names of the player by culture.</summary>
    IReadOnlyDictionary<CultureInfo, string> Names { get; }

    /// <summary>The full names of the player by culture; the value is null where the API has no full name.</summary>
    IReadOnlyDictionary<CultureInfo, string?> FullNames { get; }

    /// <summary>The sport ids of the player by culture.</summary>
    IReadOnlyDictionary<CultureInfo, string> SportIDs { get; }

    /// <summary>Whether the player is underage.</summary>
    UnderageStatus Underage { get; }

    /// <summary>The name of the player in the given culture.</summary>
    string? GetName(CultureInfo culture);

    /// <summary>The full name of the player in the given culture.</summary>
    string? GetFullName(CultureInfo culture);

    /// <summary>The sport id of the player in the given culture.</summary>
    string? GetSportID(CultureInfo culture);
}
