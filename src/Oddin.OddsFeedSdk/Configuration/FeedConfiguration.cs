using System.Globalization;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Configuration;

namespace Oddin.OddsFeedSdk.Configuration;

internal class FeedConfiguration : IFeedConfiguration, IFeedOptionsConfiguration
{
    public FeedConfiguration(
        string accessToken,
        CultureInfo defaultLocale,
        string host,
        int port,
        string apiHost,
        bool useSsl,
        bool useApiSsl,
        int maxInactivitySeconds,
        int maxRecoveryExecutionMinutes,
        int? nodeId,
        ExceptionHandlingStrategy exceptionHandlingStrategy,
        int httpClientTimeout,
        int initialSnapshotTimeInMinutes,
        FeedOptions options)
    {
        if (httpClientTimeout is < SdkDefaults.MinHttpClientTimeout or > SdkDefaults.MaxHttpClientTimeout)
            throw new ArgumentOutOfRangeException(nameof(httpClientTimeout));

        AccessToken = accessToken;
        DefaultLocale = defaultLocale;
        Host = host;
        Port = port;
        UseSsl = useSsl;
        ApiHost = apiHost;
        UseApiSsl = useApiSsl;
        MaxInactivitySeconds = maxInactivitySeconds;
        MaxRecoveryExecutionMinutes = maxRecoveryExecutionMinutes;
        NodeId = nodeId;
        ExceptionHandlingStrategy = exceptionHandlingStrategy;
        HttpClientTimeout = httpClientTimeout;
        InitialSnapshotTimeInMinutes = initialSnapshotTimeInMinutes;
        Options = options;
        Options = FeedSettings.From(this).Options;
    }

    // General properties
    public ExceptionHandlingStrategy ExceptionHandlingStrategy { get; }
    public CultureInfo DefaultLocale { get; }

    // Hosting properties
    public string AccessToken { get; }
    public int? NodeId { get; }
    public string ApiHost { get; }
    public string Host { get; }
    public int Port { get; }
    public bool UseSsl { get; }
    public bool UseApiSsl { get; }

    // Recovery properties
    public int MaxRecoveryExecutionMinutes { get; }
    public int MaxInactivitySeconds { get; }
    public int HttpClientTimeout { get; }
    public int InitialSnapshotTimeInMinutes { get; }

    // Options new in 2.0
    public FeedOptions Options { get; private set; }

    /// <summary>Never holds the access token.</summary>
    public override string ToString() =>
        $"FeedConfiguration {{ Host = {Host}, ApiHost = {ApiHost}, Port = {Port}, DefaultLocale = {DefaultLocale}, ExceptionHandlingStrategy = {ExceptionHandlingStrategy}, NodeId = {NodeId}, HttpClientTimeout = {HttpClientTimeout}, InitialSnapshotTimeInMinutes = {InitialSnapshotTimeInMinutes}, MaxInactivitySeconds = {MaxInactivitySeconds}, MaxRecoveryExecutionMinutes = {MaxRecoveryExecutionMinutes} }}";
}
