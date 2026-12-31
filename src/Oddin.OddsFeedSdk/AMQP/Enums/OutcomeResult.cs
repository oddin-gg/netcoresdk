namespace Oddin.OddsFeedSdk.AMQP.Enums;

/// <summary>The result of an outcome.</summary>
public enum OutcomeResult
{
    /// <summary>The outcome lost.</summary>
    Lost = 0,

    /// <summary>The outcome won.</summary>
    Won = 1,

    /// <summary>The outcome is not decided yet.</summary>
    UndecidedYet = 2
}
