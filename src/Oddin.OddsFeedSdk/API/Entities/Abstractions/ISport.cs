namespace Oddin.OddsFeedSdk.API.Entities.Abstractions;

/// <summary>A sport of the feed.</summary>
public interface ISport : ISportSummary
{
    /// <summary>The tournaments of the sport.</summary>
    IEnumerable<ITournament>? Tournaments { get; }

    /// <summary>The path of the sport's icon.</summary>
    string? IconPath { get; }
}
