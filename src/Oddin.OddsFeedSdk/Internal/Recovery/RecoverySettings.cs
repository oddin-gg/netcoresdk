using Oddin.OddsFeedSdk.Internal.Configuration;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>The numbers the recovery actor works with.</summary>
internal sealed record RecoverySettings(
    TimeSpan MaxInactivity,
    TimeSpan MaxRecoveryTime,
    TimeSpan SnapshotCompleteTimeout,
    TimeSpan? InitialSnapshotInterval,
    int? NodeId,
    int Reissues,
    TimeSpan FirstReissueBackoff,
    TimeSpan Cooldown,
    TimeSpan AliveInterval,
    TimeSpan StaleLimit,
    TimeSpan StaleWindow,
    int Resets,
    TimeSpan FirstResetBackoff,
    int EventRecoveries,
    TimeSpan Tick)
{
    /// <summary>The design's default numbers; the configuration sets the rest.</summary>
    internal static class Defaults
    {
        internal static readonly TimeSpan SnapshotCompleteTimeout = TimeSpan.FromMinutes(5);
        internal const int Reissues = 3;
        internal static readonly TimeSpan FirstReissueBackoff = TimeSpan.FromSeconds(5);
        internal static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);
        internal static readonly TimeSpan AliveInterval = TimeSpan.FromSeconds(10);
        internal const int Resets = 3;
        internal static readonly TimeSpan FirstResetBackoff = TimeSpan.FromMinutes(1);
        internal const int EventRecoveries = 128;
        internal static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);
    }
}

/// <summary>Maps the feed's configuration to the recovery machine's numbers; the machine never reads it.</summary>
internal static class RecoverySettingsFactory
{
    /// <summary>What the configuration sets, and the design's numbers for the rest.</summary>
    internal static RecoverySettings From(FeedSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return new RecoverySettings(
            settings.MaxInactivity,
            settings.MaxRecoveryTime,
            RecoverySettings.Defaults.SnapshotCompleteTimeout,
            settings.InitialSnapshotInterval,
            settings.NodeId,
            RecoverySettings.Defaults.Reissues,
            RecoverySettings.Defaults.FirstReissueBackoff,
            RecoverySettings.Defaults.Cooldown,
            RecoverySettings.Defaults.AliveInterval,
            settings.Options.StaleMessageLimit,
            settings.Options.StaleMessageWindow,
            RecoverySettings.Defaults.Resets,
            RecoverySettings.Defaults.FirstResetBackoff,
            RecoverySettings.Defaults.EventRecoveries,
            RecoverySettings.Defaults.Tick);
    }
}
