using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>A match of the feed.</summary>
public interface IMatch : ISportEvent
{
    /// <summary>The id of the sport of the match.</summary>
    URN? SportId { get; }

    /// <summary>Whether live odds are available for the match.</summary>
    LiveOddsAvailability? LiveOddsAvailability { get; }

    /// <summary>The status of the match.</summary>
    IMatchStatus Status { get; }

    /// <summary>The competitors of the match.</summary>
    IEnumerable<ITeamCompetitor> Competitors { get; }

    /// <summary>The home competitor of the match.</summary>
    ITeamCompetitor? HomeCompetitor { get; }

    /// <summary>The away competitor of the match.</summary>
    ITeamCompetitor? AwayCompetitor { get; }

    /// <summary>The tournament of the match.</summary>
    ITournament? Tournament { get; }

    /// <summary>The fixture of the match.</summary>
    IFixture Fixture { get; }

    /// <summary>The format of the sport of the match.</summary>
    SportFormat? SportFormat { get; }

    /// <summary>The extra information of the match.</summary>
    IDictionary<string, string>? ExtraInfo { get; }
}
