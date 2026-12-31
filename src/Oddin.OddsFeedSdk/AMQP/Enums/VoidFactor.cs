namespace Oddin.OddsFeedSdk.AMQP.Enums;

/// <summary>The part of an outcome that is voided.</summary>
public enum VoidFactor
{
    /// <summary>Half of the stake is voided.</summary>
    Half = 0,

    /// <summary>The whole stake is voided.</summary>
    One = 1
}
