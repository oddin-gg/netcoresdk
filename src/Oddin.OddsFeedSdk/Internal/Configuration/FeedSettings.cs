using System.Globalization;
using Oddin.OddsFeedSdk.Configuration.Abstractions;

namespace Oddin.OddsFeedSdk.Internal.Configuration;

/// <summary>What the SDK works with, made from a configuration with every computed value filled in.</summary>
internal sealed record FeedSettings(
    string AccessToken,
    CultureInfo DefaultLocale,
    ExceptionHandlingStrategy ExceptionHandlingStrategy,
    string Host,
    string ApiHost,
    int Port,
    bool UseSsl,
    bool UseApiSsl,
    int? NodeId,
    TimeSpan HttpClientTimeout,
    int MaxInactivitySeconds,
    int MaxRecoveryExecutionMinutes,
    int? RaisedMaxRecoveryExecutionMinutes,
    TimeSpan? InitialSnapshotInterval,
    FeedOptions Options)
{
    internal TimeSpan MaxInactivity => TimeSpan.FromSeconds(MaxInactivitySeconds);

    internal TimeSpan MaxRecoveryTime => TimeSpan.FromMinutes(MaxRecoveryExecutionMinutes);

    /// <summary>How long a close waits for the feed's threads together.</summary>
    internal TimeSpan ShutdownTimeout => Options.ShutdownTimeout;

    /// <summary>Makes the settings from a configuration, checking every value and filling in the computed ones.</summary>
    internal static FeedSettings From(IFeedConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var accessToken = AccessTokens.Validate(configuration.AccessToken);
        var defaultLocale = configuration.DefaultLocale
            ?? throw new ArgumentException("Default locale must not be null", nameof(configuration));
        if (string.IsNullOrEmpty(defaultLocale.Name))
            throw new ArgumentException("Default locale must name a language", nameof(configuration));
        var host = configuration.Host
            ?? throw new ArgumentException("Host must not be null", nameof(configuration));
        var apiHost = configuration.ApiHost
            ?? throw new ArgumentException("API host must not be null", nameof(configuration));

        var httpClientTimeoutSeconds = configuration.HttpClientTimeout;
        if (httpClientTimeoutSeconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(configuration),
                $"HTTP client timeout must be positive, was {httpClientTimeoutSeconds}");
        var httpClientTimeout = TimeSpan.FromSeconds(httpClientTimeoutSeconds);

        var maxInactivitySeconds = configuration.MaxInactivitySeconds;
        if (maxInactivitySeconds <= FeedOptionDefaults.AliveIntervalSeconds)
            throw new ArgumentException(
                $"maximum inactivity must be more than the {FeedOptionDefaults.AliveIntervalSeconds} seconds between a producer's alives, was {maxInactivitySeconds}",
                nameof(configuration));

        var configuredMaxRecovery = configuration.MaxRecoveryExecutionMinutes;
        int maxRecoveryExecutionMinutes;
        int? raisedMaxRecoveryExecutionMinutes;
        if (configuredMaxRecovery < FeedOptionDefaults.MaxRecoveryExecutionMinutes)
        {
            maxRecoveryExecutionMinutes = FeedOptionDefaults.MaxRecoveryExecutionMinutes;
            raisedMaxRecoveryExecutionMinutes = configuredMaxRecovery;
        }
        else
        {
            maxRecoveryExecutionMinutes = configuredMaxRecovery;
            raisedMaxRecoveryExecutionMinutes = null;
        }

        var initialSnapshotMinutes = configuration.InitialSnapshotTimeInMinutes;
        if (initialSnapshotMinutes < 0)
            throw new ArgumentException(
                $"initial snapshot time in minutes must not be negative, was {initialSnapshotMinutes}",
                nameof(configuration));
        var initialSnapshotInterval = initialSnapshotMinutes == 0
            ? (TimeSpan?)null
            : TimeSpan.FromMinutes(initialSnapshotMinutes);

        var nodeId = configuration.NodeId;
        if (nodeId < 0)
            throw new ArgumentException($"Sdk Node Id is {nodeId}: only positive numbers are allowed",
                nameof(configuration));

        var options = configuration is IFeedOptionsConfiguration optionsConfiguration
            ? optionsConfiguration.Options
              ?? throw new ArgumentException("The options of the configuration must not be null",
                  nameof(configuration))
            : new FeedOptions();

        var startupTimeout = options.StartupTimeout ?? TimeSpan.FromTicks(httpClientTimeout.Ticks * FeedOptionDefaults.StartupTimeouts);
        var leastStallLimit = LeastStallLimit(httpClientTimeout);
        var defaultStallLimit = StallLimitFor(httpClientTimeout);
        var callbackStallLimit = options.CallbackStallLimit is { } callback
            ? StallLimit(callback, httpClientTimeout, leastStallLimit, "callback stall limit")
            : defaultStallLimit;
        var queueStallLimit = options.QueueStallLimit is { } queue
            ? StallLimit(queue, httpClientTimeout, leastStallLimit, "queue stall limit")
            : defaultStallLimit;
        var timelyMessageAge = TimelyMessageAge(options);

        var computedOptions = options with
        {
            StartupTimeout = startupTimeout,
            CallbackStallLimit = callbackStallLimit,
            QueueStallLimit = queueStallLimit,
            TimelyMessageAge = timelyMessageAge
        };

        return new FeedSettings(
            accessToken,
            defaultLocale,
            configuration.ExceptionHandlingStrategy,
            host,
            apiHost,
            configuration.Port,
            configuration.UseSsl,
            configuration.UseApiSsl,
            nodeId,
            httpClientTimeout,
            maxInactivitySeconds,
            maxRecoveryExecutionMinutes,
            raisedMaxRecoveryExecutionMinutes,
            initialSnapshotInterval,
            computedOptions);
    }

    /// <summary>The longest the SDK itself waits for the API in one getter, with an HTTP timeout of <paramref name="httpTimeout"/>.</summary>
    private static TimeSpan LongestApiWait(TimeSpan httpTimeout) =>
        (httpTimeout + FeedOptionDefaults.LoadMargin) * 2 + FeedOptionDefaults.LoadMargin;

    /// <summary>The least a stall limit can be with this HTTP timeout: 2 s above the SDK's own longest wait.</summary>
    private static TimeSpan LeastStallLimit(TimeSpan httpTimeout) =>
        LongestApiWait(httpTimeout) + FeedOptionDefaults.AboveTheSdksWaits;

    /// <summary>A stall limit unless set: max(30 s, 2 x timeout + 5 s).</summary>
    private static TimeSpan StallLimitFor(TimeSpan httpTimeout)
    {
        var least = LeastStallLimit(httpTimeout);
        return least < FeedOptionDefaults.StallLimitFloor ? FeedOptionDefaults.StallLimitFloor : least;
    }

    private static TimeSpan StallLimit(TimeSpan set, TimeSpan httpTimeout, TimeSpan least, string what)
    {
        if (set < least)
            throw new ArgumentException(
                $"{what} must be at least {least}, 2 s above the longest the SDK itself waits for the API with an HTTP timeout of {httpTimeout}, was {set}");
        return set;
    }

    private static TimeSpan TimelyMessageAge(FeedOptions options)
    {
        var half = TimeSpan.FromTicks(options.FutureStampMargin.Ticks / 2);
        if (options.TimelyMessageAge is { } timely)
        {
            if (timely > half)
                throw new ArgumentException(
                    $"timely message age must be at most half the future stamp margin of {options.FutureStampMargin}, was {timely}");
            return timely;
        }

        var computed = FeedOptionDefaults.TimelyMessageAge;
        if (computed > half)
            computed = half;
        if (computed <= TimeSpan.Zero)
            throw new ArgumentException(
                $"the future stamp margin must be at least 2 ticks, was {options.FutureStampMargin}");
        return computed;
    }

    /// <summary>Never holds the access token.</summary>
    public override string ToString() =>
        $"FeedSettings {{ Host = {Host}, ApiHost = {ApiHost}, Port = {Port}, DefaultLocale = {DefaultLocale}, ExceptionHandlingStrategy = {ExceptionHandlingStrategy}, NodeId = {NodeId}, HttpClientTimeout = {HttpClientTimeout}, MaxInactivitySeconds = {MaxInactivitySeconds}, MaxRecoveryExecutionMinutes = {MaxRecoveryExecutionMinutes}, RaisedMaxRecoveryExecutionMinutes = {RaisedMaxRecoveryExecutionMinutes}, InitialSnapshotInterval = {InitialSnapshotInterval}, Options = {Options} }}";
}
