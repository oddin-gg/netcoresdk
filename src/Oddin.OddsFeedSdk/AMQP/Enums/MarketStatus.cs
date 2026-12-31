using System.Diagnostics.CodeAnalysis;

namespace Oddin.OddsFeedSdk.AMQP.Enums;

/// <summary>The status of a market.</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores",
    Justification = "The public name from 1.1.39.")]
public enum MarketStatus
{
    /// <summary>The market is active.</summary>
    ACTIVE = 1,

    /// <summary>The market is deactivated.</summary>
    DEACTIVATED = 0,

    /// <summary>The market is inactive.</summary>
    // This field is deprecated, please use DEACTIVATED
    INACTIVE = DEACTIVATED,

    /// <summary>The market is suspended.</summary>
    SUSPENDED = -1,

    /// <summary>The market was handed over.</summary>
    HANDED_OVER = -2,

    /// <summary>The market is settled.</summary>
    SETTLED = -3,

    /// <summary>The market is cancelled.</summary>
    CANCELLED = -4
}
