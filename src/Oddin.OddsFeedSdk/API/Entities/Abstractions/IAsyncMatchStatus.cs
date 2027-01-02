using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>
/// The same values as <see cref="IMatchStatus"/>, loaded without blocking a thread; an object the SDK
/// returns as <see cref="IMatchStatus"/> can be cast to it.
/// </summary>
public interface IAsyncMatchStatus
{
    /// <summary>The id of the winner of the match.</summary>
    Task<URN?> GetWinnerIdAsync(CancellationToken cancellationToken = default);

    /// <summary>The status of the match.</summary>
    Task<EventStatus> GetStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>The properties of the status.</summary>
    Task<IReadOnlyDictionary<string, object>> GetPropertiesAsync(CancellationToken cancellationToken = default);

    /// <summary>The scores of the periods of the match.</summary>
    Task<IEnumerable<IPeriodScore>?> GetPeriodScoresAsync(CancellationToken cancellationToken = default);

    /// <summary>The id of the match status.</summary>
    Task<int?> GetMatchStatusIdAsync(CancellationToken cancellationToken = default);

    /// <summary>The description of the match status.</summary>
    Task<ILocalizedNamedValue?> GetMatchStatusAsync(CancellationToken cancellationToken = default);

    /// <summary>The description of the match status in the given culture.</summary>
    Task<ILocalizedNamedValue?> GetMatchStatusAsync(
        CultureInfo culture,
        CancellationToken cancellationToken = default);

    /// <summary>The home score of the match.</summary>
    Task<double?> GetHomeScoreAsync(CancellationToken cancellationToken = default);

    /// <summary>The away score of the match.</summary>
    Task<double?> GetAwayScoreAsync(CancellationToken cancellationToken = default);

    /// <summary>Whether a scoreboard is available for the match.</summary>
    Task<bool> GetIsScoreboardAvailableAsync(CancellationToken cancellationToken = default);

    /// <summary>The scoreboard of the match.</summary>
    Task<IScoreboard?> GetScoreboardAsync(CancellationToken cancellationToken = default);
}
