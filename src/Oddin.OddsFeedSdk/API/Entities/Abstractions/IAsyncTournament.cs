using System.Globalization;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>
/// The same values as <see cref="ITournament"/>, loaded without blocking a thread; an object the SDK
/// returns as <see cref="ITournament"/> can be cast to it.
/// </summary>
public interface IAsyncTournament
{
    /// <summary>The name of the tournament in the given culture.</summary>
    Task<string?> GetNameAsync(CultureInfo culture, CancellationToken cancellationToken = default);

    /// <summary>The id of the sport of the tournament.</summary>
    Task<URN?> GetSportIdAsync(CancellationToken cancellationToken = default);

    /// <summary>The sport of the tournament.</summary>
    Task<ISport?> GetSportAsync(CancellationToken cancellationToken = default);

    /// <summary>When the tournament is scheduled to start.</summary>
    Task<DateTime?> GetScheduledTimeAsync(CancellationToken cancellationToken = default);

    /// <summary>When the tournament is scheduled to end.</summary>
    Task<DateTime?> GetScheduledEndTimeAsync(CancellationToken cancellationToken = default);

    /// <summary>The path of the tournament's icon.</summary>
    Task<string?> GetIconPathAsync(CancellationToken cancellationToken = default);

    /// <summary>The competitors of the tournament.</summary>
    Task<IEnumerable<ICompetitor>?> GetCompetitorsAsync(CancellationToken cancellationToken = default);

    /// <summary>When the tournament starts.</summary>
    Task<DateTime?> GetStartDateAsync(CancellationToken cancellationToken = default);

    /// <summary>When the tournament ends.</summary>
    Task<DateTime?> GetEndDateAsync(CancellationToken cancellationToken = default);

    /// <summary>The risk tier of the tournament.</summary>
    Task<int?> GetRiskTierAsync(CancellationToken cancellationToken = default);
}
