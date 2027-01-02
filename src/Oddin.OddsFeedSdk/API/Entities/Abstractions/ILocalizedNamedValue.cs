using System.Globalization;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>A named value with its descriptions by culture.</summary>
public interface ILocalizedNamedValue : INamedValue
{
    /// <summary>The descriptions of the value by culture.</summary>
    IReadOnlyDictionary<CultureInfo, string> Descriptions { get; }

    /// <summary>The description of the value in the given culture.</summary>
    string? GetDescription(CultureInfo culture);
}
