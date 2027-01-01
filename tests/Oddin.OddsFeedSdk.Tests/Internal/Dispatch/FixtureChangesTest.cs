using System.Globalization;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>The fixture changes delivered: the key 0.0.x kept, for an hour, bounded.</summary>
public class FixtureChangesTest
{
    private readonly SplitClock _split = new();
    private readonly FeedClock _clock;

    public FixtureChangesTest() => _clock = FeedClock.Of(_split);

    [Fact]
    public void AChangeIsNewOncePerProducerEventAndTimestamp()
    {
        var changes = new FixtureChanges(100, _clock);
        Assert.True(changes.First(2, new URN("od:match:1"), 10));
        Assert.False(changes.First(2, new URN("od:match:1"), 10));
        Assert.True(changes.First(1, new URN("od:match:1"), 10));
        Assert.True(changes.First(2, new URN("od:match:2"), 10));
        Assert.True(changes.First(2, new URN("od:match:1"), 11));
    }

    [Fact]
    public void AChangeIsRememberedForAnHourOfTheMonotonicClockWhateverTheWallClockSays()
    {
        var changes = new FixtureChanges(100, _clock);
        Assert.True(changes.First(2, new URN("od:match:1"), 10));

        _split.StepWall(TimeSpan.FromHours(2));
        Assert.False(changes.First(2, new URN("od:match:1"), 10));

        _split.AdvanceMono(FixtureChanges.Age + TimeSpan.FromMinutes(1));
        _split.StepWall(TimeSpan.FromHours(-2));
        Assert.True(changes.First(2, new URN("od:match:1"), 10));
    }

    [Fact]
    public void AnEventIdLongerThanAnyTheFeedHasIsNotRemembered()
    {
        var changes = new FixtureChanges(100, _clock);
        var tournament = new URN("od:tournament:" + long.MaxValue.ToString(CultureInfo.InvariantCulture));
        Assert.True(changes.First(2, tournament, 10));
        Assert.False(changes.First(2, tournament, 10));
        var tooLong = new URN(new string('x', 16_384) + ":match:1");
        Assert.True(changes.First(2, tooLong, 10));
        Assert.True(changes.First(2, tooLong, 10));
        Assert.Equal(1, changes.Size);
    }

    [Fact]
    public void AChangeIsRememberedForAnHour()
    {
        var changes = new FixtureChanges(100, _clock);
        changes.First(2, new URN("od:match:1"), 10);
        _split.AdvanceMono(TimeSpan.FromMinutes(59));
        Assert.False(changes.First(2, new URN("od:match:1"), 10));
        _split.AdvanceMono(TimeSpan.FromMinutes(2));
        Assert.True(changes.First(2, new URN("od:match:1"), 10));
        Assert.Equal(0, changes.Evicted);
    }

    [Fact]
    public void AChangeDroppedForRoomIsCounted()
    {
        var changes = new FixtureChanges(10, _clock);
        for (int i = 0; i < 50; i++)
        {
            changes.First(2, Match(i + 1), 10);
        }

        Assert.Equal(40, changes.Evicted);
        Assert.Equal(10, changes.Size);
        for (int i = 1; i <= 40; i++)
        {
            Assert.False(changes.Delivered(2, Match(i), 10));
        }

        for (int i = 41; i <= 50; i++)
        {
            Assert.True(changes.Delivered(2, Match(i), 10));
        }
    }

    [Fact]
    public void ARepeatedFirstOrDeliveredDoesNotKeepAnOldChangeLonger()
    {
        var changes = new FixtureChanges(10, _clock);
        URN oldest = Match(1);
        Assert.True(changes.First(2, oldest, 10));
        for (int i = 2; i <= 10; i++)
        {
            Assert.True(changes.First(2, Match(i), 10));
        }

        Assert.False(changes.First(2, oldest, 10));
        Assert.True(changes.Delivered(2, oldest, 10));

        Assert.True(changes.First(2, Match(11), 10));
        Assert.Equal(1, changes.Evicted);
        Assert.False(changes.Delivered(2, oldest, 10));
        Assert.True(changes.Delivered(2, Match(2), 10));
        Assert.True(changes.Delivered(2, Match(11), 10));
    }

    [Fact]
    public void DeliveredIsTrueOnlyWithinTheHour()
    {
        var changes = new FixtureChanges(100, _clock);
        var match = new URN("od:match:1");
        Assert.False(changes.Delivered(2, match, 10));
        Assert.True(changes.First(2, match, 10));
        Assert.True(changes.Delivered(2, match, 10));
        Assert.False(changes.Delivered(1, match, 10));
        Assert.False(changes.Delivered(2, new URN("od:match:2"), 10));
        Assert.False(changes.Delivered(2, match, 11));
        _split.AdvanceMono(TimeSpan.FromMinutes(61));
        Assert.False(changes.Delivered(2, match, 10));
    }

    [Fact]
    public void AChangeIsRememberedForExactlyAnHour()
    {
        var changes = new FixtureChanges(100, _clock);
        var match = new URN("od:match:1");
        Assert.True(changes.First(2, match, 10));
        _split.AdvanceMono(TimeSpan.FromMinutes(59));
        Assert.False(changes.First(2, match, 10));
        _split.AdvanceMono(TimeSpan.FromMinutes(1));
        Assert.True(changes.First(2, match, 10));
    }

    [Fact]
    public void AnEventIdOfSixtyFourCharactersIsRememberedAndSixtyFiveIsNot()
    {
        var changes = new FixtureChanges(100, _clock);
        var sixtyFour = new URN(new string('x', 56) + ":match:1");
        var sixtyFive = new URN(new string('x', 57) + ":match:1");
        Assert.True(changes.First(2, sixtyFour, 10));
        Assert.False(changes.First(2, sixtyFour, 10));
        Assert.True(changes.First(2, sixtyFive, 10));
        Assert.True(changes.First(2, sixtyFive, 10));
        Assert.Equal(1, changes.Size);
    }

    private static URN Match(int id) => new("od:match:" + id.ToString(CultureInfo.InvariantCulture));
}
