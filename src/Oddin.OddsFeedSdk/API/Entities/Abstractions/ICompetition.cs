namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>A competition of the feed.</summary>
public interface ICompetition : ISportEvent
{
    /// <summary>The status of the competition.</summary>
    ICompetitionStatus Status { get; }

    /// <summary>The competitors of the competition.</summary>
    IEnumerable<ICompetitor> Competitors { get; }
}
