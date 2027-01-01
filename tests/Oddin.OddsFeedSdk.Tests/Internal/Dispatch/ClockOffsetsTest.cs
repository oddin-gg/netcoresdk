using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>
/// What the recovery takes a message's stamp as: the stamp itself, unless it is more than a second
/// ahead of its producer's now at receipt, by the most cautious offset of the minute, and then that
/// now.
/// </summary>
public class ClockOffsetsTest
{
    private const long TenMinutes = 600_000;
    private const long Minute = 60_000;
    private static readonly long[] CopyFirstOrChannelFirst = [110_000L, 110_050L];

    /// <summary>Producers 1 and 2.</summary>
    private readonly ClockOffsets _offsets = new(id => id == 1 || id == 2);

    [Fact]
    public void AStampNotAheadOfTheProducersNowIsItsOwnMark()
    {
        _offsets.Alive(1, 100_000, Stamp.Of(102_500));
        // the producer's clock is 2.5 s behind: its now at receipt is 107 500 by it
        Assert.Equal(107_500, _offsets.Mark(1, 107_500, Stamp.Of(110_000)));
        Assert.Equal(90_000, _offsets.Mark(1, 90_000, Stamp.Of(110_000)));
    }

    [Fact]
    public void AStampAheadByNoMoreThanASecondIsTakenAsItIs()
    {
        _offsets.Alive(1, 100_000, Stamp.Of(102_500));
        Assert.Equal(108_000, _offsets.Mark(1, 107_500 + 500, Stamp.Of(110_000)));
        Assert.Equal(108_500, _offsets.Mark(1, 107_500 + 1_000, Stamp.Of(110_000)));
        Assert.Equal(107_500, _offsets.Mark(1, 107_500 + 1_001, Stamp.Of(110_000)));
    }

    /// <summary>
    /// An alive that came later than the others, or stamped behind, shows a larger offset, and the
    /// most cautious one clamps for a minute. Within a second of it an ordinary stamp is kept; beyond,
    /// it is lowered to the producer's now by that offset, which only makes a recovery larger.
    /// </summary>
    [Fact]
    public void ALateAliveDoesNotLowerAnOrdinaryMarkByASecondOrLessAndLowersItByNoMoreThanItsDelayBeyond()
    {
        _offsets.Alive(1, 100_000, Stamp.Of(102_500));
        _offsets.Alive(1, 105_000, Stamp.Of(105_000 + 2_500 + 800));
        long ordinary = 110_000 - 2_500;
        Assert.Equal(ordinary, _offsets.Mark(1, ordinary, Stamp.Of(110_000)));

        _offsets.Alive(1, 115_000, Stamp.Of(115_000 + 2_500 + 3_000));
        Assert.Equal(ordinary - 3_000, _offsets.Mark(1, ordinary, Stamp.Of(110_000)));
    }

    [Fact]
    public void AStampAheadOfTheProducersNowIsTakenAsItsNowByTheOffsetOfItsAlives()
    {
        _offsets.Alive(1, 100_000, Stamp.Of(102_500));
        Assert.Equal(107_500, _offsets.Mark(1, 110_000 + TenMinutes, Stamp.Of(110_000)));
        Assert.Equal(110_000, _offsets.Mark(2, 110_000 + TenMinutes, Stamp.Of(110_000)));
    }

    /// <summary>
    /// A session's copy of an alive is marked no later than the SDK's clock when the copy arrived: one the
    /// channel has not marked yet, stamped within the second of jitter ahead, and one whose channel mark is
    /// later than the copy's arrival, as when the copy reached the session first.
    /// </summary>
    [Fact]
    public void TheSessionsCopyOfAnAliveIsMarkedNoLaterThanItsOwnArrival()
    {
        Assert.Equal(110_000, _offsets.MarkAliveCopy(1, 110_500, Stamp.Of(110_000)));
        Assert.Equal(120_000, _offsets.MarkAlive(2, 120_000, Stamp.Of(120_000)));
        Assert.Equal(119_000, _offsets.MarkAliveCopy(2, 120_000, Stamp.Of(119_000)));
    }

    /// <summary>The alive dispatcher keeps an alive's offset before the session's copy of it is handled.</summary>
    [Fact]
    public void TheSessionsCopyOfAnAliveStampedAheadIsClampedWhateverOffsetItsOwnShowed()
    {
        _offsets.Alive(1, 100_000, Stamp.Of(102_500));
        long ahead = 110_000 + TenMinutes;
        // the alive dispatcher kept this alive's own offset: the producer's clock 10 minutes ahead
        _offsets.Alive(1, ahead, Stamp.Of(110_000));
        Assert.Equal(107_500, _offsets.Mark(1, ahead, Stamp.Of(110_000)));
    }

    [Fact]
    public void BeforeTheFirstAliveOfAProducerTheOffsetIsNoneAndTheSdksOwnClockClampsTheStamp()
    {
        Assert.Equal(110_000, _offsets.Mark(2, 110_000 + TenMinutes, Stamp.Of(110_000)));
        Assert.Equal(110_000, _offsets.Mark(2, 110_000 + 1_000, Stamp.Of(110_000)));
        Assert.Equal(109_000, _offsets.Mark(2, 110_000 - 1_000, Stamp.Of(110_000)));
    }

    /// <summary>The first alive of a producer has no offset before it, and is the only one after it.</summary>
    [Fact]
    public void TheSessionsCopyOfTheFirstAliveStampedAheadTakesTheChannelsMarkWhicheverCopyIsHandledFirst()
    {
        long ahead = 110_000 + TenMinutes;
        // the channel first: its mark before the offset is kept, then the copy
        long channel = _offsets.MarkAlive(1, ahead, Stamp.Of(110_000));
        _offsets.Alive(1, ahead, Stamp.Of(110_000));
        Assert.Equal(110_000, channel);
        Assert.Equal(110_000, _offsets.MarkAliveCopy(1, ahead, Stamp.Of(110_050)));
        Assert.Equal(110_000, _offsets.MarkAliveCopy(1, ahead, Stamp.Of(111_000)));

        // the copy first: the offset is still none
        long copy = _offsets.MarkAliveCopy(2, ahead, Stamp.Of(110_000));
        Assert.Equal(110_000, copy);
        Assert.Equal(110_040, _offsets.MarkAlive(2, ahead, Stamp.Of(110_040)));
        _offsets.Alive(2, ahead, Stamp.Of(110_040));
        Assert.Equal(110_040, _offsets.MarkAliveCopy(2, ahead, Stamp.Of(110_050)));
    }

    /// <summary>A resend: the same stamp reaches the channel twice, the first clamped, the later one current.</summary>
    [Fact]
    public void TheSessionsCopyOfAnAliveDeliveredTwiceTakesTheLowerMark()
    {
        long stamp = 112_000;
        long first = _offsets.MarkAlive(1, stamp, Stamp.Of(110_000));
        _offsets.Alive(1, stamp, Stamp.Of(110_000));
        long second = _offsets.MarkAlive(1, stamp, Stamp.Of(112_000));
        _offsets.Alive(1, stamp, Stamp.Of(112_000));
        Assert.Equal(110_000, first);
        Assert.Equal(112_000, second);

        Assert.Equal(110_000, _offsets.MarkAliveCopy(1, stamp, Stamp.Of(110_100)));
    }

    [Fact]
    public void TheChannelsMarkIsKeptForTheLastSixteenAlivesOfAProducer()
    {
        long ahead = 110_000 + TenMinutes;
        _offsets.MarkAlive(1, ahead, Stamp.Of(110_000));
        _offsets.Alive(1, ahead, Stamp.Of(110_000));
        for (int i = 1; i <= 15; i++)
        {
            long received = 110_000 + (1_000L * i);
            _offsets.MarkAlive(1, received - 2_500, Stamp.Of(received));
            _offsets.Alive(1, received - 2_500, Stamp.Of(received));
        }

        Assert.Equal(110_000, _offsets.MarkAliveCopy(1, ahead, Stamp.Of(110_000)));

        _offsets.MarkAlive(1, 126_000 - 2_500, Stamp.Of(126_000));
        Assert.Equal(107_500, _offsets.MarkAliveCopy(1, ahead, Stamp.Of(110_000)));
    }

    /// <summary>Where the first of the 64 offsets goes, and what a lone alive after a silence is measured against.</summary>
    [Fact]
    public void AProducerKeepsTheOffsetsOfItsLastSixtyFourAlivesWithinAMinute()
    {
        // 64 alives within a second apart: the first one, 10 minutes behind, is the largest offset
        _offsets.Alive(1, 100_000 - TenMinutes, Stamp.Of(100_000));
        for (int i = 1; i < 64; i++)
        {
            long received = 100_000 + (500L * i);
            _offsets.Alive(1, received - 2_500, Stamp.Of(received));
        }

        long ordinary = 140_000 - 2_500;
        Assert.Equal(140_000 - TenMinutes, _offsets.Mark(1, ordinary, Stamp.Of(140_000)));

        _offsets.Alive(1, 132_000 - 2_500, Stamp.Of(132_000));
        Assert.Equal(ordinary, _offsets.Mark(1, ordinary, Stamp.Of(140_000)));
    }

    [Fact]
    public void ALoneAliveAfterASilenceIsMeasuredAgainstTheOneBeforeItAndNotTheOneBeforeThat()
    {
        _offsets.Alive(1, 10_000 - 9_000, Stamp.Of(10_000)); // 9 s
        _offsets.Alive(1, 100_000 - 2_500, Stamp.Of(100_000)); // 2.5 s
        long ahead = 220_000 + TenMinutes;
        // two minutes of silence, then an alive stamped ahead, which keeps its own offset
        _offsets.Alive(1, ahead, Stamp.Of(220_000));
        Assert.Equal(220_000 - 2_500, _offsets.Mark(1, ahead, Stamp.Of(220_000)));
    }

    [Fact]
    public void AMessageReceivedBeforeAnAliveStampedAheadIsClampedWhenItIsHandledAfterIt()
    {
        _offsets.Alive(1, 100_000, Stamp.Of(102_500));
        // a message received at 120 000, stamped ahead, waits behind a callback; an alive follows
        _offsets.Alive(1, 121_000 + TenMinutes, Stamp.Of(121_000));
        Assert.Equal(117_500, _offsets.Mark(1, 120_000 + TenMinutes, Stamp.Of(120_000)));
    }

    [Fact]
    public void AProducerClockThatStepsBackIsTakenAtOnce()
    {
        _offsets.Alive(1, 1_000_000, Stamp.Of(1_002_500));
        // the producer's clock goes back 10 minutes: its next alive shows an offset 10 minutes more
        _offsets.Alive(1, 1_012_500 - 602_500, Stamp.Of(1_012_500));
        long stampedByTheOldClock = 1_013_000 - 2_500;
        Assert.Equal(1_013_000 - 602_500, _offsets.Mark(1, stampedByTheOldClock, Stamp.Of(1_013_000)));
    }

    [Fact]
    public void AProducerClockThatStepsForwardIsTakenAMinuteLater()
    {
        _offsets.Alive(1, 100_000, Stamp.Of(102_500));
        // the producer's clock goes 10 minutes forward: its alives, every ten seconds, show an offset
        // 10 minutes less, and a message stamped by it is ahead of the SDK's own now
        long received = 100_000;
        for (int i = 1; i <= 7; i++)
        {
            received = 100_000 + (10_000L * i);
            _offsets.Alive(1, received + TenMinutes, Stamp.Of(received));
        }

        Assert.Equal(received - 2_500, _offsets.Mark(1, received + TenMinutes, Stamp.Of(received)));

        received = 180_000;
        _offsets.Alive(1, received + TenMinutes, Stamp.Of(received));
        Assert.Equal(received, _offsets.Mark(1, received + TenMinutes - 1_000, Stamp.Of(received)));
        Assert.Equal(received - 1_000, _offsets.Mark(1, received - 1_000, Stamp.Of(received)));
    }

    /// <summary>
    /// The producer's clock runs ten minutes ahead, taken a minute on, and a message stamped by it arrives;
    /// the clock then steps back to the SDK's, and the session's dispatcher handles the message five seconds
    /// later, before an alive has shown the step. Its mark is no later than the SDK's clock when it arrived,
    /// not when it was handled: a checkpoint moved to the later time would pass what the producer sent after
    /// the step, which is still behind the message.
    /// </summary>
    [Fact]
    public void ADeliveryOfAClockAheadHandledAfterTheClockSteppedBackIsMarkedNoLaterThanItsArrival()
    {
        long received = 100_000;
        for (int i = 0; i <= 7; i++)
        {
            received = 100_000 + (10_000L * i);
            _offsets.Alive(1, received + TenMinutes, Stamp.Of(received));
        }

        long arrived = received + 500;
        Assert.Equal(arrived, _offsets.Mark(1, arrived + TenMinutes - 100, Stamp.Of(arrived)));
    }

    [Fact]
    public void AStepOfTheWallClockAfterTheOffsetWasMeasuredDoesNotLowerTheMarks()
    {
        // measured when the wall clock read 1 000 000 and the monotonic one 500 000
        _offsets.Alive(1, 1_000_000, new Stamp(1_000_000, 500_000));
        // the wall clock then steps back an hour; the producer's clock does not
        long hour = 3_600_000;
        var later = new Stamp(1_010_000 - hour, 510_000);
        // the producer's now is 1 010 000 by the offset moved by the step; the SDK's clock reads an hour less, and
        // a mark is no later than it: a producer's clock ahead of the SDK's counts as the SDK's
        Assert.Equal(1_010_000 - hour - 1_000, _offsets.Mark(1, 1_010_000 - hour - 1_000, later));
        Assert.Equal(1_010_000 - hour, _offsets.Mark(1, 1_010_000, later));
        Assert.Equal(1_010_000 - hour, _offsets.Mark(1, 1_010_000 + TenMinutes, later));
    }

    /// <summary>The age a message has, by its producer's clock, when the SDK's wall clock stepped by <paramref name="step"/> millis.</summary>
    [Theory]
    [InlineData(1_800_000)]
    [InlineData(-1_800_000)]
    public void AMessageTakenAfterAStepOfTheWallClockIsAgedByTheOffsetOfItsOwnReading(long step)
    {
        // measured when both clocks read alike: the producer's clock is the SDK's
        _offsets.Alive(1, 1_000_000, new Stamp(1_000_000, 500_000));
        // the wall clock steps, the producer's clock and the monotonic one do not: a message 4 s old
        var taken = new Stamp(1_010_000 + step, 510_000);
        Assert.Equal(4_000, _offsets.Age(1, 1_006_000, taken));
    }

    [Theory]
    [InlineData(1_800_000)]
    [InlineData(-1_800_000)]
    public void AMessageTakenBeforeAStepOfTheWallClockIsAgedByTheOffsetOfItsOwnReadingWhenAnAliveAfterTheStepIsKept(
        long step)
    {
        // the message was taken at 1 010 000 on the wall clock, 510 000 on the monotonic one, then the wall clock
        // stepped, and an alive measured the offset anew before the message's age was read
        _offsets.Alive(1, 1_020_000, new Stamp(1_020_000 + step, 520_000));
        var taken = new Stamp(1_010_000, 510_000);
        Assert.Equal(4_000, _offsets.Age(1, 1_006_000, taken));
    }

    [Fact]
    public void AMessageIsAgedByTheSdksOwnClockBeforeTheFirstAliveOfItsProducer()
    {
        Assert.Equal(4_000, _offsets.Age(1, 1_006_000, new Stamp(1_010_000, 510_000)));
    }

    [Fact]
    public void AStepOfTheWallClockUnderASecondIsJitterAndLeavesTheAge()
    {
        _offsets.Alive(1, 1_000_000, new Stamp(1_000_000, 500_000));
        Assert.Equal(4_900, _offsets.Age(1, 1_006_000, new Stamp(1_010_900, 510_000)));
    }

    [Fact]
    public void AStampAheadByMoreThanASecondIsLoggedOncePerProducerPerMinute()
    {
        var log = new CapturingLogger();
        var offsets = new ClockOffsets(id => id == 1 || id == 2, log);
        offsets.Alive(1, 100_000, Stamp.Of(100_000));
        offsets.Alive(2, 100_000, Stamp.Of(100_000));
        offsets.Mark(1, 200_000 + 1_000, Stamp.Of(200_000));
        Assert.Empty(log.Lines);

        offsets.Mark(1, 200_000 + 1_001, Stamp.Of(200_000));
        Assert.Single(log.Lines);
        Assert.StartsWith("WARN Producer 1 stamped a message ", log.Lines[0]);
        Assert.Contains("1970-01-01T00:03:21.001Z", log.Lines[0]);
        Assert.Contains("1001 ms ahead of its clock now, 1970-01-01T00:03:20Z", log.Lines[0]);

        for (int i = 0; i < 50; i++)
        {
            offsets.Mark(1, 300_000 + TenMinutes, Stamp.Of(200_000 + i));
        }

        Assert.Single(log.Lines);

        offsets.Mark(2, 200_000 + TenMinutes, Stamp.Of(200_000 + 5));
        Assert.Equal(2, log.Lines.Count);

        offsets.Mark(1, 300_000 + TenMinutes, Stamp.Of(200_000 + Minute - 1));
        Assert.Equal(2, log.Lines.Count);
        offsets.Mark(1, 300_000 + TenMinutes, Stamp.Of(200_000 + Minute));
        Assert.Equal(3, log.Lines.Count);
    }

    /// <summary>Whichever thread is first, the copy's mark is one of the two receipt times and never the stamp ahead; once the channel marked first, it is the channel's.</summary>
    [Fact]
    public async Task ASessionsCopyOfTheFirstAliveStampedAheadIsNeverTakenAtItsStampWhateverThreadIsFirst()
    {
        long ahead = 110_000 + TenMinutes;
        for (int i = 0; i < 2_000; i++)
        {
            var fresh = new ClockOffsets(id => true);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var marked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool channelFirst = i % 2 == 0;
            Task channel = Task.Run(
                async () =>
                {
                    await start.Task.ConfigureAwait(false);
                    fresh.MarkAlive(1, ahead, Stamp.Of(110_000));
                    marked.TrySetResult();
                    fresh.Alive(1, ahead, Stamp.Of(110_000));
                },
                TestContext.Current.CancellationToken);
            Task<long> copy = Task.Run(
                async () =>
                {
                    await start.Task.ConfigureAwait(false);
                    if (channelFirst)
                    {
                        await marked.Task.ConfigureAwait(false);
                    }

                    return fresh.MarkAliveCopy(1, ahead, Stamp.Of(110_050));
                },
                TestContext.Current.CancellationToken);
            start.SetResult();
            await Task.WhenAll(channel, copy).OrHang("the channel and the copy");
            long result = await copy;
            if (channelFirst)
            {
                Assert.Equal(110_000, result);
            }
            else
            {
                Assert.Contains(result, CopyFirstOrChannelFirst);
            }
        }
    }

    [Fact]
    public void AStampAheadOfAProducerTheListDoesNotHaveIsClampedAndNotLogged()
    {
        var log = new CapturingLogger();
        var offsets = new ClockOffsets(id => id == 1 || id == 2, log);
        Assert.Equal(10_000, offsets.Mark(7, 10_000 + TenMinutes, Stamp.Of(10_000)));
        Assert.Empty(log.Lines);
    }

    [Fact]
    public async Task AStampAheadIsLoggedOnceWhenTwoThreadsAskAtTheSameMoment()
    {
        var log = new CapturingLogger();
        var offsets = new ClockOffsets(id => id == 1, log);
        offsets.Alive(1, 100_000, Stamp.Of(100_000));
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<long> first = Task.Run(
            async () =>
            {
                await start.Task.ConfigureAwait(false);
                return offsets.Mark(1, 200_000 + 1_001, Stamp.Of(200_000));
            },
            TestContext.Current.CancellationToken);
        Task<long> second = Task.Run(
            async () =>
            {
                await start.Task.ConfigureAwait(false);
                return offsets.Mark(1, 200_000 + 1_001, Stamp.Of(200_000));
            },
            TestContext.Current.CancellationToken);
        start.SetResult();
        await Task.WhenAll(first, second).OrHang("both marks");
        Assert.Single(log.Lines);
    }

    [Fact]
    public void TheAgeOfAMessageIsReadByTheLatestOffset()
    {
        _offsets.Alive(1, 100_000, Stamp.Of(102_500));
        _offsets.Alive(1, 200_000, Stamp.Of(201_000));
        Assert.Equal(4_000, _offsets.Age(1, 205_000, new Stamp(210_000, 210_000)));
    }

    [Fact]
    public void AnAliveOfAProducerTheListDoesNotHaveKeepsNoMarkedCopy()
    {
        long ahead = 110_000 + TenMinutes;
        Assert.Equal(110_000, _offsets.MarkAlive(7, ahead, Stamp.Of(110_000)));
        Assert.Equal(111_000, _offsets.MarkAliveCopy(7, ahead, Stamp.Of(111_000)));
    }

    [Fact]
    public void AStampAheadThatNoDateCanShowIsLoggedWithoutThrowing()
    {
        var log = new CapturingLogger();
        var offsets = new ClockOffsets(id => id == 1, log);
        offsets.Alive(1, 100_000, Stamp.Of(100_000));
        Assert.Equal(100_000, offsets.Mark(1, long.MaxValue, Stamp.Of(100_000)));
        Assert.Single(log.Lines);
        Assert.Contains(long.MaxValue.ToString(System.Globalization.CultureInfo.InvariantCulture), log.Lines[0]);
    }
}
