using System.Diagnostics.CodeAnalysis;

namespace Oddin.OddsFeedSdk.AMQP.Enums;

/// <summary>Whether live odds are available for an event.</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores",
    Justification = "The public names from 1.1.39.")]
public enum LiveOddsAvailability
{
    /// <summary>Live odds are not available.</summary>
    NOT_AVAILABLE = 0,

    /// <summary>Live odds are available.</summary>
    AVAILABLE = 1
}
