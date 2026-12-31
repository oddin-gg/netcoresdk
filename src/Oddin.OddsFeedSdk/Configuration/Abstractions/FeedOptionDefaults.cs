namespace Oddin.OddsFeedSdk.Configuration.Abstractions;

/// <summary>The defaults and bounds of the options new in 2.0.</summary>
internal static class FeedOptionDefaults
{
    internal const long MaxMatchCacheSize = 10_000L;
    internal const long MaxFixtureCacheSize = 10_000L;
    internal const long MaxCompetitorCacheSize = 20_000L;
    internal const long MaxPlayerCacheSize = 50_000L;

    internal const int RestConcurrencyLimit = 16;
    internal const int AmqpPrefetch = 200;
    internal const int MaxAmqpPrefetch = 10_000;
    internal const int MaxMessageSize = 1 << 20;

    internal static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan MaxShutdownTimeout = TimeSpan.FromHours(1);

    internal static readonly TimeSpan StaleMessageLimit = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan StaleMessageWindow = TimeSpan.FromMinutes(1);
    internal static readonly TimeSpan RecoveryTick = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan MaxStaleMessageDuration = TimeSpan.FromDays(1);
    internal const int AliveIntervalSeconds = 10;

    internal const string ExchangeName = "oddinfeed";
    internal const string ReplayExchangeName = "oddinreplay";
    internal const int MaxExchangeNameBytes = 255;

    internal static readonly TimeSpan CatalogStaleLimit = TimeSpan.FromHours(1);
    internal static readonly TimeSpan ConnectionDownLimit = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan MaxHealthLimit = TimeSpan.FromDays(1);
    internal static readonly TimeSpan StallLimitFloor = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan LoadMargin = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan AboveTheSdksWaits = TimeSpan.FromSeconds(2);

    internal static readonly TimeSpan WatchdogInterval = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan MinWatchdogInterval = TimeSpan.FromSeconds(1);
    internal static readonly TimeSpan MaxWatchdogInterval = TimeSpan.FromMinutes(1);

    internal static readonly TimeSpan FutureStampMargin = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan TimelyMessageAge = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan MaxFutureStampMargin = TimeSpan.FromDays(1);

    internal const int StartupTimeouts = 3;

    internal const int MaxRecoveryExecutionMinutes = 360;
}
