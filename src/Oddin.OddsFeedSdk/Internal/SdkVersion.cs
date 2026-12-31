using System.Reflection;

namespace Oddin.OddsFeedSdk.Internal;

/// <summary>The SDK's version, as the API is told it.</summary>
internal static class SdkVersion
{
    private static readonly string VersionValue = WithoutBuild(
        typeof(SdkVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    private static readonly string UserAgentValue =
        "oddin-netcoresdk/" + VersionValue + " (.NET " + Environment.Version + ")";

    /// <summary>The assembly's informational version without the part after '+'.</summary>
    internal static string Version => VersionValue;

    /// <summary>The HTTP User-Agent: oddin-netcoresdk/2.0.0-dev (.NET 10.0.0).</summary>
    internal static string UserAgent => UserAgentValue;

    internal static string WithoutBuild(string? informational)
    {
        if (string.IsNullOrWhiteSpace(informational))
            return "0.0.0-dev";
        var plus = informational.IndexOf('+');
        return plus >= 0 ? informational[..plus] : informational;
    }
}
