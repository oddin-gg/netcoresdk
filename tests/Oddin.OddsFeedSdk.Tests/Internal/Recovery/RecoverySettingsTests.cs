using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Tests.Configuration;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public class RecoverySettingsTests
{
    [Fact]
    public void TheConfigurationsNumbersMapWithTheirUnits()
    {
        var settings = RecoverySettingsFactory.From(FeedSettings.From(
            Configuration(45, 480, 7, TimeSpan.FromMinutes(30))));
        Assert.Equal(TimeSpan.FromSeconds(45), settings.MaxInactivity);
        Assert.Equal(TimeSpan.FromHours(8), settings.MaxRecoveryTime);
        Assert.Equal(7, settings.NodeId);
        Assert.Equal(TimeSpan.FromMinutes(30), settings.InitialSnapshotInterval);
    }

    [Fact]
    public void WhatTheConfigurationLeavesUnsetStaysUnset()
    {
        var settings = RecoverySettingsFactory.From(FeedSettings.From(Configuration(20, 360, null, null)));
        Assert.Equal(TimeSpan.FromSeconds(20), settings.MaxInactivity);
        Assert.Equal(TimeSpan.FromHours(6), settings.MaxRecoveryTime);
        Assert.Null(settings.NodeId);
        Assert.Null(settings.InitialSnapshotInterval);
    }

    [Fact]
    public void TheOptionsTheBuilderSetsReachTheActor()
    {
        var configuration = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetMaxInactivitySeconds(45)
            .SetMaxRecoveryExecutionMinutes(480)
            .SetOptions(o => o with
            {
                StaleMessageLimit = TimeSpan.FromSeconds(40),
                StaleMessageWindow = TimeSpan.FromSeconds(3)
            })
            .Build();
        var settings = RecoverySettingsFactory.From(FeedSettings.From(configuration));
        Assert.Equal(TimeSpan.FromSeconds(45), settings.MaxInactivity);
        Assert.Equal(TimeSpan.FromHours(8), settings.MaxRecoveryTime);
        Assert.Equal(TimeSpan.FromSeconds(40), settings.StaleLimit);
        Assert.Equal(TimeSpan.FromSeconds(3), settings.StaleWindow);
    }

    [Fact]
    public void TheRestAreTheDesignsNumbers()
    {
        var settings = RecoverySettingsFactory.From(FeedSettings.From(Configuration(20, 360, null, null)));
        Assert.Equal(TimeSpan.FromMinutes(5), settings.SnapshotCompleteTimeout);
        Assert.Equal(3, settings.Reissues);
        Assert.Equal(TimeSpan.FromSeconds(5), settings.FirstReissueBackoff);
        Assert.Equal(TimeSpan.FromMinutes(10), settings.Cooldown);
        Assert.Equal(TimeSpan.FromSeconds(10), settings.AliveInterval);
        Assert.Equal(TimeSpan.FromMinutes(2), settings.StaleLimit);
        Assert.Equal(TimeSpan.FromMinutes(1), settings.StaleWindow);
        Assert.Equal(3, settings.Resets);
        Assert.Equal(TimeSpan.FromMinutes(1), settings.FirstResetBackoff);
        Assert.Equal(128, settings.EventRecoveries);
        Assert.Equal(TimeSpan.FromSeconds(1), settings.Tick);
    }

    private static TestFeedConfiguration Configuration(
        int maxInactivitySeconds,
        int maxRecoveryExecutionMinutes,
        int? nodeId,
        TimeSpan? initialSnapshotInterval) =>
        new TestFeedConfiguration
        {
            MaxInactivitySeconds = maxInactivitySeconds,
            MaxRecoveryExecutionMinutes = maxRecoveryExecutionMinutes,
            NodeId = nodeId,
            InitialSnapshotTimeInMinutes = initialSnapshotInterval is null
                ? 0
                : (int)initialSnapshotInterval.Value.TotalMinutes
        };

    [Fact]
    public void KeepsEveryValue()
    {
        var settings = new RecoverySettings(
            TimeSpan.FromSeconds(45),
            TimeSpan.FromMinutes(90),
            TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(30),
            7,
            3,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMinutes(10),
            TimeSpan.FromSeconds(10),
            TimeSpan.FromMinutes(2),
            TimeSpan.FromMinutes(1),
            3,
            TimeSpan.FromMinutes(1),
            128,
            TimeSpan.FromSeconds(1));

        Assert.Equal(TimeSpan.FromSeconds(45), settings.MaxInactivity);
        Assert.Equal(TimeSpan.FromMinutes(90), settings.MaxRecoveryTime);
        Assert.Equal(TimeSpan.FromMinutes(5), settings.SnapshotCompleteTimeout);
        Assert.Equal(TimeSpan.FromMinutes(30), settings.InitialSnapshotInterval);
        Assert.Equal(7, settings.NodeId);
        Assert.Equal(3, settings.Reissues);
        Assert.Equal(TimeSpan.FromSeconds(5), settings.FirstReissueBackoff);
        Assert.Equal(TimeSpan.FromMinutes(10), settings.Cooldown);
        Assert.Equal(TimeSpan.FromSeconds(10), settings.AliveInterval);
        Assert.Equal(TimeSpan.FromMinutes(2), settings.StaleLimit);
        Assert.Equal(TimeSpan.FromMinutes(1), settings.StaleWindow);
        Assert.Equal(3, settings.Resets);
        Assert.Equal(TimeSpan.FromMinutes(1), settings.FirstResetBackoff);
        Assert.Equal(128, settings.EventRecoveries);
        Assert.Equal(TimeSpan.FromSeconds(1), settings.Tick);
    }

    [Fact]
    public void OptionalValuesMayBeNull()
    {
        var settings = new RecoverySettings(
            TimeSpan.FromSeconds(20),
            TimeSpan.FromHours(6),
            RecoverySettings.Defaults.SnapshotCompleteTimeout,
            null,
            null,
            RecoverySettings.Defaults.Reissues,
            RecoverySettings.Defaults.FirstReissueBackoff,
            RecoverySettings.Defaults.Cooldown,
            RecoverySettings.Defaults.AliveInterval,
            TimeSpan.FromMinutes(2),
            TimeSpan.FromMinutes(1),
            RecoverySettings.Defaults.Resets,
            RecoverySettings.Defaults.FirstResetBackoff,
            RecoverySettings.Defaults.EventRecoveries,
            RecoverySettings.Defaults.Tick);

        Assert.Null(settings.InitialSnapshotInterval);
        Assert.Null(settings.NodeId);
    }

    [Fact]
    public void EqualityComparesEveryValue()
    {
        var one = Settings(3);
        var same = Settings(3);
        Assert.Equal(one, same);
        Assert.Equal(one.GetHashCode(), same.GetHashCode());
        Assert.NotEqual(one, Settings(4));
    }

    [Fact]
    public void DefaultsAreTheDesignsNumbers()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), RecoverySettings.Defaults.SnapshotCompleteTimeout);
        Assert.Equal(3, RecoverySettings.Defaults.Reissues);
        Assert.Equal(TimeSpan.FromSeconds(5), RecoverySettings.Defaults.FirstReissueBackoff);
        Assert.Equal(TimeSpan.FromMinutes(10), RecoverySettings.Defaults.Cooldown);
        Assert.Equal(TimeSpan.FromSeconds(10), RecoverySettings.Defaults.AliveInterval);
        Assert.Equal(3, RecoverySettings.Defaults.Resets);
        Assert.Equal(TimeSpan.FromMinutes(1), RecoverySettings.Defaults.FirstResetBackoff);
        Assert.Equal(128, RecoverySettings.Defaults.EventRecoveries);
        Assert.Equal(TimeSpan.FromSeconds(1), RecoverySettings.Defaults.Tick);
    }

    private static RecoverySettings Settings(int reissues)
        => new(
            TimeSpan.FromSeconds(20),
            TimeSpan.FromMinutes(360),
            RecoverySettings.Defaults.SnapshotCompleteTimeout,
            null,
            null,
            reissues,
            RecoverySettings.Defaults.FirstReissueBackoff,
            RecoverySettings.Defaults.Cooldown,
            RecoverySettings.Defaults.AliveInterval,
            TimeSpan.FromMinutes(2),
            TimeSpan.FromMinutes(1),
            RecoverySettings.Defaults.Resets,
            RecoverySettings.Defaults.FirstResetBackoff,
            RecoverySettings.Defaults.EventRecoveries,
            RecoverySettings.Defaults.Tick);
}
