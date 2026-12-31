using System.Diagnostics.CodeAnalysis;

namespace Oddin.OddsFeedSdk.AMQP.Enums;

/// <summary>The kind of a fixture change.</summary>
[SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores",
    Justification = "The public names from 1.1.39.")]
public enum FixtureChangeType
{
    /// <summary>A new fixture.</summary>
    NEW = 1,

    /// <summary>The date or time changed.</summary>
    DATE_TIME = 2,

    /// <summary>The fixture was cancelled.</summary>
    CANCELLED = 3,

    /// <summary>The format changed.</summary>
    FORMAT = 4,

    /// <summary>The coverage changed.</summary>
    COVERAGE = 5,

    /// <summary>The stream URL changed.</summary>
    STREAM_URL = 106
}
