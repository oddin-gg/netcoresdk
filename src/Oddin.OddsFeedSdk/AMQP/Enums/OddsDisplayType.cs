using System.Diagnostics.CodeAnalysis;

namespace Oddin.OddsFeedSdk.AMQP.Enums;

/// <summary>The way odds are displayed.</summary>
[SuppressMessage("Naming", "CA1720:Identifier contains type name",
    Justification = "The public name from 1.1.39.")]
public enum OddsDisplayType
{
    /// <summary>Decimal odds.</summary>
    Decimal = 0,

    /// <summary>American odds.</summary>
    American = 1
}
