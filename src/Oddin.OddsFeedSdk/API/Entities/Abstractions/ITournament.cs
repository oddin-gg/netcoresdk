namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>A tournament of the feed.</summary>
public interface ITournament : ISportEvent
{
    /// <summary>The path of the tournament's icon.</summary>
    string? IconPath { get; }

    /// <summary>The competitors of the tournament.</summary>
    IEnumerable<ICompetitor>? GetCompetitors();

    /// <summary>When the tournament ends.</summary>
    DateTime? GetEndDate();

    /// <summary>When the tournament starts.</summary>
    DateTime? GetStartDate();

    /// <summary>The risk tier of the tournament.</summary>
    int? RiskTier();
}
