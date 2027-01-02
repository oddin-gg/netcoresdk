using System.Collections.Concurrent;
using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Managers.Recovery;
using Xunit;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;
using RecoveryType = Oddin.OddsFeedSdk.Internal.Producers.Recovery;

namespace Oddin.OddsFeedSdk.Tests.Internal.Producers;

public partial class ProducersTest
{
    private static readonly DateTimeOffset Now = new(2026, 9, 30, 12, 0, 0, TimeSpan.Zero);
    private const long Pre = 1;
    private const long Live = 2;

    [Fact]
    public void TheProducersAreTheOnesTheApiListed()
    {
        var producers = Producers();

        Assert.Equal(new List<long> { 1, 2 }, producers.GetAvailableProducers().Keys);
        var pre = producers.GetAvailableProducers()[1];
        Assert.Equal("pre", pre.GetName());
        Assert.Equal("Prematch feed", pre.GetDescription());
        Assert.Equal("https://api.example.invalid/v1/pre", pre.GetApiUrl());
        Assert.True(pre.IsAvailable());
        Assert.True(pre.IsEnabled());
        Assert.Equal(new[] { ProducerScope.Prematch }, pre.GetProducerScopes());
        // Java hands out a new set each time; here the set is immutable, so adding to it makes another one
        Assert.Contains(ProducerScope.Live, pre.GetProducerScopes().Add(ProducerScope.Live));
        Assert.Equal(new[] { ProducerScope.Prematch }, pre.GetProducerScopes());
        Assert.Equal(4320, pre.GetStatefulRecoveryWindowInMinutes());
        Assert.NotNull(producers.GetProducer(2));
        Assert.Equal(new List<long> { 1, 2 }, producers.GetActiveProducers().Keys);
    }

    [Fact]
    public void AProducerTheApiListsAsInactiveIsAvailableButNotActive()
    {
        var producers = new ProducersType(Fixture(liveActive: false), new FixedTimeProvider(Now));
        Assert.Equal(new List<long> { 1, 2 }, producers.GetAvailableProducers().Keys);
        Assert.Equal(new List<long> { 1 }, producers.GetActiveProducers().Keys);
        var live = producers.GetAvailableProducers()[2];
        Assert.False(live.IsAvailable());
        Assert.False(live.IsEnabled());
        Assert.False(producers.IsProducerEnabled(2), "an inactive producer starts disabled");

        // available is what the list says; enabled is the client's
        producers.SetProducerState(1, false);
        Assert.Equal(new List<long> { 1 }, producers.GetActiveProducers().Keys);
        Assert.False(producers.IsProducerEnabled(1));
    }

    [Fact]
    public void AProducersEnableEpochChangesWhenItIsEnabledOrDisabledAndOnlyThen()
    {
        var producers = Producers();
        var start = producers.EnableEpoch(1);
        Assert.Equal(0, producers.EnableEpoch(99));

        producers.SetProducerState(1, true);
        Assert.Equal(start, producers.EnableEpoch(1));
        producers.SetProducerState(1, false);
        Assert.Equal(start + 1, producers.EnableEpoch(1));
        producers.SetProducerState(1, false);
        Assert.Equal(start + 1, producers.EnableEpoch(1));
        producers.SetProducerState(1, true);
        Assert.Equal(start + 2, producers.EnableEpoch(1));
        Assert.Equal(0, producers.EnableEpoch(2));
        producers.SetProducerState(99, false);
        Assert.Equal(0, producers.EnableEpoch(99));
    }

    [Fact]
    public void EnabledStillInIsTrueOnlyForTheCurrentEpochOfAnEnabledProducer()
    {
        var producers = Producers();
        var enabled = producers.EnableEpoch(1);
        Assert.True(producers.IsProducerEnabled(1));
        Assert.True(producers.EnabledStillIn(1, enabled));

        producers.SetProducerState(1, false);
        var disabled = producers.EnableEpoch(1);
        Assert.NotEqual(enabled, disabled);
        Assert.False(producers.EnabledStillIn(1, enabled));
        Assert.False(producers.EnabledStillIn(1, disabled));

        producers.SetProducerState(1, true);
        var enabledAgain = producers.EnableEpoch(1);
        Assert.NotEqual(disabled, enabledAgain);
        Assert.False(producers.EnabledStillIn(1, enabled));
        Assert.False(producers.EnabledStillIn(1, disabled));
        Assert.True(producers.EnabledStillIn(1, enabledAgain));
        Assert.False(producers.EnabledStillIn(99, enabledAgain));
    }

    [Fact]
    public void AProducersEnableEpochAsOfAnEarlierReadingIsTheOneItHadThen()
    {
        var producers = Producers();
        producers.SetProducerState(1, false);
        var read = producers.StateChanges();
        Assert.Equal(producers.EnableEpoch(1), producers.EnableEpochAt(1, read));

        producers.SetProducerState(2, false);
        Assert.Equal(producers.EnableEpoch(1), producers.EnableEpochAt(1, read));
        Assert.True(producers.EnableEpochAt(2, read) < producers.EnableEpoch(2));
        var before = producers.EnableEpochAt(2, read);
        producers.SetProducerState(2, true);
        Assert.True(producers.EnableEpoch(2) > before);
    }

    [Fact]
    public void AProducerEnabledAtAnEarlierReadingIsKnownAfterTwoChangesAndPossiblyEnabledAfterThree()
    {
        var producers = Producers();
        var enabledThen = producers.StateChanges();
        Assert.True(producers.MayHaveBeenEnabledAt(1, producers.EnableEpochAt(1, enabledThen)));

        producers.SetProducerState(1, false);
        Assert.True(producers.MayHaveBeenEnabledAt(1, producers.EnableEpochAt(1, enabledThen)));
        var disabledThen = producers.StateChanges();
        producers.SetProducerState(1, true);
        Assert.True(producers.MayHaveBeenEnabledAt(1, producers.EnableEpochAt(1, enabledThen)));
        Assert.False(producers.EnabledIn(1, producers.EnableEpochAt(1, enabledThen)));
        Assert.False(producers.MayHaveBeenEnabledAt(1, producers.EnableEpochAt(1, disabledThen)));

        producers.SetProducerState(1, false);
        Assert.True(producers.MayHaveBeenEnabledAt(1, producers.EnableEpochAt(1, enabledThen)));
        producers.SetProducerState(1, true);
        Assert.True(producers.MayHaveBeenEnabledAt(1, producers.EnableEpochAt(1, disabledThen)));
        Assert.False(producers.MayHaveBeenEnabledAt(99, 0));
    }

    [Fact]
    public void AProducerReadAtTheEpochOfTheThirdChangeBackHadTheStateItHasNow()
    {
        var producers = Producers();
        producers.SetProducerState(1, false);
        var disabledThen = producers.EnableEpoch(1);
        producers.SetProducerState(1, true);
        producers.SetProducerState(1, false);
        Assert.False(producers.MayHaveBeenEnabledAt(1, disabledThen));
        Assert.True(producers.MayHaveBeenEnabledAt(1, disabledThen - 1));
    }

    [Fact]
    public void AProducersStateIsWrittenWithItsEpochAndTheCountOfChangesIsRaisedAfter()
    {
        var producers = Producers();
        producers.SetProducerState(1, false);
        var disabled = producers.EnableEpoch(1);
        var during = new long[] { -1, -1 };
        producers.AfterStateWritten = () =>
        {
            during[0] = producers.IsProducerEnabled(1) ? producers.EnableEpoch(1) : -1;
            during[1] = producers.EnableEpochAt(1, producers.StateChanges());
        };
        producers.SetProducerState(1, true);
        producers.AfterStateWritten = () => { };

        var enabled = producers.EnableEpoch(1);
        Assert.True(enabled > disabled);
        Assert.Equal(enabled, during[0]);
        Assert.True(during[1] < enabled);
        Assert.Equal(enabled, producers.EnableEpochAt(1, producers.StateChanges()));
    }

    [Fact]
    public void AProducersStateAndItsEpochsAreOneWriteMadeAfterTheListenerIsTold()
    {
        var producers = Producers();
        var enabled = producers.EnableEpoch(1);
        var heard = new List<string>();
        producers.Listen((id, change) =>
        {
            heard.Add("changing");
            return () => heard.Add("made");
        });
        var during = new List<string>();
        producers.AfterStateWritten = () =>
        {
            during.Add("heard [" + string.Join(", ", heard) + "]");
            during.Add("still enabled in the epoch before "
                + (producers.EnabledStillIn(1, enabled) ? "true" : "false"));
            during.Add("enabled in the epoch before "
                + (producers.EnabledIn(1, enabled) ? "true" : "false"));
            during.Add("arrived now, enabled "
                + (producers.EnabledIn(1, producers.EnableEpochAt(1, producers.StateChanges())) ? "true" : "false"));
        };
        producers.SetProducerState(1, false);
        producers.AfterStateWritten = () => { };

        Assert.Equal(
            new List<string>
            {
                "heard [changing]",
                "still enabled in the epoch before false",
                "enabled in the epoch before true",
                "arrived now, enabled true"
            },
            during);
        Assert.Equal(new List<string> { "changing", "made" }, heard);
        Assert.False(producers.EnabledIn(1, producers.EnableEpochAt(1, producers.StateChanges())));
    }

    [Fact]
    public void WhatCameAfterAChangeNotHeardYetIsToldApartFromWhatCameBefore()
    {
        var producers = Producers();
        var start = producers.EnableEpoch(1);
        Assert.False(producers.ArrivedAfterUnheardChange(1, start, start));

        producers.SetProducerState(1, false);
        var disabled = producers.EnableEpoch(1);
        Assert.True(producers.ArrivedAfterUnheardChange(1, disabled, start));
        Assert.False(producers.ArrivedAfterUnheardChange(1, start, start));
        Assert.False(producers.ArrivedAfterUnheardChange(1, disabled, disabled));

        producers.SetProducerState(1, true);
        var enabled = producers.EnableEpoch(1);
        Assert.True(producers.ArrivedAfterUnheardChange(1, enabled, start));
        Assert.True(producers.ArrivedAfterUnheardChange(1, disabled, start));
        Assert.False(producers.ArrivedAfterUnheardChange(1, start, start));
        Assert.True(producers.ArrivedAfterUnheardChange(1, enabled, disabled));
        Assert.False(producers.ArrivedAfterUnheardChange(1, disabled, disabled));
        Assert.False(producers.ArrivedAfterUnheardChange(1, enabled, enabled));

        producers.SetProducerState(1, false);
        Assert.False(producers.ArrivedAfterUnheardChange(1, disabled, start));
        Assert.False(producers.ArrivedAfterUnheardChange(99, start, start));
    }

    [Fact]
    public void TheStateOfAnEpochIsTheOneTheProducerHadInIt()
    {
        var producers = new ProducersType(Fixture(liveActive: false), new FixedTimeProvider(Now));
        Assert.False(producers.IsProducerEnabled(2), "inactive in the list");

        foreach (var producer in new[] { 1L, 2L })
        {
            var twoBack = -1L;
            for (var change = 0; change < 3; change++)
            {
                var epoch = producers.EnableEpoch(producer);
                var enabled = producers.IsProducerEnabled(producer);
                var read = producers.StateChanges();
                Assert.Equal(enabled, producers.EnabledIn(producer, epoch));
                // another producer's change moves the count, not this producer's state
                producers.SetProducerState(3 - producer, !producers.IsProducerEnabled(3 - producer));
                producers.SetProducerState(producer, !enabled);
                Assert.Equal(enabled, producers.EnabledIn(producer, epoch));
                Assert.Equal(enabled, producers.EnabledIn(producer, producers.EnableEpochAt(producer, read)));
                if (twoBack >= 0)
                {
                    Assert.False(producers.EnabledIn(producer, producers.EnableEpochAt(producer, twoBack)));
                }

                twoBack = read;
            }
        }

        Assert.False(producers.EnabledIn(99, 0));
    }

    [Fact]
    public void TheListenerHearsEachChangeOfAProducersStateOnceAndNothingElse()
    {
        var producers = Producers();
        var heard = new List<string>();
        producers.Listen((id, enabled) => () => heard.Add(string.Create(
            CultureInfo.InvariantCulture, $"{id}{(enabled ? " enabled" : " disabled")}")));

        producers.SetProducerState(1, true);
        producers.SetProducerState(1, false);
        producers.SetProducerState(1, false);
        producers.SetProducerState(99, false);
        producers.SetProducerState(1, true);
        Assert.Equal(new List<string> { "1 disabled", "1 enabled" }, heard);
    }

    [Fact]
    public void TheListenerIsToldOfAChangeBeforeItCanBeReadAndHearsItOnceMade()
    {
        var producers = Producers();
        var heard = new List<string>();
        producers.Listen((id, enabled) =>
        {
            heard.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"changing, enabled {(producers.IsProducerEnabled(id) ? "true" : "false")}, epoch {producers.EnableEpoch(id)}"));
            return () => heard.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"made, enabled {(producers.IsProducerEnabled(id) ? "true" : "false")}, epoch {producers.EnableEpoch(id)}"));
        });

        producers.SetProducerState(1, false);
        Assert.Equal(
            new List<string> { "changing, enabled true, epoch 0", "made, enabled false, epoch 1" },
            heard);
    }

    [Fact]
    public void TheListenerHearsTheChangesOfTwoThreadsInTheOrderTheyWereMade()
    {
        var producers = Producers();
        var heard = new List<bool>();
        var inListener = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        producers.Listen((id, enabled) => () =>
        {
            if (!enabled)
            {
                inListener.Set();
                release.Wait(cancellation);
            }

            heard.Add(enabled);
        });
        var disabling = new Thread(() => producers.SetProducerState(1, false)) { IsBackground = true };
        var enabling = new Thread(() => producers.SetProducerState(1, true)) { IsBackground = true };
        try
        {
            disabling.Start();
            inListener.Wait(cancellation);
            enabling.Start();
            // the second change waits for the lock, or, without it, is made and heard at once
            SpinWait.SpinUntil(() => (enabling.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) != 0);
        }
        finally
        {
            release.Set();
        }

        disabling.Join();
        enabling.Join();
        Assert.Equal(new List<bool> { false, true }, heard);
        Assert.True(producers.IsProducerEnabled(1));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("description")]
    [InlineData("api_url")]
    [InlineData("scope")]
    public void AProducerWithoutWhatTheSchemaRequiresFailsTheStartup(string attribute)
    {
        var valid = Fixture()[0];
        var present = attribute switch
        {
            "name" => valid.Name,
            "description" => valid.Description,
            "api_url" => valid.ApiUrl,
            _ => valid.Scopes
        };
        Assert.False(string.IsNullOrEmpty(present));
        var producer = attribute switch
        {
            "name" => valid with { Name = null! },
            "description" => valid with { Description = null! },
            "api_url" => valid with { ApiUrl = null! },
            _ => valid with { Scopes = null! }
        };
        var thrown = Assert.Throws<InvalidOperationException>(
            () => new ProducersType(new[] { producer }, new FixedTimeProvider(Now)));
        Assert.Equal(
            "Failed to init odds feed: the producer list answered producer 1 without " + attribute,
            thrown.Message);
    }

    [Fact]
    public void AProducerInBothScopesHasBoth()
    {
        // 0.0.x did not split the list, and such a producer had no scope at all
        var producers = new ProducersType(Fixture(liveScopes: "live|prematch"), new FixedTimeProvider(Now));
        Assert.Equal(
            new[] { ProducerScope.Live, ProducerScope.Prematch }.OrderBy(scope => scope),
            producers.GetAvailableProducers()[2].GetProducerScopes().OrderBy(scope => scope));
        Assert.Equal(
            new[] { ProducerScope.Prematch },
            ProducersType.Scopes("prematch|future").OrderBy(scope => scope));
        Assert.Empty(ProducersType.Scopes(null));
    }

    [Fact]
    public void TheActiveProducersInAScopeAreThoseTheListHasAsActiveWithIt()
    {
        var producers = Producers();
        Assert.Equal(new List<long> { 1 }, producers.GetActiveProducersInScope(ProducerScope.Prematch).Keys);
        Assert.Equal(new List<long> { 2 }, producers.GetActiveProducersInScope(ProducerScope.Live).Keys);

        var both = new ProducersType(Fixture(liveScopes: "live|prematch"), new FixedTimeProvider(Now));
        Assert.Equal(
            new List<long> { 1, 2 },
            both.GetActiveProducersInScope(ProducerScope.Prematch).Keys);
        both.GetActiveProducersInScope(ProducerScope.Live).Clear();
        Assert.Single(both.GetActiveProducersInScope(ProducerScope.Live));

        var inactive = new ProducersType(Fixture(liveActive: false), new FixedTimeProvider(Now));
        Assert.Empty(inactive.GetActiveProducersInScope(ProducerScope.Live));
    }

    [Fact]
    public void AProducersStatusIsTheOneLastToldAndNoneBefore()
    {
        var producers = Producers();
        Assert.Null(producers.GetProducerStatus(1));

        producers.StatusTold(1, false, true, ProducerStatusReason.UpFirstRecoveryCompleted, 1_000);
        var told = producers.GetProducerStatus(1);
        Assert.NotNull(told);
        Assert.False(told.Down);
        Assert.True(told.Delayed);
        Assert.Equal(ProducerStatusReason.UpFirstRecoveryCompleted, told.Reason);
        Assert.Equal(1_000, told.Timestamp.Created);

        producers.StatusTold(1, true, false, ProducerStatusReason.DownProcessingQueueDelayViolation, 2_000);
        producers.StatusTold(7, false, true, ProducerStatusReason.UpFirstRecoveryCompleted, 2_000);
        var status = producers.GetProducerStatus(1);
        Assert.NotNull(status);
        Assert.True(status.Down);
        Assert.False(status.Delayed);
        Assert.Equal(ProducerStatusReason.DownProcessingQueueDelayViolation, status.Reason);
        Assert.Equal(2_000, status.Timestamp.Created);
        Assert.Equal(2_000, status.Timestamp.Sent);
        Assert.Equal(2_000, status.Timestamp.Received);
        Assert.Equal(2_000, status.Timestamp.Published);
        Assert.Equal(1, status.Producer.GetId());
        Assert.True(status.Producer.IsEnabled());

        producers.SetProducerState(1, false);
        var afterChange = producers.GetProducerStatus(1);
        Assert.NotNull(afterChange);
        Assert.NotSame(status, afterChange);
        Assert.NotSame(status.Timestamp, afterChange.Timestamp);
        Assert.True(afterChange.Down);
        Assert.False(afterChange.Delayed);
        Assert.Equal(status.Reason, afterChange.Reason);
        Assert.Equal(status.Timestamp, afterChange.Timestamp);
        // each view got earlier keeps its enabled value
        Assert.True(status.Producer.IsEnabled());
        Assert.False(afterChange.Producer.IsEnabled());

        Assert.Null(producers.GetProducerStatus(2));
        Assert.Null(producers.GetProducerStatus(7));
    }

    [Fact]
    public void AProducerTheListDoesNotHaveIsUnknownNotMadeUp()
    {
        var producers = Producers();
        Assert.Null(producers.GetProducer(7));
        Assert.False(producers.IsKnown(7));
        // the rest answers as 0.0.x did
        Assert.False(producers.IsProducerEnabled(7));
        Assert.True(producers.IsProducerDown(7));
        producers.SetProducerState(7, true);
        producers.SetProducerRecoveryFromTimestamp(7, 1);
        producers.SetDown(7, false);
        Assert.True(producers.IsProducerDown(7));
        Assert.DoesNotContain(7, producers.GetAvailableProducers().Keys);
    }

    [Fact]
    public void EveryProducerStartsDownAndAProducerHeldReadsTheFeedAsItIsNow()
    {
        var producers = Producers();
        var held = Producer(producers, 1);
        Assert.True(held.IsFlaggedDown());
        Assert.True(producers.IsProducerDown(1));

        producers.SetDown(1, false);
        producers.SetLastMessageTimestamp(1, Now.ToUnixTimeMilliseconds());
        producers.SetLastProcessedMessageGenTimestamp(1, Now.AddSeconds(-3).ToUnixTimeMilliseconds());
        var recovery = new RecoveryType(0, Now.ToUnixTimeMilliseconds(), 42, 7, true);
        producers.SetRecoveryInfo(1, recovery);

        Assert.False(held.IsFlaggedDown());
        Assert.Equal(Now.ToUnixTimeMilliseconds(), held.GetLastMessageTimestamp());
        Assert.Equal(Now.AddSeconds(-3).ToUnixTimeMilliseconds(), held.GetLastProcessedMessageGenTimestamp());
        Assert.Equal(3_000, held.GetProcessingQueDelay());
        Assert.Equal(recovery, held.GetRecoveryInfo());
        Assert.Equal(42, held.GetRecoveryInfo()!.RequestId);
        Assert.Equal(7, held.GetRecoveryInfo()!.NodeId!.Value);
        Assert.False(producers.IsProducerDown(1));
    }

    [Fact]
    public void WhetherAProducerIsEnabledReadsAsItWasWhenTheClientGotIt()
    {
        // 0.0.x's ProducerImpl took the enabled flag when it was made
        var producers = Producers();
        var before = Producer(producers, 1);
        producers.SetProducerState(1, false);
        Assert.True(before.IsEnabled());
        Assert.False(Producer(producers, 1).IsEnabled());
        Assert.False(producers.IsProducerEnabled(1));
    }

    [Fact]
    public void ARefusedTooOldStartRecordsAFullSnapshotOwedAtStart()
    {
        var tooOld = Now.AddDays(-4).ToUnixTimeMilliseconds();
        var accepted = Now.AddHours(-1).ToUnixTimeMilliseconds();

        var producers = Producers();
        Assert.False(producers.FullSnapshotAtStart(1), "nothing refused yet");
        Assert.Throws<ArgumentException>(() => producers.SetProducerRecoveryFromTimestamp(1, tooOld));
        Assert.True(producers.FullSnapshotAtStart(1), "a too-old start of a producer with a window");
        Assert.False(producers.FullSnapshotAtStart(99), "a producer the list does not have");

        producers.SetProducerRecoveryFromTimestamp(1, 0);
        Assert.True(producers.FullSnapshotAtStart(1), "0 keeps the flag");
        producers.SetProducerRecoveryFromTimestamp(1, accepted);
        Assert.False(producers.FullSnapshotAtStart(1), "an accepted point clears it");

        // a negative timestamp is refused, but it is no too-old point of the window
        Assert.Throws<ArgumentException>(() => producers.SetProducerRecoveryFromTimestamp(1, -1));
        Assert.False(producers.FullSnapshotAtStart(1), "a negative timestamp sets no flag");

        // after open() the call is refused, and no flag is set
        var opened = Producers();
        opened.Opened();
        Assert.Throws<InvalidOperationException>(() => opened.SetProducerRecoveryFromTimestamp(1, tooOld));
        Assert.False(opened.FullSnapshotAtStart(1), "not after the feed began to open");

        // an accepted set after open() is refused, so it does not clear a flag either
        var flagged = Producers();
        Assert.Throws<ArgumentException>(() => flagged.SetProducerRecoveryFromTimestamp(1, tooOld));
        flagged.Opened();
        Assert.Throws<InvalidOperationException>(() => flagged.SetProducerRecoveryFromTimestamp(1, accepted));
        Assert.True(flagged.FullSnapshotAtStart(1), "a refused set does not clear it");

        // a producer with no window sets no flag, as before
        var noWindow = new ProducersType(Fixture(window: 0), new FixedTimeProvider(Now));
        Assert.Throws<ArgumentException>(() => noWindow.SetProducerRecoveryFromTimestamp(1, tooOld));
        Assert.False(noWindow.FullSnapshotAtStart(1), "no flag for a producer with no window");
    }

    [Fact]
    public void TheRecoveryStartMustBeInsideTheStatefulRecoveryWindow()
    {
        var producers = Producers();
        var insideTheWindow = Now.AddDays(-3).ToUnixTimeMilliseconds();
        producers.SetProducerRecoveryFromTimestamp(1, insideTheWindow);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(insideTheWindow),
            Producer(producers, 1).GetTimestampForRecovery());

        var tooOld = insideTheWindow - 1;
        var thrown = Assert.Throws<ArgumentException>(
            () => producers.SetProducerRecoveryFromTimestamp(1, tooOld));
        Assert.Equal(
            "Last received message timestamp can not be more than '4320' minutes ago, producerId:1"
            + " timestamp:" + tooOld + " (max recovery = '4320' minutes ago)",
            thrown.Message);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(insideTheWindow),
            Producer(producers, 1).GetTimestampForRecovery());

        // a negative start is refused, however far below 0, where how far back it lies would overflow
        foreach (var negative in new[]
                 {
                     -1L,
                     long.MinValue + Now.ToUnixTimeMilliseconds(),
                     long.MinValue + 1,
                     long.MinValue
                 })
        {
            var refused = Assert.Throws<ArgumentException>(
                () => producers.SetProducerRecoveryFromTimestamp(1, negative));
            Assert.Equal(
                "Last received message timestamp can not be more than '4320' minutes ago,"
                + " producerId:1 timestamp:" + negative + " (max recovery = '4320' minutes ago)",
                refused.Message);
        }

        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(insideTheWindow),
            Producer(producers, 1).GetTimestampForRecovery());

        // 0 clears the start
        var saved = Now.AddHours(-1).ToUnixTimeMilliseconds();
        producers.SetProducerRecoveryFromTimestamp(2, saved);
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(saved),
            Producer(producers, 2).GetTimestampForRecovery());
        producers.SetProducerRecoveryFromTimestamp(2, 0);
        Assert.Null(Producer(producers, 2).GetTimestampForRecovery());
    }

    [Fact]
    public void TheClientsRecoveryStartIsWhatItSetWhateverTheProducerReports()
    {
        var producers = Producers();
        Assert.Equal(0, producers.RecoveryFrom(1));
        var saved = Now.AddHours(-1).ToUnixTimeMilliseconds();
        producers.SetProducerRecoveryFromTimestamp(1, saved);
        producers.SetResumePoint(1, Now.ToUnixTimeMilliseconds());
        Assert.Equal(Now, Producer(producers, 1).GetTimestampForRecovery());
        Assert.Equal(saved, producers.RecoveryFrom(1));
        Assert.Equal(0, producers.RecoveryFrom(99));
    }

    [Fact]
    public void ARecoveryStartSetOnceTheFeedHasBegunToOpenIsRefusedAndChangesNothing()
    {
        var producers = Producers();
        var saved = Now.AddHours(-1).ToUnixTimeMilliseconds();
        producers.SetProducerRecoveryFromTimestamp(1, saved);

        producers.Opened();
        var later = Now.AddMinutes(-5).ToUnixTimeMilliseconds();
        var thrown = Assert.Throws<InvalidOperationException>(
            () => producers.SetProducerRecoveryFromTimestamp(1, later));
        Assert.Equal("Producers cannot be changed after the feed was opened!", thrown.Message);
        Assert.Equal(saved, producers.RecoveryFrom(1));
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(saved),
            Producer(producers, 1).GetTimestampForRecovery());

        // also for a producer the list does not have
        var unknown = Assert.Throws<InvalidOperationException>(
            () => producers.SetProducerRecoveryFromTimestamp(99, later));
        Assert.Equal("Producers cannot be changed after the feed was opened!", unknown.Message);

        // a too-old start after open changes nothing and records no flag
        var tooOld = Now.AddDays(-4).ToUnixTimeMilliseconds();
        var tooOldThrown = Assert.Throws<InvalidOperationException>(
            () => producers.SetProducerRecoveryFromTimestamp(1, tooOld));
        Assert.Equal("Producers cannot be changed after the feed was opened!", tooOldThrown.Message);
        Assert.False(producers.FullSnapshotAtStart(1));
        Assert.Equal(saved, producers.RecoveryFrom(1));

        // 0 after open changes nothing either
        Assert.Throws<InvalidOperationException>(
            () => producers.SetProducerRecoveryFromTimestamp(1, 0));
        Assert.Equal(saved, producers.RecoveryFrom(1));

        // a flag set before open is not cleared after open
        var flagged = Producers();
        Assert.Throws<ArgumentException>(() => flagged.SetProducerRecoveryFromTimestamp(1, tooOld));
        Assert.True(flagged.FullSnapshotAtStart(1));
        flagged.Opened();
        Assert.Throws<InvalidOperationException>(
            () => flagged.SetProducerRecoveryFromTimestamp(1, saved));
        Assert.True(flagged.FullSnapshotAtStart(1));
    }

    [Fact]
    public void ARecoveryStartSetAsTheFeedBeginsToOpenLandsBeforeTheFeedReadsIt()
    {
        var inTheSet = new ManualResetEventSlim(false);
        var letItGo = new ManualResetEventSlim(false);
        var clock = new BlockingTimeProvider(inTheSet, letItGo, Now);
        var producers = new ProducersType(Fixture(), clock);
        var saved = Now.AddHours(-1).ToUnixTimeMilliseconds();
        var setter = new Thread(() => producers.SetProducerRecoveryFromTimestamp(1, saved)) { IsBackground = true };
        setter.Start();
        inTheSet.Wait(TestContext.Current.CancellationToken);
        long readByOpener = -1;
        var opener = new Thread(() =>
        {
            producers.Opened();
            readByOpener = producers.RecoveryFrom(1);
        })
        { IsBackground = true };
        opener.Start();
        try
        {
            SpinWait.SpinUntil(() => (opener.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) != 0);
            Assert.True((opener.ThreadState & ThreadState.WaitSleepJoin) != 0, "opened() waits for the set under way");
        }
        finally
        {
            letItGo.Set();
        }

        setter.Join();
        opener.Join();
        Assert.Equal(saved, readByOpener);
        Assert.Equal(saved, producers.RecoveryFrom(1));
    }

    [Fact]
    public void TheRecoveryTimestampIsTheClientsStartUntilTheFeedHasAResumePointThenThatPoint()
    {
        var producers = Producers();
        var held = Producer(producers, 1);
        Assert.Null(held.GetTimestampForRecovery());
        var saved = Now.AddHours(-1).ToUnixTimeMilliseconds();
        producers.SetProducerRecoveryFromTimestamp(1, saved);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(saved), held.GetTimestampForRecovery());

        // older than the client's start, and older than the window: the point is reported as it is
        var older = Now.AddDays(-4).ToUnixTimeMilliseconds();
        producers.SetResumePoint(1, older);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(older), held.GetTimestampForRecovery());
        Assert.Throws<ArgumentException>(() => producers.SetProducerRecoveryFromTimestamp(1, older));
        producers.SetProducerRecoveryFromTimestamp(1, Now.ToUnixTimeMilliseconds());
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(older), held.GetTimestampForRecovery());
        Assert.Equal(Now.ToUnixTimeMilliseconds(), producers.RecoveryFrom(1));

        producers.SetResumePoint(1, 0);
        Assert.Null(held.GetTimestampForRecovery());
        Assert.Null(Producer(producers, 2).GetTimestampForRecovery());
    }

    [Fact]
    public void AResumePointIsNotNegativeAndOneOfAProducerTheListDoesNotHaveChangesNothing()
    {
        var producers = Producers();
        var thrown = Assert.Throws<ArgumentOutOfRangeException>(() => producers.SetResumePoint(1, -1));
        Assert.StartsWith("a resume point is 0 or more, was -1", thrown.Message);
        Assert.Null(Producer(producers, 1).GetTimestampForRecovery());
        producers.SetResumePoint(99, Now.ToUnixTimeMilliseconds());
        Assert.Null(producers.GetProducer(99));
    }

    [Fact]
    public void TheLastMessageTimestampNeverGoesBack()
    {
        var producers = Producers();
        var alive = Now.ToUnixTimeMilliseconds();
        producers.SetLastMessageTimestamp(1, alive);
        // a message taken before the alive, whose callback ended after it
        producers.SetLastMessageTimestamp(1, alive - 2_000);
        Assert.Equal(alive, Producer(producers, 1).GetLastMessageTimestamp());
        producers.SetLastMessageTimestamp(1, alive + 1);
        Assert.Equal(alive + 1, Producer(producers, 1).GetLastMessageTimestamp());
    }

    [Fact]
    public void AMessageTimestampIsPositive()
    {
        var producers = Producers();
        var thrown = Assert.Throws<ArgumentOutOfRangeException>(
            () => producers.SetLastMessageTimestamp(1, 0));
        Assert.StartsWith("a message timestamp is positive, was 0", thrown.Message);
    }

    [Fact]
    public void TheMapsAreNewEachTimeAsInZeroZeroX()
    {
        var producers = Producers();
        var first = producers.GetAvailableProducers();
        first.Clear();
        Assert.Equal(2, producers.GetAvailableProducers().Count);
    }

    [Fact]
    public void DescriptionsAreInTheOrderOfTheList()
    {
        var producers = new ProducersType(
            new[]
            {
                Description(2, "live", "live", true),
                Description(1, "pre", "prematch", true)
            },
            new FixedTimeProvider(Now));

        Assert.Equal(new List<long> { 2, 1 }, producers.Descriptions.Select(description => description.Id));
        Assert.Equal("live", producers.Descriptions[0].Name);
    }

    [Fact]
    public void AReaderNeverSeesAnEnableEpochThatDoesNotBelongToTheEnabledStateAndNoChangeIsLost()
    {
        const int observations = 20_000;
        var producers = Producers();
        var violations = new ConcurrentQueue<string>();
        var stop = 0;
        long toggles = 0;
        long writes = 0;
        using var wrote = new ManualResetEventSlim();
        var held = Producer(producers, 1);
        // the writers go on until the reader has seen enough changes, so it always reads while they write
        var start = new Barrier(3);
        var toggler = new Thread(() =>
        {
            start.SignalAndWait();
            while (Volatile.Read(ref stop) == 0 || toggles % 2 != 0)
            {
                producers.SetProducerState(1, toggles % 2 == 1);
                toggles++;
                if (producers.EnableEpoch(1) != toggles || producers.IsProducerEnabled(1) != (toggles % 2 == 0))
                {
                    violations.Enqueue(string.Create(CultureInfo.InvariantCulture, $"change {toggles} is lost"));
                }
            }
        })
        { IsBackground = true };
        var writer = new Thread(() =>
        {
            start.SignalAndWait();
            while (Volatile.Read(ref stop) == 0)
            {
                writes++;
                producers.SetResumePoint(1, writes);
                producers.SetDown(1, writes % 2 == 0);
                if (held.GetTimestampForRecovery() != DateTimeOffset.FromUnixTimeMilliseconds(writes)
                    || held.IsFlaggedDown() != (writes % 2 == 0))
                {
                    violations.Enqueue(string.Create(CultureInfo.InvariantCulture, $"write {writes} is lost"));
                }

                wrote.Set();
            }
        })
        { IsBackground = true };
        toggler.Start();
        writer.Start();

        // the producer starts enabled at epoch 0, so an even epoch is an enabled one
        var cancellation = TestContext.Current.CancellationToken;
        start.SignalAndWait(cancellation);
        long seen = 0;
        for (var i = 0; i < observations;)
        {
            var epoch = producers.EnableEpoch(1);
            if (epoch == seen)
            {
                cancellation.ThrowIfCancellationRequested();
                continue;
            }

            seen = epoch;
            i++;
            if (epoch % 2 != 0 && (producers.EnabledIn(1, epoch) || producers.EnabledStillIn(1, epoch)))
            {
                violations.Enqueue(string.Create(CultureInfo.InvariantCulture, $"enabled in the odd epoch {epoch}"));
            }
        }

        // the reader has seen changes of the one writer, the other may not have come to its first write yet
        wrote.Wait(cancellation);
        Volatile.Write(ref stop, 1);
        toggler.Join();
        writer.Join();

        Assert.Empty(violations.Take(5));
        Assert.Equal(toggles, producers.StateChanges());
        var finalWrites = Volatile.Read(ref writes);
        Assert.True(finalWrites > 0);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(finalWrites), held.GetTimestampForRecovery());
        Assert.Equal(finalWrites % 2 == 0, held.IsFlaggedDown());
    }

    [Fact]
    public void AnUpdateFromAStaleRecordTriesAgainAndBothChangesSurvive()
    {
        var state = new ProducerState(
            Description(1, "pre", "prematch", true),
            ProducersType.Scopes("prematch"),
            true,
            0,
            0,
            0,
            true,
            0,
            0,
            ProducerState.NoResumePoint,
            0,
            false,
            null);
        var holder = new ProducerStateHolder(state);
        var staleRead = new ManualResetEventSlim(false);
        var releaseStale = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        var first = new Thread(() => holder.Update(current =>
        {
            staleRead.Set();
            releaseStale.Wait(cancellation);
            return current with { ResumePoint = 10 };
        }))
        { IsBackground = true };
        first.Start();
        staleRead.Wait(cancellation);
        // while the first update holds its stale record, a second update lands
        holder.Update(current => current with { Down = false });
        releaseStale.Set();
        first.Join();

        var now = holder.Read();
        Assert.Equal(10, now.ResumePoint);
        Assert.False(now.Down);
    }

    [Fact]
    public void ReadsTheListInItsOrder()
    {
        var producers = new ProducersType(
            new[]
            {
                Description(1, "pre", "prematch", true),
                Description(2, "live", "live", true)
            },
            new FixedTimeProvider(Now));

        var all = producers.GetAvailableProducers();
        Assert.Equal(new List<long> { 1, 2 }, all.Keys);
        Assert.Equal("pre", all[1].GetName());
        Assert.Equal("live", all[2].GetName());
        Assert.Equal(new List<long> { 1, 2 }, producers.GetActiveProducers().Keys);
        Assert.Equal(new List<long> { 1 }, producers.GetActiveProducersInScope(ProducerScope.Prematch).Keys);
        Assert.Equal(new List<long> { 2 }, producers.GetActiveProducersInScope(ProducerScope.Live).Keys);
        Assert.True(producers.IsKnown(1));
        Assert.False(producers.IsKnown(3));
        Assert.Null(producers.GetProducer(3));
        Assert.NotNull(producers.GetProducer(1));
    }

    [Theory]
    [InlineData("prematch", new[] { ProducerScope.Prematch })]
    [InlineData("live", new[] { ProducerScope.Live })]
    [InlineData(" PREMATCH | live ", new[] { ProducerScope.Prematch, ProducerScope.Live })]
    [InlineData("other|prematch", new[] { ProducerScope.Prematch })]
    [InlineData("", new ProducerScope[0])]
    [InlineData(null, new ProducerScope[0])]
    public void ParsesScopes(string? listed, ProducerScope[] expected)
    {
        Assert.Equal(
            expected.OrderBy(scope => scope),
            ProducersType.Scopes(listed).OrderBy(scope => scope));
    }

    [Fact]
    public void ADuplicateIdKeepsTheLastDescription()
    {
        var producers = new ProducersType(
            new[]
            {
                Description(1, "first", "prematch", true),
                Description(1, "second", "live", true)
            },
            new FixedTimeProvider(Now));

        var all = producers.GetAvailableProducers();
        Assert.Single(all);
        Assert.Equal("second", all[1].GetName());
    }

    [Fact]
    public void ListenReplacesTheListener()
    {
        var producers = Producers();
        var first = 0;
        var second = 0;
        producers.Listen((_, _) =>
        {
            first++;
            return () => { };
        });
        producers.Listen((_, _) =>
        {
            second++;
            return () => { };
        });

        producers.SetProducerState(1, false);

        Assert.Equal(0, first);
        Assert.Equal(1, second);
    }

    [Fact]
    public void ListenWaitsForAChangeUnderWay()
    {
        var producers = Producers();
        var inListener = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        var firstHeard = 0;
        var secondHeard = 0;
        producers.Listen((_, _) => () =>
        {
            inListener.Set();
            release.Wait(cancellation);
            firstHeard++;
        });
        var changing = new Thread(() => producers.SetProducerState(1, false)) { IsBackground = true };
        var listening = new Thread(() => producers.Listen((_, _) =>
        {
            secondHeard++;
            return () => { };
        }))
        { IsBackground = true };
        try
        {
            changing.Start();
            inListener.Wait(cancellation);
            listening.Start();
            SpinWait.SpinUntil(() => (listening.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) != 0);
            Assert.True((listening.ThreadState & ThreadState.WaitSleepJoin) != 0, "Listen waits for the change under way");
        }
        finally
        {
            release.Set();
        }

        changing.Join();
        listening.Join();
        producers.SetProducerState(1, true);
        Assert.Equal(1, firstHeard);
        Assert.Equal(1, secondHeard);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AListenerThatThrowsLeavesTheStateWholeAndTheNextChangeWorks(bool beforeTheChange)
    {
        var producers = Producers();
        producers.Listen((_, _) => beforeTheChange
            ? throw new FormatException()
            : () => throw new FormatException());

        Assert.Throws<FormatException>(() => producers.SetProducerState(1, false));

        Assert.Equal(beforeTheChange, producers.IsProducerEnabled(1));
        Assert.Equal(beforeTheChange ? 0 : 1, producers.EnableEpoch(1));
        Assert.Equal(beforeTheChange ? 0 : 1, producers.StateChanges());

        // on another thread, which would wait for ever for a lock left held
        var next = new Thread(() =>
        {
            producers.Listen((_, _) => () => { });
            producers.SetProducerState(2, false);
        })
        { IsBackground = true };
        next.Start();
        next.Join();
        Assert.Equal(beforeTheChange ? 1 : 2, producers.EnableEpoch(2));
        Assert.Equal(producers.EnableEpoch(2), producers.StateChanges());
    }

    [Fact]
    public void ClearFullSnapshotAtStartClearsTheFlag()
    {
        var producers = Producers();
        var tooOld = Now.AddDays(-4).ToUnixTimeMilliseconds();
        Assert.Throws<ArgumentException>(() => producers.SetProducerRecoveryFromTimestamp(1, tooOld));
        Assert.True(producers.FullSnapshotAtStart(1));
        producers.ClearFullSnapshotAtStart(1);
        Assert.False(producers.FullSnapshotAtStart(1));
        producers.ClearFullSnapshotAtStart(99);
        Assert.False(producers.FullSnapshotAtStart(99));
    }

    [Fact]
    public void ProducerViewReadsTheInitialState()
    {
        var producers = new ProducersType(
            new[]
            {
                new ProducerDescription(1, "pre", "pre feed", "https://api.example.invalid/v1/pre", true, "prematch", 60)
            },
            new FixedTimeProvider(Now));

        var view = producers.GetProducer(1)!;
        Assert.Equal(1, view.GetId());
        Assert.Equal("pre", view.GetName());
        Assert.Equal("pre feed", view.GetDescription());
        Assert.Equal("https://api.example.invalid/v1/pre", view.GetApiUrl());
        Assert.True(view.IsAvailable());
        Assert.True(view.IsEnabled());
        Assert.True(view.IsFlaggedDown());
        Assert.Equal(0, view.GetLastMessageTimestamp());
        Assert.Equal(0, view.GetLastProcessedMessageGenTimestamp());
        Assert.Equal(Now.ToUnixTimeMilliseconds(), view.GetProcessingQueDelay());
        Assert.Null(view.GetTimestampForRecovery());
        Assert.Equal(60, view.GetStatefulRecoveryWindowInMinutes());
        Assert.Null(view.GetRecoveryInfo());
        Assert.Equal(ProducerScope.Prematch, Assert.Single(view.GetProducerScopes()));
        Assert.Equal("1-pre", view.ToString());
    }

    private static ProducersType Producers() => new(Fixture(), new FixedTimeProvider(Now));

    private static ProducerDescription[] Fixture(
        bool liveActive = true,
        string liveScopes = "live",
        int window = 4320)
        => new[]
        {
            new ProducerDescription(
                Pre, "pre", "Prematch feed", "https://api.example.invalid/v1/pre", true, "prematch", window),
            new ProducerDescription(
                Live, "live", "Live feed", "https://api.example.invalid/v1/live", liveActive, liveScopes, window)
        };

    private static ProducerView Producer(ProducersType producers, long id)
        => producers.GetProducer(id)
            ?? throw new InvalidOperationException(
                string.Create(CultureInfo.InvariantCulture, $"producer {id}"));

    private static ProducerDescription Description(long id, string name, string scopes, bool active)
        => new(id, name, name + " feed", "https://api.example.invalid/v1/" + name, active, scopes, 0);

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _now;

        internal FixedTimeProvider(DateTimeOffset now) => _now = now;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class BlockingTimeProvider : TimeProvider
    {
        private readonly ManualResetEventSlim _entered;
        private readonly ManualResetEventSlim _release;
        private readonly DateTimeOffset _now;

        internal BlockingTimeProvider(ManualResetEventSlim entered, ManualResetEventSlim release, DateTimeOffset now)
        {
            _entered = entered;
            _release = release;
            _now = now;
        }

        public override DateTimeOffset GetUtcNow()
        {
            _entered.Set();
            _release.Wait();
            return _now;
        }
    }
}
