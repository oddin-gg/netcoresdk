using System.Globalization;
using Oddin.OddsFeedSdk.Configuration.Abstractions;

namespace Oddin.OddsFeedSdk.Tests.Configuration;

/// <summary>A foreign configuration, as a client may implement one.</summary>
internal class TestFeedConfiguration : IFeedConfiguration
{
    public string AccessToken { get; init; } = "token";

    public CultureInfo DefaultLocale { get; init; } = CultureInfo.GetCultureInfo("en");

    public int MaxInactivitySeconds { get; init; } = 20;

    public int MaxRecoveryExecutionMinutes { get; init; } = 360;

    public int? NodeId { get; init; }

    public ExceptionHandlingStrategy ExceptionHandlingStrategy { get; init; } = ExceptionHandlingStrategy.THROW;

    public string Host { get; init; } = "mq.invalid";

    public int Port { get; init; } = 5671;

    public bool UseSsl { get; init; } = true;

    public string ApiHost { get; init; } = "api.invalid";

    public bool UseApiSsl { get; init; } = true;

    public int HttpClientTimeout { get; init; } = 30;

    public int InitialSnapshotTimeInMinutes { get; init; }
}

/// <summary>A foreign configuration that also carries the options new in 2.0.</summary>
internal sealed class TestFeedOptionsConfiguration : TestFeedConfiguration, IFeedOptionsConfiguration
{
    public FeedOptions Options { get; init; } = new();
}
