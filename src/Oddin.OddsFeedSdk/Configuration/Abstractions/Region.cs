using System.Diagnostics.CodeAnalysis;

namespace Oddin.OddsFeedSdk.Configuration.Abstractions;

/// <summary>The region whose hosts the feed connects to.</summary>
public static class Region
{
    /// <summary>The default region, whose part of a host name is empty.</summary>
    public const string DEFAULT = "";

    /// <summary>The Asia Pacific (Singapore) region.</summary>
    [SuppressMessage("Naming", "CA1707:Identifiers should not contain underscores",
        Justification = "The public name from 1.1.39.")]
    public const string AP_SOUTHEAST_1 = "ap-southeast-1.";
}
