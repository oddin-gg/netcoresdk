using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>
/// The same values as <see cref="IMatch"/>, loaded without blocking a thread; an object the SDK
/// returns as <see cref="IMatch"/> can be cast to it.
/// </summary>
public interface IAsyncMatch
{
    /// <summary>The name of the match in the given culture.</summary>
    Task<string?> GetNameAsync(CultureInfo culture, CancellationToken cancellationToken = default);

    /// <summary>The id of the sport of the match.</summary>
    Task<URN?> GetSportIdAsync(CancellationToken cancellationToken = default);

    /// <summary>The sport of the match.</summary>
    Task<ISport?> GetSportAsync(CancellationToken cancellationToken = default);

    /// <summary>When the match is scheduled to start.</summary>
    Task<DateTime?> GetScheduledTimeAsync(CancellationToken cancellationToken = default);

    /// <summary>When the match is scheduled to end.</summary>
    Task<DateTime?> GetScheduledEndTimeAsync(CancellationToken cancellationToken = default);

    /// <summary>Whether live odds are available for the match.</summary>
    Task<LiveOddsAvailability?> GetLiveOddsAvailabilityAsync(CancellationToken cancellationToken = default);

    /// <summary>The competitors of the match.</summary>
    Task<IEnumerable<ITeamCompetitor>> GetCompetitorsAsync(CancellationToken cancellationToken = default);

    /// <summary>The home competitor of the match.</summary>
    Task<ITeamCompetitor?> GetHomeCompetitorAsync(CancellationToken cancellationToken = default);

    /// <summary>The away competitor of the match.</summary>
    Task<ITeamCompetitor?> GetAwayCompetitorAsync(CancellationToken cancellationToken = default);

    /// <summary>The tournament of the match.</summary>
    Task<ITournament?> GetTournamentAsync(CancellationToken cancellationToken = default);

    /// <summary>The format of the sport of the match.</summary>
    Task<SportFormat?> GetSportFormatAsync(CancellationToken cancellationToken = default);

    /// <summary>The extra information of the match.</summary>
    Task<IDictionary<string, string>?> GetExtraInfoAsync(CancellationToken cancellationToken = default);
}
