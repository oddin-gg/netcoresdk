namespace Oddin.OddsFeedSdk.AMQP.Enums;

/// <summary>How certain a bet settlement is.</summary>
public enum BetSettlementCertainty
{
    /// <summary>The settlement came from live scouting.</summary>
    LiveScouted = 1,

    /// <summary>The settlement is confirmed.</summary>
    Confirmed = 2,

    /// <summary>The certainty is unknown.</summary>
    Unknown = 0
}
