using System.Globalization;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>The summary of a sport.</summary>
public interface ISportSummary
{
    /// <summary>The id of the sport.</summary>
    URN Id { get; }

    /// <summary>The old id of the sport.</summary>
    [Obsolete("Do not use this field, it will be removed in future.")]
    URN? RefId { get; }

    /// <summary>The names of the sport by culture.</summary>
    IReadOnlyDictionary<CultureInfo, string>? Names { get; }

    /// <summary>The name of the sport in the given culture.</summary>
    string? GetName(CultureInfo culture);
}
