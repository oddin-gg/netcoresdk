using System.Globalization;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>A sport event of the feed.</summary>
public interface ISportEvent
{
    /// <summary>The id of the sport event.</summary>
    URN Id { get; }

    /// <summary>The old id of the sport event.</summary>
    [Obsolete("Do not use this field, it will be removed in future.")]
    URN? RefId { get; }

    /// <summary>The name of the sport event in the given culture.</summary>
    Task<string?> GetNameAsync(CultureInfo culture);

    /// <summary>The id of the sport of the event.</summary>
    Task<URN?> GetSportIdAsync();

    /// <summary>The sport of the event.</summary>
    Task<ISport?> GetSportAsync();

    /// <summary>When the event is scheduled to start.</summary>
    Task<DateTime?> GetScheduledTimeAsync();

    /// <summary>When the event is scheduled to end.</summary>
    Task<DateTime?> GetScheduledEndTimeAsync();
}
