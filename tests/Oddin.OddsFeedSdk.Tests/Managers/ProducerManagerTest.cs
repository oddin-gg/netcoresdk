using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Internal.Configuration;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Managers;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using Oddin.OddsFeedSdk.Managers.Recovery;
using Oddin.OddsFeedSdk.Tests.Configuration;
using Xunit;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;
using RecoveryType = Oddin.OddsFeedSdk.Internal.Producers.Recovery;

namespace Oddin.OddsFeedSdk.Tests.Managers;

public class ProducerManagerTest
{
    private static readonly DateTimeOffset Now = new(2026, 9, 30, 12, 0, 0, TimeSpan.Zero);
    private const string ApiHost = "https://api.example.invalid";
    private const long Pre = 1;
    private const long Live = 2;

    private static readonly TimeZoneInfo UtcPlusTwo = TimeZoneInfo.CreateCustomTimeZone(
        "Test+02", TimeSpan.FromHours(2), "Test+02", "Test+02");

    private static readonly int[] ProducerIds = [1, 2];

    [Fact]
    public void ALiveProducerReadsTheStateAtTheCall()
    {
        var world = Make();
        var held = world.Manager.Get(1);
        Assert.Equal(1, held.Id);
        Assert.Equal("pre", held.Name);
        Assert.Equal("Prematch feed", held.Description);
        Assert.Equal("https://api.example.invalid/v1/pre", held.ApiUrl);
        Assert.True(held.IsAvailable);
        Assert.False(held.IsDisabled);
        Assert.True(held.IsProducerDown);
        Assert.Equal(0, held.LastMessageTimestamp);
        Assert.Equal(0, held.LastProcessedMessageGenTimestamp);
        Assert.Equal(4320, held.StatefulRecoveryWindowInMinutes);
        Assert.Equal(0, held.TimestampForRecovery);
        Assert.Null(held.RecoveryInfo);
        Assert.Equal(new[] { ProducerScope.Prematch }, held.ProducerScopes);
        Assert.Equal(Now.ToUnixTimeMilliseconds(), held.ProcessingQueDelay);

        world.Producers.SetDown(1, false);
        world.Producers.SetLastMessageTimestamp(1, Now.AddSeconds(-5).ToUnixTimeMilliseconds());
        world.Producers.SetLastProcessedMessageGenTimestamp(1, Now.AddSeconds(-3).ToUnixTimeMilliseconds());
        world.Producers.SetProducerState(1, false);
        world.Producers.SetResumePoint(1, Now.AddSeconds(-10).ToUnixTimeMilliseconds());
        world.Producers.SetRecoveryInfo(1, new RecoveryType(1, 2, 3, 4, true));

        Assert.False(held.IsProducerDown);
        Assert.Equal(Now.AddSeconds(-5).ToUnixTimeMilliseconds(), held.LastMessageTimestamp);
        Assert.Equal(Now.AddSeconds(-3).ToUnixTimeMilliseconds(), held.LastProcessedMessageGenTimestamp);
        Assert.Equal(3_000, held.ProcessingQueDelay);
        Assert.True(held.IsDisabled);
        Assert.Equal(Now.AddSeconds(-10).ToUnixTimeMilliseconds(), held.TimestampForRecovery);
        Assert.NotNull(held.RecoveryInfo);
        Assert.Equal(1, held.RecoveryInfo!.After);
        Assert.Equal(2, held.RecoveryInfo.Timestamp);
        Assert.Equal(3, held.RecoveryInfo.RequestId);
        Assert.Equal(4, held.RecoveryInfo.NodeId);
        Assert.True(held.RecoveryInfo.Successful);

        world.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(5_000, held.ProcessingQueDelay);
    }

    [Fact]
    public void IdIsTheListsIdAsACheckedInt()
    {
        var big = (long)int.MaxValue + 1;
        var world = Make(new[]
        {
            new ProducerDescription(big, "big", "Big feed", "https://api.example.invalid/v1/big", true, "prematch", 60),
            new ProducerDescription(int.MaxValue, "max", "Max feed", "https://api.example.invalid/v1/max", true, "prematch", 60)
        });

        var bigProducer = world.Manager.Get(big);
        Assert.Throws<OverflowException>(() => _ = bigProducer.Id);
        Assert.Same(bigProducer, world.Manager.Get(big));
        Assert.Equal(int.MaxValue, world.Manager.Get(int.MaxValue).Id);
    }

    [Theory]
    [InlineData("live|prematch|live|future", new[] { ProducerScope.Live, ProducerScope.Prematch })]
    [InlineData(" PREMATCH | live ", new[] { ProducerScope.Prematch, ProducerScope.Live })]
    [InlineData("other|prematch", new[] { ProducerScope.Prematch })]
    [InlineData("", new ProducerScope[0])]
    public void ProducerScopesAreInListedOrderWithoutDuplicates(string scopes, ProducerScope[] expected)
    {
        var world = Make(new[]
        {
            new ProducerDescription(1, "p", "P feed", "https://api.example.invalid/v1/p", true, scopes, 60)
        });

        Assert.Equal(expected, world.Manager.Get(1).ProducerScopes);
    }

    [Fact]
    public void TimestampForRecoveryIsTheResumePointOnceThereIsOneBeforeThatTheClientsStart()
    {
        var world = Make();
        var held = world.Manager.Get(1);
        Assert.Equal(0, held.TimestampForRecovery);

        var start = Now.AddHours(-1).ToUnixTimeMilliseconds();
        world.Producers.SetProducerRecoveryFromTimestamp(1, start);
        Assert.Equal(start, held.TimestampForRecovery);

        var resume = Now.AddMinutes(-5).ToUnixTimeMilliseconds();
        world.Producers.SetResumePoint(1, resume);
        Assert.Equal(resume, held.TimestampForRecovery);

        world.Producers.SetResumePoint(1, 0);
        Assert.Equal(0, held.TimestampForRecovery);
        Assert.Equal(0, world.Manager.Get(2).TimestampForRecovery);
    }

    [Fact]
    public void RecoveryInfoIsNullBeforeTheFirstAndTheSameObjectUntilTheRecordChanges()
    {
        var world = Make();
        var held = world.Manager.Get(1);
        Assert.Null(held.RecoveryInfo);

        world.Producers.SetRecoveryInfo(1, new RecoveryType(10, 20, 30, 40, true));
        var info = held.RecoveryInfo;
        Assert.NotNull(info);
        Assert.IsType<RecoveryInfo>(info);
        Assert.Equal(10, info!.After);
        Assert.Equal(20, info.Timestamp);
        Assert.Equal(30, info.RequestId);
        Assert.Equal(40, info.NodeId);
        Assert.True(info.Successful);
        Assert.Same(info, held.RecoveryInfo);
        Assert.Same(info, world.Manager.Get(1).RecoveryInfo);

        world.Producers.SetRecoveryInfo(1, new RecoveryType(11, 21, 31, null, false));
        var changed = held.RecoveryInfo;
        Assert.NotSame(info, changed);
        Assert.Equal(11, changed!.After);
        Assert.Equal(21, changed.Timestamp);
        Assert.Equal(31, changed.RequestId);
        Assert.Null(changed.NodeId);
        Assert.False(changed.Successful);
        Assert.Same(changed, held.RecoveryInfo);
    }

    [Fact]
    public void TwoThreadsReadingRecoveryInfoGetTheSameObject()
    {
        var world = Make();
        var held = world.Manager.Get(1);
        world.Producers.SetRecoveryInfo(1, new RecoveryType(1, 2, 3, 4, true));

        const int readers = 2;
        const int reads = 10_000;
        var start = new Barrier(readers);
        var seen = new RecoveryInfo?[readers];
        var mismatches = new ConcurrentQueue<string>();
        var threads = new Thread[readers];
        for (var i = 0; i < readers; i++)
        {
            var index = i;
            threads[i] = new Thread(() =>
            {
                start.SignalAndWait();
                for (var read = 0; read < reads; read++)
                {
                    var info = held.RecoveryInfo as RecoveryInfo;
                    if (info is null)
                    {
                        mismatches.Enqueue("null");
                    }
                    else if (seen[index] is null)
                    {
                        seen[index] = info;
                    }
                    else if (!ReferenceEquals(seen[index], info))
                    {
                        mismatches.Enqueue("a different object");
                    }
                }
            })
            { IsBackground = true };
        }

        foreach (var thread in threads)
        {
            thread.Start();
        }

        foreach (var thread in threads)
        {
            thread.Join();
        }

        Assert.Empty(mismatches);
        Assert.NotNull(seen[0]);
        Assert.Same(seen[0], seen[1]);
    }

    [Fact]
    public void TheManagerGivesOneObjectPerProducerAndProducersCannotBeChangedByACast()
    {
        var world = Make();
        var manager = world.Manager;
        Assert.Equal(ProducerIds, manager.Producers.Select(producer => producer.Id));

        var byId = manager.Get(1);
        Assert.Same(byId, manager.Get("PRE"));
        Assert.Same(byId, manager.Get(1L));
        Assert.Same(byId, manager.Producers.First());
        Assert.Same(manager.Get(2), manager.Get("LiVe"));
        Assert.Same(manager.Get(2), manager.Get(2L));

        Assert.False(manager.Producers is List<IProducer>);
        Assert.False(manager.Producers is IProducer[]);
        var list = Assert.IsAssignableFrom<IList<IProducer>>(manager.Producers);
        Assert.Throws<NotSupportedException>(() => list.Add(byId));
        Assert.Throws<NotSupportedException>(() => list.Insert(0, byId));
        Assert.Throws<NotSupportedException>(() => list[0] = byId);
        Assert.Throws<NotSupportedException>(() => list.Remove(byId));
        Assert.Throws<NotSupportedException>(() => list.Clear());
        Assert.Equal(2, manager.Producers.Count);
        Assert.Equal(ProducerIds, manager.Producers.Select(producer => producer.Id));
    }

    [Fact]
    public void NamesMatchIgnoringCaseAndNullMatchesNothing()
    {
        var world = Make();
        var manager = world.Manager;
        Assert.True(manager.Exists("pre"));
        Assert.True(manager.Exists("PRE"));
        Assert.True(manager.Exists("Live"));
        Assert.False(manager.Exists("other"));
        Assert.False(manager.Exists((string?)null));
        Assert.False(manager.Exists(3));
        Assert.False(manager.Exists(-1));

        Assert.Equal(1, manager.Get("PrE").Id);
        Assert.Equal(2, manager.Get("live").Id);
        var unknown = manager.Get((string?)null);
        Assert.Equal(SdkDefaults.UnknownProducerId, unknown.Id);
        Assert.Equal(SdkDefaults.UnknownProducerId, manager.Get("other").Id);
        Assert.Equal(SdkDefaults.UnknownProducerId, manager.Get(3).Id);
        Assert.Equal(SdkDefaults.UnknownProducerId, manager.Get(0).Id);
        Assert.Equal(SdkDefaults.UnknownProducerId, manager.Get(-5).Id);
        Assert.Equal(SdkDefaults.UnknownProducerId, manager.Get(3L).Id);
        Assert.Same(unknown, manager.Get(3));
        Assert.Same(unknown, manager.Get("other"));
    }

    [Fact]
    public void TheUnknownProducerHasTheValuesOf1139ExceptThatItIsDisabled()
    {
        var world = Make();
        var unknown = world.Manager.Get(12345);
        Assert.Equal(SdkDefaults.UnknownProducerId, unknown.Id);
        Assert.Equal("Unknown", unknown.Name);
        Assert.Equal("Unknown producer", unknown.Description);
        Assert.True(unknown.IsAvailable);
        Assert.True(unknown.IsDisabled);
        Assert.True(unknown.IsProducerDown);
        Assert.Equal(ApiHost, unknown.ApiUrl);
        Assert.Equal(new[] { ProducerScope.Live, ProducerScope.Prematch }, unknown.ProducerScopes);
        Assert.Equal(SdkDefaults.StatefulRecoveryWindowInMinutes, unknown.StatefulRecoveryWindowInMinutes);
        Assert.Equal(0, unknown.LastMessageTimestamp);
        Assert.Equal(0, unknown.LastProcessedMessageGenTimestamp);
        Assert.Equal(0, unknown.TimestampForRecovery);
        Assert.Null(unknown.RecoveryInfo);
        Assert.Equal(Now.ToUnixTimeMilliseconds(), unknown.ProcessingQueDelay);
        world.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(Now.AddSeconds(5).ToUnixTimeMilliseconds(), unknown.ProcessingQueDelay);
        Assert.False(world.Manager.Exists(12345));
        Assert.False(world.Manager.Exists("Unknown"));
    }

    [Fact]
    public void AddTimestampBeforeDisconnectSetsTheRecoveryStart()
    {
        var world = Make();
        var held = world.Manager.Get(1);
        var when = Now.AddHours(-1).UtcDateTime;

        world.Manager.AddTimestampBeforeDisconnect(1, when);
        Assert.Equal(Millis(when), held.TimestampForRecovery);
        Assert.Equal(Millis(when), world.Producers.RecoveryFrom(1));

        world.Manager.RemoveTimestampBeforeDisconnect(1);
        Assert.Equal(0, held.TimestampForRecovery);
        Assert.Equal(0, world.Producers.RecoveryFrom(1));
    }

    [Fact]
    public void AddTimestampBeforeDisconnectRefusesAnIdOfZeroOrLessBeforeTheTime()
    {
        var world = Make();
        var future = Now.AddMinutes(1).UtcDateTime;
        foreach (var id in new[] { 0, -1 })
        {
            var exception = Assert.Throws<ArgumentException>(
                () => world.Manager.AddTimestampBeforeDisconnect(id, future));
            Assert.Null(exception.ParamName);
            Assert.Equal("Producer id must be a positive integer!", exception.Message);
        }

        Assert.Equal(0, world.Manager.Get(1).TimestampForRecovery);
    }

    [Fact]
    public void AddTimestampBeforeDisconnectRefusesATimeInTheFuture()
    {
        var world = Make();
        var future = Now.AddTicks(1).UtcDateTime;
        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => world.Manager.AddTimestampBeforeDisconnect(1, future));
        Assert.Equal("timestamp", exception.ParamName);
        Assert.StartsWith($"The value {future} specifies the time in the future", exception.Message);
        Assert.Equal(0, world.Manager.Get(1).TimestampForRecovery);

        // exactly now is not in the future
        world.Manager.AddTimestampBeforeDisconnect(1, Now.UtcDateTime);
        Assert.Equal(Now.ToUnixTimeMilliseconds(), world.Manager.Get(1).TimestampForRecovery);
    }

    [Fact]
    public void AddTimestampBeforeDisconnectAcceptsTheWindowEdgeAndRefusesOlder()
    {
        var world = Make();
        var edge = Now.AddMinutes(-4320).UtcDateTime;
        world.Manager.AddTimestampBeforeDisconnect(1, edge);
        Assert.Equal(Millis(edge), world.Manager.Get(1).TimestampForRecovery);

        var older = edge.AddTicks(-1);
        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => world.Manager.AddTimestampBeforeDisconnect(1, older));
        Assert.Equal("timestamp", exception.ParamName);
        var oldest = Now.AddMinutes(-4320).UtcDateTime;
        Assert.StartsWith(
            $"The value {older} specifies the time too far in the past. Timestamp must be greater then {oldest}",
            exception.Message);
        Assert.Equal(Millis(edge), world.Manager.Get(1).TimestampForRecovery);
    }

    [Fact]
    public void AddTimestampBeforeDisconnectRefusesATimeAtOrBefore1970()
    {
        // a window of 60 years would accept 1970, so only the 1970 rule refuses it
        var world = Make(new[]
        {
            new ProducerDescription(Pre, "pre", "Prematch feed", "https://api.example.invalid/v1/pre", true, "prematch",
                60 * 365 * 24 * 60)
        });
        var epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (var tooOld in new[] { epoch, epoch.AddTicks(-1) })
        {
            var exception = Assert.Throws<ArgumentOutOfRangeException>(
                () => world.Manager.AddTimestampBeforeDisconnect(1, tooOld));
            Assert.Equal("timestamp", exception.ParamName);
            Assert.StartsWith($"The value {tooOld} specifies the time too far in the past.", exception.Message);
            Assert.False(world.Producers.FullSnapshotAtStart(1));
        }

        var after = epoch.AddMilliseconds(1);
        world.Manager.AddTimestampBeforeDisconnect(1, after);
        Assert.Equal(Millis(after), world.Manager.Get(1).TimestampForRecovery);

        // a window longer than the calendar still refuses a time before 1970 with the too-old exception
        var huge = Make(new[]
        {
            new ProducerDescription(Pre, "pre", "Prematch feed", "https://api.example.invalid/v1/pre", true, "prematch",
                int.MaxValue)
        });
        var longAgo = new DateTime(1960, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var longAgoException = Assert.Throws<ArgumentOutOfRangeException>(
            () => huge.Manager.AddTimestampBeforeDisconnect(1, longAgo));
        Assert.Equal("timestamp", longAgoException.ParamName);
        Assert.StartsWith($"The value {longAgo} specifies the time too far in the past.", longAgoException.Message);
    }

    [Fact]
    public void AddTimestampBeforeDisconnectClampsTimesOutsideTheCalendarToTheRange()
    {
        // default(DateTime) in a zone ahead of UTC would be an instant before DateTimeOffset.MinValue
        var ahead = Make(zone: UtcPlusTwo);
        var tooOld = default(DateTime);
        var oldest = DateTime.SpecifyKind(Now.AddDays(-3).AddHours(2).DateTime, DateTimeKind.Local);
        var oldException = Assert.Throws<ArgumentOutOfRangeException>(
            () => ahead.Manager.AddTimestampBeforeDisconnect(1, tooOld));
        Assert.Equal("timestamp", oldException.ParamName);
        Assert.StartsWith(
            $"The value {tooOld} specifies the time too far in the past. Timestamp must be greater then {oldest}",
            oldException.Message);
        Assert.Equal(0, ahead.Manager.Get(1).TimestampForRecovery);

        // DateTime.MaxValue of kind Unspecified in a zone behind UTC would be an instant after DateTimeOffset.MaxValue
        var behind = Make(zone: TimeZoneInfo.CreateCustomTimeZone(
            "Test-02", TimeSpan.FromHours(-2), "Test-02", "Test-02"));
        var future = DateTime.MaxValue;
        var futureException = Assert.Throws<ArgumentOutOfRangeException>(
            () => behind.Manager.AddTimestampBeforeDisconnect(1, future));
        Assert.Equal("timestamp", futureException.ParamName);
        Assert.StartsWith(
            $"The value {future} specifies the time in the future",
            futureException.Message);
        Assert.Equal(0, behind.Manager.Get(1).TimestampForRecovery);
    }

    [Fact]
    public void AddTimestampBeforeDisconnectTakesTheEarlierInstantOfARepeatedHour()
    {
        var world = Make(zone: DaylightZone(), now: new DateTimeOffset(2026, 10, 25, 12, 0, 0, TimeSpan.Zero));

        // 02:30 local stands for 00:30 UTC (daylight, +2) and 01:30 UTC (standard, +1): the earlier is taken
        foreach (var kind in new[] { DateTimeKind.Local, DateTimeKind.Unspecified })
        {
            var repeated = DateTime.SpecifyKind(new DateTime(2026, 10, 25, 2, 30, 0), kind);
            world.Manager.AddTimestampBeforeDisconnect(1, repeated);
            Assert.Equal(
                new DateTimeOffset(2026, 10, 25, 0, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
                world.Manager.Get(1).TimestampForRecovery);
        }

        // just before the repeated hour: 01:30 local is 23:30 UTC the day before (+2)
        var before = DateTime.SpecifyKind(new DateTime(2026, 10, 25, 1, 30, 0), DateTimeKind.Unspecified);
        world.Manager.AddTimestampBeforeDisconnect(1, before);
        Assert.Equal(
            new DateTimeOffset(2026, 10, 24, 23, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            world.Manager.Get(1).TimestampForRecovery);

        // just after the repeated hour: 03:30 local is 02:30 UTC (+1)
        var after = DateTime.SpecifyKind(new DateTime(2026, 10, 25, 3, 30, 0), DateTimeKind.Unspecified);
        world.Manager.AddTimestampBeforeDisconnect(1, after);
        Assert.Equal(
            new DateTimeOffset(2026, 10, 25, 2, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            world.Manager.Get(1).TimestampForRecovery);

        // a UTC time is its own instant
        var utc = new DateTime(2026, 10, 25, 1, 30, 0, DateTimeKind.Utc);
        world.Manager.AddTimestampBeforeDisconnect(1, utc);
        Assert.Equal(
            new DateTimeOffset(2026, 10, 25, 1, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            world.Manager.Get(1).TimestampForRecovery);
    }

    [Fact]
    public void AddTimestampBeforeDisconnectTakesTheEarlierInstantOfASkippedHour()
    {
        // clocks go forward 2026-03-29 02:00 +01:00 (01:00 UTC); now is 03:40 local
        var now = new DateTimeOffset(2026, 3, 29, 1, 40, 0, TimeSpan.Zero);
        var world = Make(zone: DaylightZone(), now: now);

        // 02:30 local does not exist: the earlier instant is with the larger offset (+2)
        foreach (var kind in new[] { DateTimeKind.Local, DateTimeKind.Unspecified })
        {
            var skipped = DateTime.SpecifyKind(new DateTime(2026, 3, 29, 2, 30, 0), kind);
            world.Manager.AddTimestampBeforeDisconnect(1, skipped);
            Assert.Equal(
                new DateTimeOffset(2026, 3, 29, 0, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
                world.Manager.Get(1).TimestampForRecovery);
        }

        // just before the skipped hour: 01:30 local is 00:30 UTC (+1)
        var before = DateTime.SpecifyKind(new DateTime(2026, 3, 29, 1, 30, 0), DateTimeKind.Unspecified);
        world.Manager.AddTimestampBeforeDisconnect(1, before);
        Assert.Equal(
            new DateTimeOffset(2026, 3, 29, 0, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            world.Manager.Get(1).TimestampForRecovery);

        // just after the skipped hour: 03:30 local is 01:30 UTC (+2)
        var after = DateTime.SpecifyKind(new DateTime(2026, 3, 29, 3, 30, 0), DateTimeKind.Unspecified);
        world.Manager.AddTimestampBeforeDisconnect(1, after);
        Assert.Equal(
            new DateTimeOffset(2026, 3, 29, 1, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            world.Manager.Get(1).TimestampForRecovery);

        // a UTC time is its own instant
        var utc = new DateTime(2026, 3, 29, 1, 30, 0, DateTimeKind.Utc);
        world.Manager.AddTimestampBeforeDisconnect(1, utc);
        Assert.Equal(
            new DateTimeOffset(2026, 3, 29, 1, 30, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            world.Manager.Get(1).TimestampForRecovery);
    }

    [Fact]
    public void AnHourAgoByTheLocalWallClockAfterSpringForwardDoesNotAskForLess()
    {
        // clocks go forward 2026-03-29 02:00 +01:00 (01:00 UTC); now is 03:10 local, ten minutes later
        var now = new DateTimeOffset(2026, 3, 29, 1, 10, 0, TimeSpan.Zero);
        var world = Make(zone: DaylightZone(), now: now);

        // DateTime.Now.AddHours(-1) at 03:10 local: the wall time 02:10, which the zone skipped
        var wall = new DateTime(2026, 3, 29, 3, 10, 0, DateTimeKind.Local).AddHours(-1);
        world.Manager.AddTimestampBeforeDisconnect(1, wall);

        var meant = now.AddHours(-1).ToUnixTimeMilliseconds();
        Assert.True(
            world.Manager.Get(1).TimestampForRecovery <= meant,
            $"start {world.Manager.Get(1).TimestampForRecovery}, an hour ago {meant}");
    }

    [Fact]
    public void HalfAnHourAgoByTheLocalWallClockAfterSpringForwardIsTaken()
    {
        var now = new DateTimeOffset(2026, 3, 29, 1, 10, 0, TimeSpan.Zero);
        var world = Make(zone: DaylightZone(), now: now);

        var wall = new DateTime(2026, 3, 29, 3, 10, 0, DateTimeKind.Local).AddMinutes(-30);

        Assert.Null(Record.Exception(() => world.Manager.AddTimestampBeforeDisconnect(1, wall)));
    }

    [Fact]
    public void AddTimestampBeforeDisconnectTakesTheEarlierInstantOfASkippedHalfHour()
    {
        // clocks go forward 30 minutes on 2026-10-04 at 02:00 +10:30 (15:30 UTC on the 3rd)
        var now = new DateTimeOffset(2026, 10, 3, 15, 40, 0, TimeSpan.Zero);
        var world = Make(zone: HalfHourDaylightZone(), now: now);

        // 02:10 local does not exist: the earlier instant is with the larger offset (+11:00)
        foreach (var kind in new[] { DateTimeKind.Local, DateTimeKind.Unspecified })
        {
            var skipped = DateTime.SpecifyKind(new DateTime(2026, 10, 4, 2, 10, 0), kind);
            world.Manager.AddTimestampBeforeDisconnect(1, skipped);
            Assert.Equal(
                new DateTimeOffset(2026, 10, 3, 15, 10, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
                world.Manager.Get(1).TimestampForRecovery);
        }

        // just before the skipped half hour: 01:50 local is 15:20 UTC the day before (+10:30)
        var before = DateTime.SpecifyKind(new DateTime(2026, 10, 4, 1, 50, 0), DateTimeKind.Unspecified);
        world.Manager.AddTimestampBeforeDisconnect(1, before);
        Assert.Equal(
            new DateTimeOffset(2026, 10, 3, 15, 20, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            world.Manager.Get(1).TimestampForRecovery);

        // just after the skipped half hour: 02:40 local is 15:40 UTC (+11:00)
        var after = DateTime.SpecifyKind(new DateTime(2026, 10, 4, 2, 40, 0), DateTimeKind.Unspecified);
        world.Manager.AddTimestampBeforeDisconnect(1, after);
        Assert.Equal(
            new DateTimeOffset(2026, 10, 3, 15, 40, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            world.Manager.Get(1).TimestampForRecovery);
    }

    [Fact]
    public void AddTimestampBeforeDisconnectComparesInstantsInTheClocksZone()
    {
        var world = Make(zone: UtcPlusTwo);
        var utcPast = Now.AddMinutes(-30).UtcDateTime;
        world.Manager.AddTimestampBeforeDisconnect(1, utcPast);
        Assert.Equal(Millis(utcPast), world.Manager.Get(1).TimestampForRecovery);

        // 12:30 UTC is 14:30 in the clock's zone: its wall time is behind the local now, but its instant is ahead
        var utcFuture = Now.AddMinutes(30).UtcDateTime;
        var future = Assert.Throws<ArgumentOutOfRangeException>(
            () => world.Manager.AddTimestampBeforeDisconnect(1, utcFuture));
        Assert.Equal("timestamp", future.ParamName);
        Assert.Equal(Millis(utcPast), world.Manager.Get(1).TimestampForRecovery);

        // the clock's local wall time is 14:00; 13:30 local is 11:30 UTC, 30 minutes ago
        var localPast = DateTime.SpecifyKind(Now.AddHours(2).AddMinutes(-30).DateTime, DateTimeKind.Local);
        world.Manager.AddTimestampBeforeDisconnect(1, localPast);
        Assert.Equal(Now.AddMinutes(-30).ToUnixTimeMilliseconds(), world.Manager.Get(1).TimestampForRecovery);

        var unspecifiedPast = DateTime.SpecifyKind(Now.AddHours(2).AddMinutes(-30).DateTime, DateTimeKind.Unspecified);
        world.Manager.AddTimestampBeforeDisconnect(1, unspecifiedPast);
        Assert.Equal(Now.AddMinutes(-30).ToUnixTimeMilliseconds(), world.Manager.Get(1).TimestampForRecovery);

        var localFuture = DateTime.SpecifyKind(Now.AddHours(2).AddMinutes(30).DateTime, DateTimeKind.Local);
        Assert.Throws<ArgumentOutOfRangeException>(
            () => world.Manager.AddTimestampBeforeDisconnect(1, localFuture));
        var unspecifiedFuture = DateTime.SpecifyKind(Now.AddHours(2).AddMinutes(30).DateTime, DateTimeKind.Unspecified);
        Assert.Throws<ArgumentOutOfRangeException>(
            () => world.Manager.AddTimestampBeforeDisconnect(1, unspecifiedFuture));
    }

    [Fact]
    public void AddTimestampBeforeDisconnectWritesTheOldestTimeInTheKindOfTheGivenTime()
    {
        var world = Make(zone: UtcPlusTwo);
        var window = TimeSpan.FromMinutes(4320);
        var oldestInstant = Now - window;

        var utcGiven = oldestInstant.UtcDateTime.AddTicks(-1);
        var utcException = Assert.Throws<ArgumentOutOfRangeException>(
            () => world.Manager.AddTimestampBeforeDisconnect(1, utcGiven));
        var utcOldest = oldestInstant.UtcDateTime;
        Assert.StartsWith(
            $"The value {utcGiven} specifies the time too far in the past. Timestamp must be greater then {utcOldest}",
            utcException.Message);

        var localGiven = DateTime.SpecifyKind(
            oldestInstant.ToOffset(TimeSpan.FromHours(2)).DateTime.AddTicks(-1),
            DateTimeKind.Local);
        var localException = Assert.Throws<ArgumentOutOfRangeException>(
            () => world.Manager.AddTimestampBeforeDisconnect(1, localGiven));
        var localOldest = DateTime.SpecifyKind(
            oldestInstant.ToOffset(TimeSpan.FromHours(2)).DateTime,
            DateTimeKind.Local);
        Assert.StartsWith(
            $"The value {localGiven} specifies the time too far in the past. Timestamp must be greater then {localOldest}",
            localException.Message);

        var unspecifiedGiven = DateTime.SpecifyKind(localGiven, DateTimeKind.Unspecified);
        var unspecifiedException = Assert.Throws<ArgumentOutOfRangeException>(
            () => world.Manager.AddTimestampBeforeDisconnect(1, unspecifiedGiven));
        Assert.StartsWith(
            $"The value {unspecifiedGiven} specifies the time too far in the past. Timestamp must be greater then {localOldest}",
            unspecifiedException.Message);
    }

    [Fact]
    public void AddTimestampBeforeDisconnectChecksTheWindowEdgeInTheClocksZone()
    {
        var world = Make(zone: UtcPlusTwo);
        var edgeLocal = DateTime.SpecifyKind(
            Now.AddHours(2).AddMinutes(-4320).DateTime,
            DateTimeKind.Unspecified);
        world.Manager.AddTimestampBeforeDisconnect(1, edgeLocal);
        Assert.Equal(Now.AddMinutes(-4320).ToUnixTimeMilliseconds(), world.Manager.Get(1).TimestampForRecovery);
        Assert.Throws<ArgumentOutOfRangeException>(
            () => world.Manager.AddTimestampBeforeDisconnect(1, edgeLocal.AddTicks(-1)));
    }

    [Fact]
    public void AddTimestampBeforeDisconnectChecksAnUnknownIdWithTheUnknownProducersWindowAndChangesNothing()
    {
        var world = Make(new[]
        {
            new ProducerDescription(Pre, "pre", "Prematch feed", "https://api.example.invalid/v1/pre", true, "prematch", 60)
        });
        var held = world.Manager.Get(1);
        const int unknownId = 12345;

        Assert.Throws<ArgumentOutOfRangeException>(
            () => world.Manager.AddTimestampBeforeDisconnect(unknownId, Now.AddMinutes(1).UtcDateTime));

        // four days ago is outside the unknown producer's 4320 minutes: the refusal gives the
        // unknown producer's window, three days ago, not the known producer's 60 minutes
        var tooOld = Now.AddDays(-4).UtcDateTime;
        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => world.Manager.AddTimestampBeforeDisconnect(unknownId, tooOld));
        Assert.Equal("timestamp", exception.ParamName);
        Assert.StartsWith(
            $"The value {tooOld} specifies the time too far in the past. Timestamp must be greater then {Now.AddDays(-3).UtcDateTime}",
            exception.Message);

        // inside the unknown producer's window, though outside the known producer's 60 minutes
        var accepted = Now.AddDays(-1).UtcDateTime;
        world.Manager.AddTimestampBeforeDisconnect(unknownId, accepted);
        Assert.Equal(0, held.TimestampForRecovery);
        Assert.Equal(0, world.Manager.Get(unknownId).TimestampForRecovery);
        Assert.False(world.Producers.FullSnapshotAtStart(unknownId));
    }

    [Fact]
    public void AddTimestampBeforeDisconnectRecordsAFullSnapshotWhenRefusedAsTooOld()
    {
        var world = Make(new[]
        {
            new ProducerDescription(Pre, "pre", "Prematch feed", "https://api.example.invalid/v1/pre", true, "prematch", 180)
        });
        var tooOld = Now.AddHours(-4).UtcDateTime;
        Assert.Throws<ArgumentOutOfRangeException>(
            () => world.Manager.AddTimestampBeforeDisconnect(1, tooOld));
        Assert.True(world.Producers.FullSnapshotAtStart(1));

        var accepted = Now.AddHours(-1).UtcDateTime;
        world.Manager.AddTimestampBeforeDisconnect(1, accepted);
        Assert.False(world.Producers.FullSnapshotAtStart(1));

        var noWindow = Make(new[]
        {
            new ProducerDescription(Pre, "pre", "Prematch feed", "https://api.example.invalid/v1/pre", true, "prematch", 0)
        });
        Assert.Throws<ArgumentOutOfRangeException>(
            () => noWindow.Manager.AddTimestampBeforeDisconnect(1, tooOld));
        Assert.False(noWindow.Producers.FullSnapshotAtStart(1));
    }

    [Fact]
    public void AddTimestampBeforeDisconnectThrowsAfterTheFeedIsOpened()
    {
        var world = Make();
        ((IProducerManager)world.Manager).Lock();
        var saved = Now.AddHours(-1).UtcDateTime;

        foreach (var call in new Action[]
                 {
                     () => world.Manager.AddTimestampBeforeDisconnect(1, saved),
                     () => world.Manager.AddTimestampBeforeDisconnect(0, saved),
                     () => world.Manager.AddTimestampBeforeDisconnect(1, Now.AddDays(1).UtcDateTime),
                     () => world.Manager.AddTimestampBeforeDisconnect(1, Now.AddDays(-10).UtcDateTime)
                 })
        {
            var exception = Assert.Throws<InvalidOperationException>(call);
            Assert.Equal("Producers cannot be changed after the feed was opened!", exception.Message);
        }

        Assert.Equal(0, world.Manager.Get(1).TimestampForRecovery);

        var opened = Make();
        opened.Producers.Opened();
        Assert.Throws<InvalidOperationException>(
            () => opened.Manager.AddTimestampBeforeDisconnect(1, saved));
        Assert.Equal(0, opened.Manager.Get(1).TimestampForRecovery);
    }

    [Fact]
    public void RemoveTimestampBeforeDisconnectClearsTheStartAndChecksTheOpenThenTheId()
    {
        var world = Make();
        var saved = Now.AddHours(-1).UtcDateTime;
        world.Manager.AddTimestampBeforeDisconnect(1, saved);
        world.Manager.RemoveTimestampBeforeDisconnect(1);
        Assert.Equal(0, world.Manager.Get(1).TimestampForRecovery);

        world.Producers.SetProducerRecoveryFromTimestamp(1, Millis(saved));
        world.Manager.RemoveTimestampBeforeDisconnect(1);
        Assert.Equal(0, world.Manager.Get(1).TimestampForRecovery);

        foreach (var id in new[] { 0, -1 })
        {
            var exception = Assert.Throws<ArgumentException>(
                () => world.Manager.RemoveTimestampBeforeDisconnect(id));
            Assert.Null(exception.ParamName);
            Assert.Equal("Producer id must be a positive integer!", exception.Message);
        }

        world.Manager.AddTimestampBeforeDisconnect(1, saved);
        world.Manager.RemoveTimestampBeforeDisconnect(12345);
        Assert.Equal(Millis(saved), world.Manager.Get(1).TimestampForRecovery);

        ((IProducerManager)world.Manager).Lock();
        foreach (var call in new Action[]
                 {
                     () => world.Manager.RemoveTimestampBeforeDisconnect(1),
                     () => world.Manager.RemoveTimestampBeforeDisconnect(0)
                 })
        {
            var exception = Assert.Throws<InvalidOperationException>(call);
            Assert.Equal("Producers cannot be changed after the feed was opened!", exception.Message);
        }

        Assert.Equal(Millis(saved), world.Manager.Get(1).TimestampForRecovery);
    }

    [Fact]
    public void DisableProducerDisablesTheProducerAndLeavesUnknownIdsAlone()
    {
        var world = Make();
        var held = world.Manager.Get(1);
        Assert.False(held.IsDisabled);

        world.Manager.DisableProducer(1);
        Assert.True(held.IsDisabled);
        Assert.True(world.Manager.Get(1).IsDisabled);
        Assert.False(world.Producers.IsProducerEnabled(1));

        world.Manager.DisableProducer(1);
        world.Manager.DisableProducer(0);
        world.Manager.DisableProducer(-5);
        world.Manager.DisableProducer(12345);
        Assert.True(held.IsDisabled);
        Assert.False(world.Manager.Get(2).IsDisabled);
        Assert.True(world.Manager.Get(12345).IsDisabled);
    }

    [Fact]
    public void DisableProducerThrowsAfterTheFeedIsOpened()
    {
        var world = Make();
        ((IProducerManager)world.Manager).Lock();
        var exception = Assert.Throws<InvalidOperationException>(() => world.Manager.DisableProducer(1));
        Assert.Equal("Producers cannot be changed after the feed was opened!", exception.Message);
        Assert.False(world.Manager.Get(1).IsDisabled);

        var opened = Make();
        opened.Producers.Opened();
        Assert.Throws<InvalidOperationException>(() => opened.Manager.DisableProducer(1));
        Assert.False(opened.Manager.Get(1).IsDisabled);
    }

    [Fact]
    public void AnInactiveProducerIsUnavailableAndDisabled()
    {
        var world = Make(new[]
        {
            new ProducerDescription(Pre, "pre", "Prematch feed", "https://api.example.invalid/v1/pre", false, "prematch", 60)
        });
        var producer = world.Manager.Get(1);
        Assert.False(producer.IsAvailable);
        Assert.True(producer.IsDisabled);
        Assert.False(world.Manager.Get(1L).IsAvailable);
        Assert.True(world.Manager.Get(1L).IsDisabled);
    }

    [Fact]
    public void LockOpensTheProducersWhenOneIsAvailableAndEnabledAndThrowsOtherwise()
    {
        var world = Make();
        var manager = (IProducerManager)world.Manager;
        manager.Lock();
        manager.Lock();
        Assert.Throws<InvalidOperationException>(() => manager.DisableProducer(1));
        Assert.Throws<InvalidOperationException>(
            () => manager.AddTimestampBeforeDisconnect(1, Now.AddHours(-1).UtcDateTime));

        var allDisabled = Make();
        allDisabled.Manager.DisableProducer(1);
        allDisabled.Manager.DisableProducer(2);
        var disabled = Assert.Throws<InvalidOperationException>(() => ((IProducerManager)allDisabled.Manager).Lock());
        Assert.Equal("No producer available or all are disabled.", disabled.Message);
        // a refused open leaves the producers changeable
        allDisabled.Manager.AddTimestampBeforeDisconnect(1, Now.AddHours(-1).UtcDateTime);

        var inactive = Make(new[]
        {
            new ProducerDescription(Pre, "pre", "Prematch feed", "https://api.example.invalid/v1/pre", false, "prematch", 60)
        });
        var none = Assert.Throws<InvalidOperationException>(() => ((IProducerManager)inactive.Manager).Lock());
        Assert.Equal("No producer available or all are disabled.", none.Message);
        inactive.Manager.AddTimestampBeforeDisconnect(1, Now.AddHours(-1).UtcDateTime);

        // enabled but not available in the list does not open the producers
        var inactiveEnabled = Make(new[]
        {
            new ProducerDescription(Pre, "pre", "Prematch feed", "https://api.example.invalid/v1/pre", false, "prematch", 60)
        });
        inactiveEnabled.Producers.SetProducerState(1, true);
        var unavailable = Assert.Throws<InvalidOperationException>(
            () => ((IProducerManager)inactiveEnabled.Manager).Lock());
        Assert.Equal("No producer available or all are disabled.", unavailable.Message);

        var noneAtAll = Make(Array.Empty<ProducerDescription>());
        var empty = Assert.Throws<InvalidOperationException>(() => ((IProducerManager)noneAtAll.Manager).Lock());
        Assert.Equal("No producer available or all are disabled.", empty.Message);

        var oneActive = Make(new[]
        {
            new ProducerDescription(Pre, "pre", "Prematch feed", "https://api.example.invalid/v1/pre", false, "prematch", 60),
            new ProducerDescription(Live, "live", "Live feed", "https://api.example.invalid/v1/live", true, "live", 60)
        });
        ((IProducerManager)oneActive.Manager).Lock();
        Assert.Throws<InvalidOperationException>(() => oneActive.Manager.DisableProducer(2));
    }

    [Fact]
    public void AStartThatPassedTheOpenCheckBeforeTheOpenThrowsAndChangesNothing()
    {
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var clock = new BlockingOnceTimeProvider(Now, entered, release);
        var producers = new ProducersType(Fixture(), clock);
        var manager = new ProducerManager(producers, Settings(), clock);
        Exception? failure = null;
        var start = new Thread(() =>
        {
            try
            {
                manager.AddTimestampBeforeDisconnect(1, Now.AddHours(-1).UtcDateTime);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        })
        { IsBackground = true };
        start.Start();
        entered.Wait(TestContext.Current.CancellationToken);
        // the start passed the outer open check and waits in the future check; the open lands meanwhile
        ((IProducerManager)manager).Lock();
        release.Set();
        start.Join();

        Assert.IsType<InvalidOperationException>(failure);
        Assert.Equal("Producers cannot be changed after the feed was opened!", failure!.Message);
        Assert.Equal(0, manager.Get(1).TimestampForRecovery);
    }

    [Fact]
    public void AnOpenThatRacesADisableWaitsForItAndTheDisableLandsBeforeTheOpen()
    {
        var world = Make();
        var inWrite = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        var cancellation = TestContext.Current.CancellationToken;
        world.Producers.AfterStateWritten = () =>
        {
            inWrite.Set();
            release.Wait(cancellation);
        };
        Exception? openFailure = null;
        var disable = new Thread(() => world.Manager.DisableProducer(1)) { IsBackground = true };
        var open = new Thread(() =>
        {
            try
            {
                ((IProducerManager)world.Manager).Lock();
            }
            catch (Exception exception)
            {
                openFailure = exception;
            }
        })
        { IsBackground = true };
        try
        {
            disable.Start();
            inWrite.Wait(cancellation);
            open.Start();
            SpinWait.SpinUntil(() => (open.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) != 0);
            Assert.True((open.ThreadState & ThreadState.WaitSleepJoin) != 0, "the open waits for the disable under way");
        }
        finally
        {
            release.Set();
        }

        disable.Join();
        open.Join();
        Assert.Null(openFailure);
        Assert.True(world.Manager.Get(1).IsDisabled);
        Assert.Throws<InvalidOperationException>(() => world.Manager.DisableProducer(2));
        Assert.Throws<InvalidOperationException>(
            () => world.Manager.AddTimestampBeforeDisconnect(2, Now.AddHours(-1).UtcDateTime));

        // the racing disable removes the last enabled producer: the open waits, then throws
        var last = Make();
        last.Manager.DisableProducer(1);
        var lastInWrite = new ManualResetEventSlim(false);
        var lastRelease = new ManualResetEventSlim(false);
        last.Producers.AfterStateWritten = () =>
        {
            lastInWrite.Set();
            lastRelease.Wait(cancellation);
        };
        Exception? lastOpenFailure = null;
        var lastDisable = new Thread(() => last.Manager.DisableProducer(2)) { IsBackground = true };
        var lastOpen = new Thread(() =>
        {
            try
            {
                ((IProducerManager)last.Manager).Lock();
            }
            catch (Exception exception)
            {
                lastOpenFailure = exception;
            }
        })
        { IsBackground = true };
        try
        {
            lastDisable.Start();
            lastInWrite.Wait(cancellation);
            lastOpen.Start();
            SpinWait.SpinUntil(() => (lastOpen.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) != 0);
            Assert.True(
                (lastOpen.ThreadState & ThreadState.WaitSleepJoin) != 0,
                "the open waits for the disable under way");
        }
        finally
        {
            lastRelease.Set();
        }

        lastDisable.Join();
        lastOpen.Join();
        var refused = Assert.IsType<InvalidOperationException>(lastOpenFailure);
        Assert.Equal("No producer available or all are disabled.", refused.Message);
        Assert.False(last.Producers.IsProducerEnabled(1));
        Assert.False(last.Producers.IsProducerEnabled(2));
        // a refused open leaves the producers changeable
        last.Manager.AddTimestampBeforeDisconnect(1, Now.AddHours(-1).UtcDateTime);
        Assert.Equal(Now.AddHours(-1).ToUnixTimeMilliseconds(), last.Manager.Get(1).TimestampForRecovery);
    }

    [Fact]
    public void AnOpenChecksAndOpensInOneStepWhileADisableWaits()
    {
        var world = Make(new[]
        {
            new ProducerDescription(Pre, "pre", "Prematch feed", "https://api.example.invalid/v1/pre", true, "prematch", 60)
        });
        Exception? disableFailure = null;
        var disable = new Thread(() =>
        {
            try
            {
                world.Manager.DisableProducer(1);
            }
            catch (Exception exception)
            {
                disableFailure = exception;
            }
        })
        { IsBackground = true };
        world.Producers.AfterOpenChecked = () =>
        {
            disable.Start();
            SpinWait.SpinUntil(
                () => (disable.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) != 0);
            Assert.True(
                (disable.ThreadState & ThreadState.WaitSleepJoin) != 0,
                "the disable waits for the open under way");
        };

        ((IProducerManager)world.Manager).Lock();
        disable.Join();

        var thrown = Assert.IsType<InvalidOperationException>(disableFailure);
        Assert.Equal("Producers cannot be changed after the feed was opened!", thrown.Message);
        Assert.False(world.Manager.Get(1).IsDisabled);
    }

    private static World Make(
        ProducerDescription[]? descriptions = null,
        TimeZoneInfo? zone = null,
        DateTimeOffset? now = null)
    {
        var clock = new FakeTimeProvider(now ?? Now);
        if (zone is not null)
        {
            clock.SetLocalTimeZone(zone);
        }

        var producers = new ProducersType(descriptions ?? Fixture(), clock);
        var manager = new ProducerManager(producers, Settings(), clock);
        return new World(manager, producers, clock);
    }

    private static FeedSettings Settings()
        => FeedSettings.From(new TestFeedConfiguration { ApiHost = ApiHost });

    private static long Millis(DateTime value) => new DateTimeOffset(value).ToUnixTimeMilliseconds();

    private static TimeZoneInfo DaylightZone()
    {
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            DateTime.MinValue.Date,
            DateTime.MaxValue.Date,
            TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(
                new DateTime(1, 1, 1, 2, 0, 0), 3, 5, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(
                new DateTime(1, 1, 1, 3, 0, 0), 10, 5, DayOfWeek.Sunday));
        return TimeZoneInfo.CreateCustomTimeZone(
            "Test DST", TimeSpan.FromHours(1), "Test DST", "Test DST", "Test DST", [rule]);
    }

    private static TimeZoneInfo HalfHourDaylightZone()
    {
        var rule = TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
            DateTime.MinValue.Date,
            DateTime.MaxValue.Date,
            TimeSpan.FromMinutes(30),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(
                new DateTime(1, 1, 1, 2, 0, 0), 10, 1, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(
                new DateTime(1, 1, 1, 2, 0, 0), 4, 1, DayOfWeek.Sunday));
        return TimeZoneInfo.CreateCustomTimeZone(
            "Test DST 30", TimeSpan.FromMinutes(10 * 60 + 30), "Test DST 30", "Test DST 30", "Test DST 30", [rule]);
    }

    private static ProducerDescription[] Fixture(int window = 4320, bool liveActive = true, string liveScopes = "live")
        => new[]
        {
            new ProducerDescription(
                Pre, "pre", "Prematch feed", "https://api.example.invalid/v1/pre", true, "prematch", window),
            new ProducerDescription(
                Live, "live", "Live feed", "https://api.example.invalid/v1/live", liveActive, liveScopes, window)
        };

    private sealed record World(ProducerManager Manager, ProducersType Producers, FakeTimeProvider Clock);

    private sealed class BlockingOnceTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _now;
        private readonly ManualResetEventSlim _entered;
        private readonly ManualResetEventSlim _release;
        private int _blocked;

        internal BlockingOnceTimeProvider(DateTimeOffset now, ManualResetEventSlim entered, ManualResetEventSlim release)
        {
            _now = now;
            _entered = entered;
            _release = release;
        }

        public override DateTimeOffset GetUtcNow()
        {
            if (Interlocked.Exchange(ref _blocked, 1) == 0)
            {
                _entered.Set();
                _release.Wait();
            }

            return _now;
        }
    }
}
