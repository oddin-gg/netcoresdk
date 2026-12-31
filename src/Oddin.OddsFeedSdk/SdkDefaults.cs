using System.Diagnostics.CodeAnalysis;
using Oddin.OddsFeedSdk.Configuration.Abstractions;

namespace Oddin.OddsFeedSdk;

/// <summary>The defaults of the feed's hosts, ports and timeouts.</summary>
public static class SdkDefaults
{
    /// <summary>The default broker port.</summary>
    public const int DefaultPort = 5672;

    /// <summary>The id of an unknown producer.</summary>
    public const int UnknownProducerId = 99;

    /// <summary>The stateful recovery window in minutes.</summary>
    public const int StatefulRecoveryWindowInMinutes = 4320;

    /// <summary>The least HTTP client timeout, in seconds.</summary>
    public const int MinHttpClientTimeout = 10;

    /// <summary>The most HTTP client timeout, in seconds.</summary>
    public const int MaxHttpClientTimeout = 60;

    /// <summary>The default HTTP client timeout, in seconds.</summary>
    public const int DefaultHttpClientTimeout = 30;

    /// <summary>The production broker host of the default region.</summary>
    [Obsolete("ProductionHost is deprecated, please use GetProductionHost() instead.")]
    public static readonly string ProductionHost = GetProductionHost();

    /// <summary>The production API host of the default region.</summary>
    [Obsolete("ProductionApiHost is deprecated, please use GetProductionApiHost() instead.")]
    public static readonly string ProductionApiHost = GetProductionApiHost();

    /// <summary>The integration broker host of the default region.</summary>
    [Obsolete("IntegrationHost is deprecated, please use GetIntegrationHost() instead.")]
    public static readonly string IntegrationHost = GetIntegrationHost();

    /// <summary>The integration API host of the default region.</summary>
    [Obsolete("IntegrationApiHost is deprecated, please use GetIntegrationApiHost() instead.")]
    public static readonly string IntegrationApiHost = GetIntegrationApiHost();

    /// <summary>The test broker host of the default region.</summary>
    [Obsolete("TestHost is deprecated, please use GetTestHost() instead.")]
    public static readonly string TestHost = GetTestHost();

    /// <summary>The test API host of the default region.</summary>
    [Obsolete("TestApiHost is deprecated, please use GetTestApiHost() instead.")]
    public static readonly string TestApiHost = GetTestApiHost();

    /// <summary>The default maximum recovery execution time, in minutes.</summary>
    [SuppressMessage("Design", "CA2211:Non-constant fields should not be visible",
        Justification = "The public mutable defaults of 1.1.39, read at Build().")]
    public static int MaxRecoveryExecutionMinutes = 360;

    /// <summary>The default maximum inactivity, in seconds.</summary>
    [SuppressMessage("Design", "CA2211:Non-constant fields should not be visible",
        Justification = "The public mutable defaults of 1.1.39, read at Build().")]
    public static int MaxInactivitySeconds = 20;

    /// <summary>The production broker host of the given region.</summary>
    public static string GetProductionHost(string region = Region.DEFAULT) => "mq." + region + "oddin.gg";

    /// <summary>The production API host of the given region.</summary>
    public static string GetProductionApiHost(string region = Region.DEFAULT) => "api-mq." + region + "oddin.gg";

    /// <summary>The integration broker host of the given region.</summary>
    public static string GetIntegrationHost(string region = Region.DEFAULT) => "mq.integration." + region + "oddin.gg";

    /// <summary>The integration API host of the given region.</summary>
    public static string GetIntegrationApiHost(string region = Region.DEFAULT) =>
        "api-mq.integration." + region + "oddin.gg";

    /// <summary>The test broker host of the given region.</summary>
    public static string GetTestHost(string region = Region.DEFAULT) => "mq-test.integration." + region + "oddin.dev";

    /// <summary>The test API host of the given region.</summary>
    public static string GetTestApiHost(string region = Region.DEFAULT) =>
        "api-mq-test.integration." + region + "oddin.dev";
}
