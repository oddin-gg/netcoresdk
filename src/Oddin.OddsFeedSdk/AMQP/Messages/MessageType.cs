using System.Diagnostics.CodeAnalysis;

namespace Oddin.OddsFeedSdk.AMQP.Messages;

/// <summary>The type of a feed message.</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores",
    Justification = "The public names from 1.1.39.")]
public enum MessageType
{
    /// <summary>An unknown message type.</summary>
    UNKNOWN = 0,

    /// <summary>A producer went down.</summary>
    PRODUCER_DOWN = 1,

    /// <summary>A snapshot is complete.</summary>
    SNAPSHOT_COMPLETE = 2,

    /// <summary>An alive message.</summary>
    ALIVE = 3,

    /// <summary>A fixture change.</summary>
    FIXTURE_CHANGE = 4,

    /// <summary>A bet stop.</summary>
    BET_STOP = 5,

    /// <summary>A bet cancel.</summary>
    BET_CANCEL = 6,

    /// <summary>A rollback of a bet cancel.</summary>
    ROLLBACK_BET_CANCEL = 7,

    /// <summary>A bet settlement.</summary>
    BET_SETTLEMENT = 8,

    /// <summary>A rollback of a bet settlement.</summary>
    ROLLBACK_BET_SETTLEMENT = 9,

    /// <summary>An odds change.</summary>
    ODDS_CHANGE = 10
}
