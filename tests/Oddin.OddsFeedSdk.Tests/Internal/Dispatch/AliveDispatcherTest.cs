using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Internal;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Amqp;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>
/// The alive dispatcher on its own thread: every alive of the SDK's channel reaches the recovery
/// actor, decoded, and measures its producer's clock offset; what is no alive breaks nothing.
/// </summary>
public class AliveDispatcherTest : IAsyncLifetime
{
    private const long MonoShift = 5_000_000;
    private const int AliveCapacity = 1000;
    private const long AliveMaxBytes = 1L << 20;
    private const int MaxMessageSize = 1 << 20;
    private const long FixedTimestamp = 1777832981632;

    private readonly ManualTimeProvider _time = new(DateTimeOffset.UnixEpoch);
    private readonly FeedClock _clock;
    private readonly SessionQueue _queue = new(AliveCapacity, AliveMaxBytes, breaks: false);
    /// <summary>Producers 1 and 2, as the fixtures' list has them.</summary>
    private readonly ClockOffsets _offsets = new(id => id == 1 || id == 2);
    private readonly Channel<Posted> _posted = Channel.CreateUnbounded<Posted>();
    private readonly Channel<Stamp> _stamps = Channel.CreateUnbounded<Stamp>();
    private readonly Channel<long> _marks = Channel.CreateUnbounded<long>();
    private readonly RecordingAliveFacts _actor;
    private readonly List<AliveDispatcher> _dispatchers = [];
    private readonly List<AliveDispatcher> _started = [];

    public AliveDispatcherTest()
    {
        _clock = FeedClock.Of(_time);
        _actor = new RecordingAliveFacts(_posted, _stamps, _marks);
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        foreach (AliveDispatcher dispatcher in _dispatchers)
        {
            dispatcher.Stop();
        }

        foreach (AliveDispatcher dispatcher in _started)
        {
            await dispatcher.Ended.OrHang("the alive dispatcher ended");
        }
    }

    [Fact]
    public async Task AnAliveReachesTheActorWithWhenTheSdkReceivedItAndMeasuresTheOffset()
    {
        AliveDispatcher dispatcher = Started();
        Enqueue(Alive(AliveXml(2, true, 10_000), 12_500));
        Assert.Equal("2 10000 12500 true oddsfeed-alives", await Next());
        Assert.Equal(0, _offsets.Age(2, 20_000, new Stamp(22_500, 22_500 + MonoShift)));
        Assert.Equal(2_500, _offsets.Age(1, 20_000, new Stamp(22_500, 22_500 + MonoShift)));

        Enqueue(Alive(AliveXml(1, false, FixedTimestamp), 99));
        Assert.StartsWith("1 1777832981632 99 false", await Next());
    }

    [Fact]
    public async Task AnAliveStampedAheadOfItsProducersNowReachesTheActorWithAMarkAtItsNowByTheOffsetBeforeIt()
    {
        AliveDispatcher dispatcher = Started();
        long tenMinutes = 600_000;
        Enqueue(Alive(AliveXml(2, true, 10_000), 12_500));
        Assert.StartsWith("2 10000 12500 true", await Next());
        Assert.Equal(10_000, await NextMark());

        Enqueue(Alive(AliveXml(2, true, 20_000 + tenMinutes), 22_500));
        Assert.StartsWith("2 620000 22500 true", await Next());
        Assert.Equal(20_000, await NextMark());

        Enqueue(Alive(AliveXml(2, true, 30_000), 32_500));
        await Next();
        Assert.Equal(30_000, await NextMark());
    }

    /// <summary>The dispatcher asks for the mark before it keeps the offset the alive shows: the first alive has no other.</summary>
    [Fact]
    public async Task TheFirstAliveAProducerSendsStampedAheadIsMarkedAtTheSdksClockAndItsSessionCopyTakesThatMark()
    {
        AliveDispatcher dispatcher = Started();
        long ahead = 12_500 + 600_000;
        Enqueue(Alive(AliveXml(2, true, ahead), 12_500));
        Assert.StartsWith("2 " + ahead + " 12500 true", await Next());
        Assert.Equal(12_500, await NextMark());
        Assert.Equal(12_500, _offsets.MarkAliveCopy(2, ahead, new Stamp(12_600, 12_600 + MonoShift)));
    }

    [Fact]
    public async Task AnAliveReachesTheActorWithBothReadingsTheDeliveryWasStampedWith()
    {
        AliveDispatcher dispatcher = Started();
        Enqueue(Alive(AliveXml(2, true, 10_000), 12_500));
        await Next();
        Assert.Equal(new Stamp(12_500, 12_500 + MonoShift), await NextStamp());
    }

    [Fact]
    public async Task AnAliveOfAProducerTheListDoesNotHaveKeepsNoOffset()
    {
        AliveDispatcher dispatcher = Started();
        Enqueue(Alive(AliveXml(7, true, 10_000), 12_500));
        Assert.StartsWith("7 10000 12500 true", await Next());
        Assert.Equal(2_500, _offsets.Age(7, 20_000, new Stamp(22_500, 22_500 + MonoShift)));
    }

    [Fact]
    public async Task WhatIsNoAliveIsCountedAndTheNextAliveStillArrives()
    {
        AliveDispatcher dispatcher = Started();
        Enqueue(Alive("<alive", 1));
        Enqueue(Alive(Fixtures.Read("feed/bet_stop/bet_stop_all_groups.xml"), 1));
        Enqueue(new RawDelivery(null, 2 << 20, "-.-.-.alive.-.-.-.-", null, 0, 0, Stamp.Of(0), null));
        Enqueue(Alive(AliveXml(2, true, FixedTimestamp), 5));
        Assert.StartsWith("2 1777832981632 5 true", await Next());
        Assert.Equal(3, dispatcher.Unreadable);
        await Wait.UntilAsync(() => dispatcher.Handled >= 4, "four alives handled");
        Assert.Equal(4, dispatcher.Handled);
    }

    [Fact]
    public async Task AGzipBodyThatCouldNotBeDecodedIsCountedAndLoggedWithItsReason()
    {
        var log = new CapturingLogger();
        byte[] refused = CutGzip();
        string reason = MessageBody.Read(refused, "gzip", MaxMessageSize).Refusal!;
        AliveDispatcher dispatcher = Started(logger: log);
        Enqueue(new RawDelivery(
            refused,
            refused.Length,
            "-.-.-.alive.-.-.-.-",
            "gzip",
            0,
            0,
            Stamp.Of(0),
            null));
        Enqueue(Alive(AliveXml(2, true, FixedTimestamp), 5));
        Assert.StartsWith("2 1777832981632 5 true", await Next());
        Assert.Equal(1, dispatcher.Unreadable);
        Assert.Equal(
            "WARN An alive on -.-.-.alive.-.-.-.- could not be read, 1 so far: System.ArgumentException: " + reason,
            Assert.Single(log.Lines));
    }

    /// <summary>A gzip stream cut in half, as Java's GzipRefusals makes it.</summary>
    private static byte[] CutGzip()
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(Encoding.UTF8.GetBytes(AliveXml(2, true, FixedTimestamp)));
        }

        return output.ToArray()[..(int)(output.Length / 2)];
    }

    [Fact]
    public async Task AnAliveWithoutAPositiveTimestampIsCountedAndReachesNeitherTheOffsetsNorTheActor()
    {
        AliveDispatcher dispatcher = Started();
        Enqueue(Alive(AliveXml(2, true, 10_000), 12_500));
        Assert.StartsWith("2 10000 12500 true", await Next());

        Enqueue(Alive(AliveXml(2, true, 0), 13_000));
        Enqueue(Alive(AliveXml(2, false, -5_000), 14_000));
        await Wait.UntilAsync(() => dispatcher.Handled >= 3, "three alives handled");
        Assert.Equal(3, dispatcher.Handled);
        Assert.Equal(2, dispatcher.Unreadable);
        Assert.False(_posted.Reader.TryRead(out _));
        Assert.Equal(0, _offsets.Age(2, 20_000, new Stamp(22_500, 22_500 + MonoShift)));
    }

    /// <summary>
    /// An alive stamped a millisecond after the epoch would be the most cautious offset of the minute: every mark
    /// taken in that minute would lie near the epoch, and with them the resume point. Stamped more than a day behind
    /// the SDK's clock, it is no time, as one stamped at the epoch is not.
    /// </summary>
    [Fact]
    public async Task AnAliveStampedMoreThanADayBehindTheSdksClockIsCountedAndReachesNeitherTheOffsetsNorTheActor()
    {
        long day = 86_400_000;
        AliveDispatcher dispatcher = Started();
        Enqueue(Alive(AliveXml(2, true, 3 * day), 3 * day + 2_500));
        Assert.StartsWith("2 " + (3 * day), await Next());

        Enqueue(Alive(AliveXml(2, true, 1), 3 * day + 5_000));
        // a day behind at most is a time, if a late one
        long late = (2 * day) + 10_000;
        Enqueue(Alive(AliveXml(2, true, late), 3 * day + 7_500));
        Assert.StartsWith("2 " + late, await Next());
        Assert.Equal(1, dispatcher.Unreadable);
        Assert.False(_posted.Reader.TryRead(out _));
        long now = 3 * day + 10_000;
        Assert.True(_offsets.Mark(2, now - 2_500, new Stamp(now, now + MonoShift)) > 2 * day);
    }

    /// <summary>
    /// The producer's first alive is stamped a millisecond after the epoch: with no offset of the producer yet, the
    /// SDK's clock alone decides, and it is no time. The alive on time after it reaches the actor, and a message is
    /// marked by its offset alone, near the SDK's clock.
    /// </summary>
    [Fact]
    public async Task AFirstAliveStampedMoreThanADayBehindTheSdksClockIsNoTime()
    {
        long day = 86_400_000;
        AliveDispatcher dispatcher = Started();
        Enqueue(Alive(AliveXml(2, true, 1), 3 * day));
        long onTime = 3 * day + 5_000;
        Enqueue(Alive(AliveXml(2, true, onTime), onTime + 2_500));

        Assert.StartsWith("2 " + onTime + " ", await Next());
        Assert.Equal(1, dispatcher.Unreadable);
        long now = onTime + 10_000;
        Assert.Equal(now - 2_500, _offsets.Mark(2, now - 2_500, new Stamp(now, now + MonoShift)));
    }

    /// <summary>
    /// The SDK's clock is 25 hours ahead of the producer's from the start, so no offset of the producer shows it: its
    /// alives are more than a day behind the SDK's clock. Three in a row, ten seconds apart by their stamps and by
    /// their receipts, are its clock: the first two are counted as unreadable, the third reaches the actor, and the
    /// next one is a time by the offset the third showed.
    /// </summary>
    [Fact]
    public async Task AlivesInARowMoreThanADayBehindThatMoveOnWithTheTimeAreTheProducersClock()
    {
        long day = 86_400_000;
        long ahead = 90_000_000;
        long mono = (3 * day) + MonoShift;
        AliveDispatcher dispatcher = Started();
        for (int i = 0; i < 3; i++)
        {
            long stamp = (3 * day) + (i * 10_000L);
            Enqueue(Alive(AliveXml(2, true, stamp), stamp + ahead, mono + (i * 10_000L)));
        }

        Assert.StartsWith("2 " + ((3 * day) + 20_000) + " ", await Next());
        Assert.Equal(2, dispatcher.Unreadable);
        long nextStamp = (3 * day) + 30_000;
        Enqueue(Alive(AliveXml(2, true, nextStamp), nextStamp + ahead + 2_500, mono + 32_500));
        Assert.StartsWith("2 " + nextStamp + " ", await Next());
        Assert.Equal(2, dispatcher.Unreadable);
    }

    /// <summary>
    /// Alives of producers the list does not have, stamped a millisecond after the epoch, more than the room for runs
    /// allows: they spend none of it. The SDK's clock is 25 hours ahead of producer 2's from the start, and its alives
    /// are still a clock once three in a row move on with the time.
    /// </summary>
    [Fact]
    public async Task AlivesOfProducersTheListDoesNotHaveSpendNoRoomOfTheRunsOfThoseItHas()
    {
        long day = 86_400_000;
        long ahead = 90_000_000;
        long mono = (3 * day) + MonoShift;
        AliveDispatcher dispatcher = Started();
        for (int id = 100; id < 200; id++)
        {
            Enqueue(Alive(AliveXml(id, true, 1), 3 * day, mono));
        }

        for (int i = 0; i < 3; i++)
        {
            long stamp = (3 * day) + (i * 10_000L);
            Enqueue(Alive(AliveXml(2, true, stamp), stamp + ahead, mono + (i * 10_000L)));
        }

        Assert.StartsWith("2 " + ((3 * day) + 20_000) + " ", await Next());
        Assert.Equal(102, dispatcher.Unreadable);
    }

    /// <summary>An alive of a producer the list does not have, stamped more than a day behind, is logged as that.</summary>
    [Fact]
    public async Task AnAliveOfAProducerTheListDoesNotHaveStampedFarBehindIsLoggedAsOfAnUnknownProducer()
    {
        long day = 86_400_000;
        var log = new CapturingLogger();
        AliveDispatcher dispatcher = Started(logger: log);
        Enqueue(Alive(AliveXml(100, true, 1), 3 * day, 3 * day));
        Enqueue(Alive(AliveXml(2, true, 3 * day), 3 * day, 3 * day));
        Assert.StartsWith("2 " + (3 * day) + " ", await Next());

        Assert.Equal(1, dispatcher.Unreadable);
        Assert.Equal(
            "WARN An alive on -.-.-.alive.-.-.-.- could not be read, 1 so far: System.ArgumentException: stamped 1,"
            + " more than a day behind the SDK's clock, of producer 100, which the producer list does not have",
            Assert.Single(log.Lines));
    }

    /// <summary>
    /// Alives more than a day behind that do not move on with the time are no clock: three stamped a millisecond
    /// after the epoch ten seconds apart, then two an hour apart by their stamps and ten seconds by their receipts.
    /// The alive on time after them is the first the actor has.
    /// </summary>
    [Fact]
    public async Task AlivesMoreThanADayBehindThatDoNotMoveOnWithTheTimeAreNoClock()
    {
        long day = 86_400_000;
        long mono = (3 * day) + MonoShift;
        AliveDispatcher dispatcher = Started();
        for (int i = 0; i < 3; i++)
        {
            Enqueue(Alive(AliveXml(2, true, 1), (3 * day) + (i * 10_000L), mono + (i * 10_000L)));
        }

        for (int i = 3; i < 5; i++)
        {
            long jumping = day + ((i - 3) * 3_600_000L);
            Enqueue(Alive(AliveXml(2, true, jumping), (3 * day) + (i * 10_000L), mono + (i * 10_000L)));
        }

        long onTime = (3 * day) + 50_000;
        Enqueue(Alive(AliveXml(2, true, onTime), onTime, mono + 50_000));

        Assert.StartsWith("2 " + onTime + " ", await Next());
        Assert.Equal(5, dispatcher.Unreadable);
    }

    /// <summary>
    /// The producer is on time, and the SDK's wall clock steps two days forward: the producer's next alive is two days
    /// behind the SDK's clock, but on time by the producer's clock as its last alive showed it, corrected for the
    /// step. It is a time, not a bad value. One stamped a millisecond after the epoch still is not.
    /// </summary>
    [Fact]
    public async Task AnAliveOnTimeAfterTheSdksClockSteppedForwardByMoreThanADayIsATime()
    {
        long day = 86_400_000;
        long mono = (3 * day) + MonoShift;
        AliveDispatcher dispatcher = Started();
        Enqueue(Alive(AliveXml(2, true, 3 * day), 3 * day, mono));
        Assert.StartsWith("2 " + (3 * day) + " " + (3 * day) + " ", await Next());

        // ten seconds on, by the monotonic clock; the wall clock stepped two days forward meanwhile
        long stamp = (3 * day) + 10_000;
        Enqueue(Alive(AliveXml(2, true, stamp), stamp + (2 * day), mono + 10_000));
        Assert.StartsWith("2 " + stamp + " ", await Next());
        Enqueue(Alive(AliveXml(2, true, 1), stamp + (2 * day), mono + 10_000));
        long later = stamp + 10_000;
        Enqueue(Alive(AliveXml(2, true, later), later + (2 * day), mono + 20_000));
        Assert.StartsWith("2 " + later + " ", await Next());
        Assert.Equal(1, dispatcher.Unreadable);
    }

    /// <summary>
    /// The producer is on time, the SDK's wall clock steps two days forward, and after the producer's next alive, a
    /// time, comes one stamped at the SDK's clock. The latest offset then reads the producer's clock two days ahead,
    /// but the alives on time after it are a time all the same, by the offsets of the minute before it.
    /// </summary>
    [Fact]
    public async Task OneAliveStampedAtTheSdksClockAfterItsStepLeavesTheAlivesOnTimeATime()
    {
        long day = 86_400_000;
        long mono = (3 * day) + MonoShift;
        AliveDispatcher dispatcher = Started();
        Enqueue(Alive(AliveXml(2, true, 3 * day), 3 * day, mono));
        Assert.StartsWith("2 " + (3 * day) + " ", await Next());

        long stamp = (3 * day) + 10_000;
        Enqueue(Alive(AliveXml(2, true, stamp), stamp + (2 * day), mono + 10_000));
        Assert.StartsWith("2 " + stamp + " ", await Next());
        long wrong = stamp + 10_000 + (2 * day);
        Enqueue(Alive(AliveXml(2, true, wrong), wrong, mono + 20_000));
        Assert.StartsWith("2 " + wrong + " ", await Next());
        for (long step = 3; step <= 5; step++)
        {
            long onTime = (3 * day) + (step * 10_000);
            Enqueue(Alive(AliveXml(2, true, onTime), onTime + (2 * day), mono + (step * 10_000)));
            Assert.StartsWith("2 " + onTime + " ", await Next());
        }

        Assert.Equal(0, dispatcher.Unreadable);
    }

    [Fact]
    public async Task AnActorThatThrowsDoesNotEndTheDispatcher()
    {
        SessionQueue queue = NewQueue();
        var throwing = new AliveDispatcher(
            queue,
            MaxMessageSize,
            _offsets,
            new DelegateAliveFacts((producer, generatedAt, markAt, received, subscribed, changes) =>
            {
                if (producer == 1)
                {
                    throw new InvalidOperationException("the actor's bug");
                }

                _actor.Alive(producer, generatedAt, markAt, received, subscribed, changes);
            }),
            _clock);
        Track(throwing);
        Start(throwing);
        Enqueue(queue, Alive(AliveXml(1, true, FixedTimestamp), 1));
        Enqueue(queue, Alive(AliveXml(2, true, FixedTimestamp), 2));
        Assert.StartsWith("2 ", await Next());
        Assert.Equal(1, throwing.Unreadable);
    }

    [Fact]
    public async Task AlivesHandedOverBeforeTheStartArriveOnceItStarts()
    {
        SessionQueue queue = NewQueue();
        var waiting = new AliveDispatcher(queue, MaxMessageSize, _offsets, _actor, _clock);
        Track(waiting);
        Enqueue(queue, Alive(AliveXml(2, true, FixedTimestamp), 1));
        Assert.Equal(1, waiting.Queued);
        Start(waiting);
        Assert.StartsWith("2 ", await Next());
    }

    [Fact]
    public async Task AFullQueueDropsTheAlivesWithNoRoomAndCountsThem()
    {
        SessionQueue queue = NewQueue();
        var waiting = new AliveDispatcher(queue, MaxMessageSize, _offsets, _actor, _clock);
        Track(waiting);
        for (int i = 0; i < AliveCapacity; i++)
        {
            Enqueue(queue, Alive(AliveXml(2, true, FixedTimestamp), i));
        }

        Assert.Equal(Offer.Full, queue.Offer(Alive(AliveXml(1, false, FixedTimestamp), 1)));
        Assert.Equal(AliveCapacity, waiting.Queued);
        Assert.Equal(1, waiting.Dropped);

        Start(waiting);
        for (int i = 0; i < AliveCapacity; i++)
        {
            Assert.StartsWith("2 ", await Next());
        }

        Assert.Equal(0, waiting.Queued);
        Enqueue(queue, Alive(AliveXml(1, false, FixedTimestamp), 2));
        Assert.StartsWith("1 ", await Next());
        Assert.False(_posted.Reader.TryRead(out _));
    }

    [Fact]
    public async Task LargeBodiesFillTheQueueByTheirBytes()
    {
        SessionQueue queue = NewQueue();
        var waiting = new AliveDispatcher(queue, MaxMessageSize, _offsets, _actor, _clock);
        Track(waiting);
        byte[] large = new byte[(int)(AliveMaxBytes / 2) + 1];
        Enqueue(queue, new RawDelivery(large, large.Length, "-.-.-.alive.-.-.-.-", null, 0, 0, Stamp.Of(0), null));
        Assert.Equal(
            Offer.Full,
            queue.Offer(new RawDelivery(large, large.Length, "-.-.-.alive.-.-.-.-", null, 0, 0, Stamp.Of(0), null)));
        Assert.Equal(1, waiting.Queued);
        Assert.Equal(1, waiting.Dropped);
        Enqueue(queue, Alive(AliveXml(2, true, FixedTimestamp), 1));
        Assert.Equal(2, waiting.Queued);

        Start(waiting);
        Assert.StartsWith("2 ", await Next());
        Assert.Equal(1, waiting.Unreadable);
    }

    [Fact]
    public async Task TheAliveQueueFullIsLoggedAtTheFirstAndEachThousandthDropWhenTheDispatcherTakesTheNextAlive()
    {
        var log = new CapturingLogger();
        SessionQueue queue = new(1, breaks: false);
        using var release = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        int calls = 0;
        var dispatcher = new AliveDispatcher(
            queue,
            MaxMessageSize,
            _offsets,
            new DelegateAliveFacts((producer, generatedAt, markAt, received, subscribed, changes) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    entered.Set();
                    release.Wait(TestContext.Current.CancellationToken);
                }

                _actor.Alive(producer, generatedAt, markAt, received, subscribed, changes);
            }),
            _clock,
            log);
        Track(dispatcher);
        Enqueue(queue, Alive(AliveXml(2, true, FixedTimestamp), 0));
        Assert.Equal(Offer.Full, queue.Offer(Alive(AliveXml(1, false, FixedTimestamp), 1)));
        Assert.Empty(log.Lines);
        Start(dispatcher);
        try
        {
            await Wait.UntilAsync(() => entered.IsSet, "the first alive taken");
            Assert.Equal(["WARN The alive queue is full; an alive is dropped, 1 so far"], log.Lines);
            Enqueue(queue, Alive(AliveXml(2, true, FixedTimestamp), 2));
            for (int i = 0; i < 999; i++)
            {
                Assert.Equal(Offer.Full, queue.Offer(Alive(AliveXml(1, false, FixedTimestamp), 3)));
            }

            release.Set();
            Assert.StartsWith("2 ", await Next());
            Assert.StartsWith("2 ", await Next());
            Assert.Equal(2, log.Lines.Count);
            Assert.Equal("WARN The alive queue is full; an alive is dropped, 1000 so far", log.Lines[1]);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task AnInterruptOfTheWaitingThreadIsSwallowedAndTheLoopGoesOn()
    {
        AliveDispatcher dispatcher = Started();
        await Wait.UntilAsync(
            () => (dispatcher.Thread.ThreadState & ThreadState.WaitSleepJoin) != 0,
            "the dispatcher waiting");
        dispatcher.Thread.Interrupt();
        Enqueue(Alive(AliveXml(2, true, FixedTimestamp), 1));
        Assert.StartsWith("2 ", await Next());
        Assert.Equal(0, dispatcher.Unreadable);
    }

    [Fact]
    public void TheMarkOfAnAliveIsTakenBeforeTheOffsetItShowsIsKept()
    {
        var order = new List<string>();
        var offsets = new OrderClockOffsets(order);
        SessionQueue queue = NewQueue();
        var dispatcher = new AliveDispatcher(queue, MaxMessageSize, offsets, _actor, _clock);
        Track(dispatcher);
        Enqueue(queue, Alive(AliveXml(2, true, 10_000), 12_500));
        Assert.True(queue.TryTake(out RawDelivery taken));
        dispatcher.Handle(taken);
        Assert.Equal(["mark", "alive"], order);
    }

    [Fact]
    public async Task AlivesInARowWithTheSameStampAreNoRun()
    {
        long day = 86_400_000;
        long mono = (5 * day) + MonoShift;
        AliveDispatcher dispatcher = Started();
        for (int i = 0; i < 3; i++)
        {
            Enqueue(Alive(AliveXml(2, true, 3 * day), 5 * day, mono + (i * 1_000L)));
        }

        await Wait.UntilAsync(() => dispatcher.Handled >= 3, "the alives handled");
        Assert.Equal(3, dispatcher.Unreadable);
        Assert.False(_posted.Reader.TryRead(out _));
    }

    [Fact]
    public async Task AnUnreadableAliveWithALongRoutingKeyLogsItShortened()
    {
        var log = new CapturingLogger();
        AliveDispatcher dispatcher = Started(logger: log);
        string key = new('k', 200);
        Enqueue(new RawDelivery(
            Encoding.UTF8.GetBytes("<alive"),
            6,
            key,
            null,
            0,
            0,
            Stamp.Of(0),
            null));
        Enqueue(Alive(AliveXml(2, true, FixedTimestamp), 5));
        Assert.StartsWith("2 1777832981632 5 true", await Next());
        Assert.Equal(1, dispatcher.Unreadable);
        Assert.Single(log.Lines);
        Assert.Contains(new string('k', Quoted.MaxValueLength - 1) + "…", log.Lines[0]);
    }

    [Fact]
    public async Task AnOnTimeAliveResetsTheRunOfFarBehindAlives()
    {
        long day = 86_400_000;
        long mono = (5 * day) + MonoShift;
        AliveDispatcher dispatcher = Started();
        Enqueue(Alive(AliveXml(2, true, 3 * day), 5 * day, mono));
        Enqueue(Alive(AliveXml(2, true, (3 * day) + 10_000), (5 * day) + 10_000, mono + 10_000));
        long onTime = (5 * day) + 20_000;
        Enqueue(Alive(AliveXml(2, true, onTime), onTime, mono + 20_000));
        Assert.StartsWith("2 " + onTime + " ", await Next());
        Enqueue(Alive(AliveXml(2, true, (3 * day) + 20_000), (5 * day) + 20_000, mono + 20_000));
        await Wait.UntilAsync(() => dispatcher.Handled >= 4, "the alives handled");
        Assert.Equal(3, dispatcher.Unreadable);
    }

    [Fact]
    public async Task AnOversizedBodyIsCountedAndLoggedAsOverTheMaximumSize()
    {
        var log = new CapturingLogger();
        AliveDispatcher dispatcher = Started(logger: log);
        Enqueue(new RawDelivery(null, 2 << 20, "-.-.-.alive.-.-.-.-", null, 0, 0, Stamp.Of(0), null));
        Enqueue(Alive(AliveXml(2, true, FixedTimestamp), 5));
        Assert.StartsWith("2 1777832981632 5 true", await Next());
        Assert.Equal(1, dispatcher.Unreadable);
        Assert.Equal(
            "WARN An alive on -.-.-.alive.-.-.-.- could not be read, 1 so far: System.ArgumentException: 2097152 bytes, over the maximum message size",
            Assert.Single(log.Lines));
    }

    [Fact]
    public async Task AnAliveExactlyADayBehindIsATimeAndOneMillisecondMoreIsNot()
    {
        long day = 86_400_000;
        AliveDispatcher dispatcher = Started();
        Enqueue(Alive(AliveXml(2, true, 3 * day), 4 * day));
        Assert.StartsWith("2 " + (3 * day) + " ", await Next());
        Enqueue(Alive(AliveXml(1, true, 3 * day), 4 * day + 1));
        await Wait.UntilAsync(() => dispatcher.Handled >= 2, "the alive after the day handled");
        Assert.Equal(1, dispatcher.Unreadable);
    }

    [Fact]
    public async Task TheRunsOfFarBehindAlivesAreFollowedForSixtyFourProducersAtMost()
    {
        long day = 86_400_000;
        long ahead = 90_000_000;
        long mono = (3 * day) + MonoShift;
        SessionQueue queue = NewQueue();
        var offsets = new ClockOffsets(id => true);
        var dispatcher = new AliveDispatcher(queue, MaxMessageSize, offsets, _actor, _clock);
        Track(dispatcher);
        Start(dispatcher);
        for (int id = 1; id <= 63; id++)
        {
            Enqueue(queue, Alive(AliveXml(id, true, 1), 3 * day, mono));
        }

        for (int i = 0; i < 3; i++)
        {
            long stamp = (3 * day) + (i * 10_000L);
            Enqueue(queue, Alive(AliveXml(64, true, stamp), stamp + ahead, mono + (i * 10_000L)));
        }

        Assert.StartsWith("64 " + ((3 * day) + 20_000) + " ", await Next());
        for (int i = 0; i < 3; i++)
        {
            long stamp = (3 * day) + (i * 10_000L);
            Enqueue(queue, Alive(AliveXml(65, true, stamp), stamp + ahead, mono + (i * 10_000L)));
        }

        await Wait.UntilAsync(() => dispatcher.Handled >= 69, "the alives handled");
        Assert.Equal(68, dispatcher.Unreadable);
    }

    [Fact]
    public async Task AlivesInARowThatDriftByMoreThanTheJitterAreNoRun()
    {
        long day = 86_400_000;
        long ahead = 90_000_000;
        long mono = (3 * day) + MonoShift;
        AliveDispatcher dispatcher = Started();
        for (int i = 0; i < 3; i++)
        {
            long stamp = (3 * day) + (i * 10_000L);
            Enqueue(Alive(AliveXml(2, true, stamp), stamp + ahead, mono + (i * 15_000L)));
        }

        Assert.StartsWith("2 " + ((3 * day) + 20_000) + " ", await Next());
        for (int i = 0; i < 3; i++)
        {
            long stamp = (3 * day) + (i * 10_000L);
            Enqueue(Alive(AliveXml(1, true, stamp), stamp + ahead, mono + (i * 15_001L)));
        }

        await Wait.UntilAsync(() => dispatcher.Handled >= 6, "the alives handled");
        Assert.Equal(5, dispatcher.Unreadable);
    }

    [Fact]
    public async Task AnAliveThatFitsTheLimitPackedButNotUnpackedAndOneByteOverTheLimitAreUnreadable()
    {
        const int limit = 1000;
        var log = new CapturingLogger();
        SessionQueue packedQueue = NewQueue();
        AliveDispatcher packed = Started(queue: packedQueue, logger: log, maxMessageSize: limit);
        string xml = "<!--" + new string('x', 5000) + "-->" + AliveXml(2, true, FixedTimestamp);
        byte[] gzip;
        using (var output = new MemoryStream())
        {
            using (var stream = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(xml), TestContext.Current.CancellationToken);
            }

            gzip = output.ToArray();
        }

        Assert.True(gzip.Length <= limit);
        Enqueue(
            packedQueue,
            new RawDelivery(gzip, gzip.Length, "-.-.-.alive.-.-.-.-", "gzip", 0, 0, Stamp.Of(0), null));
        await Wait.UntilAsync(() => packed.Handled >= 1, "the packed alive handled");
        Assert.Equal(1, packed.Unreadable);
        Assert.False(_posted.Reader.TryRead(out _));
        string reason = MessageBody.Read(gzip, "gzip", limit).Refusal!;
        Assert.Contains(reason, Assert.Single(log.Lines), StringComparison.Ordinal);

        var plainLog = new CapturingLogger();
        SessionQueue plainQueue = NewQueue();
        AliveDispatcher plain = Started(queue: plainQueue, logger: plainLog, maxMessageSize: limit);
        byte[] over = new byte[limit + 1];
        Enqueue(plainQueue, new RawDelivery(over, over.Length, "-.-.-.alive.-.-.-.-", null, 0, 0, Stamp.Of(0), null));
        await Wait.UntilAsync(() => plain.Handled >= 1, "the plain alive handled");
        Assert.Equal(1, plain.Unreadable);
        Assert.False(_posted.Reader.TryRead(out _));
        Assert.Contains(
            (limit + 1).ToString(CultureInfo.InvariantCulture) + " bytes, over the maximum message size",
            Assert.Single(plainLog.Lines),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task AThousandUnreadableDeliveriesLogTwoWarningsAndTheRestDebug()
    {
        var log = new CapturingLogger();
        SessionQueue queue = NewQueue();
        AliveDispatcher dispatcher = Started(queue: queue, logger: log);
        for (int i = 0; i < 1_000; i++)
        {
            Enqueue(queue, Alive("<alive", i));
        }

        await Wait.UntilAsync(() => dispatcher.Handled >= 1_000, "a thousand unreadable alives handled");
        Assert.Equal(1_000, dispatcher.Unreadable);
        Assert.Equal(2, log.Lines.Count(line => line.StartsWith("WARN ", StringComparison.Ordinal)));
        Assert.Equal(998, log.Lines.Count(line => line.StartsWith("DEBUG ", StringComparison.Ordinal)));
        Assert.Contains(log.Lines, line => line.Contains(", 1 so far:", StringComparison.Ordinal));
        Assert.Contains(log.Lines, line => line.Contains(", 1000 so far:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StopWhileTheActorHoldsTheFirstAliveReturnsAtOnceDropsTheQueuedAndEndsAfterTheFirst()
    {
        SessionQueue queue = NewQueue();
        var entered = Channel.CreateUnbounded<long>();
        using var gate = new SemaphoreSlim(0);
        var dispatcher = new AliveDispatcher(
            queue,
            MaxMessageSize,
            _offsets,
            new DelegateAliveFacts((producer, generatedAt, markAt, received, subscribed, changes) =>
            {
                entered.Writer.TryWrite(generatedAt);
                gate.Wait(TestContext.Current.CancellationToken);
                _actor.Alive(producer, generatedAt, markAt, received, subscribed, changes);
            }),
            _clock);
        Track(dispatcher);
        Start(dispatcher);
        Enqueue(queue, Alive(AliveXml(2, true, FixedTimestamp), 1));
        try
        {
            Assert.Equal(
                FixedTimestamp,
                await entered.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("the first alive entered"));
            for (int i = 0; i < 5; i++)
            {
                Enqueue(queue, Alive(AliveXml(2, true, FixedTimestamp), 2 + i));
            }

            Assert.Equal(5, dispatcher.Queued);
            await Task.Run(dispatcher.Stop, TestContext.Current.CancellationToken)
                .OrHang("the stop returned while the actor held the first alive");
            Assert.Equal(0, dispatcher.Queued);
            Assert.False(dispatcher.Ended.IsCompleted);
        }
        finally
        {
            // one for each of the six alives, so a failed assertion leaves none of them blocked
            gate.Release(6);
        }

        await dispatcher.Ended.OrHang("the dispatcher ended");
        Assert.Equal(1, dispatcher.Handled);
        Assert.StartsWith("2 ", await Next());
        Assert.False(_posted.Reader.TryRead(out _));
    }

    [Fact]
    public async Task TheOverflowLogIsSilentBelowTheNextThousandAndReportsTheRealCountOfABurst()
    {
        var log = new CapturingLogger();
        SessionQueue queue = new(1, breaks: false);
        var entered = Channel.CreateUnbounded<int>();
        using var gate = new SemaphoreSlim(0);
        int calls = 0;
        var dispatcher = new AliveDispatcher(
            queue,
            MaxMessageSize,
            _offsets,
            new DelegateAliveFacts((producer, generatedAt, markAt, received, subscribed, changes) =>
            {
                entered.Writer.TryWrite(Interlocked.Increment(ref calls));
                gate.Wait(TestContext.Current.CancellationToken);
                _actor.Alive(producer, generatedAt, markAt, received, subscribed, changes);
            }),
            _clock,
            log);
        Track(dispatcher);
        Enqueue(queue, Alive(AliveXml(2, true, FixedTimestamp), 0));
        Assert.Equal(Offer.Full, queue.Offer(Alive(AliveXml(1, false, FixedTimestamp), 1)));
        Start(dispatcher);
        try
        {
            Assert.Equal(
                1,
                await entered.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("the first alive entered"));
            Assert.Single(log.Lines);

            Enqueue(queue, Alive(AliveXml(2, true, FixedTimestamp), 2));
            for (int i = 0; i < 999; i++)
            {
                Assert.Equal(Offer.Full, queue.Offer(Alive(AliveXml(1, false, FixedTimestamp), 3)));
            }

            gate.Release();
            Assert.Equal(
                2,
                await entered.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("the second alive entered"));
            Assert.Equal(2, log.Lines.Count);
            Assert.Contains("1000 so far", log.Lines[1], StringComparison.Ordinal);

            Enqueue(queue, Alive(AliveXml(2, true, FixedTimestamp), 4));
            for (int i = 0; i < 999; i++)
            {
                Assert.Equal(Offer.Full, queue.Offer(Alive(AliveXml(1, false, FixedTimestamp), 5)));
            }

            gate.Release();
            Assert.Equal(
                3,
                await entered.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("the third alive entered"));
            Assert.Equal(2, log.Lines.Count);

            Enqueue(queue, Alive(AliveXml(2, true, FixedTimestamp), 6));
            for (int i = 0; i < 501; i++)
            {
                Assert.Equal(Offer.Full, queue.Offer(Alive(AliveXml(1, false, FixedTimestamp), 7)));
            }

            gate.Release();
            Assert.Equal(
                4,
                await entered.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("the fourth alive entered"));
            Assert.Equal(3, log.Lines.Count);
            Assert.Contains("2500 so far", log.Lines[2], StringComparison.Ordinal);

            gate.Release();
            await Wait.UntilAsync(() => dispatcher.Handled >= 4, "the four alives handled");
        }
        finally
        {
            // one for each of the four alives, so a failed assertion leaves none of them blocked
            gate.Release(4);
        }
    }

    [Fact]
    public async Task TheAlivesTheCloseDropsReadAsNoneQueued()
    {
        SessionQueue queue = NewQueue();
        var waiting = new AliveDispatcher(queue, MaxMessageSize, _offsets, _actor, _clock);
        Track(waiting);
        for (int i = 0; i < 3; i++)
        {
            Enqueue(queue, Alive(AliveXml(2, true, FixedTimestamp), i));
        }

        Assert.Equal(3, waiting.Queued);
        waiting.Stop();
        Assert.True(await waiting.AwaitStop(_clock.MonoMillis(), Thread.CurrentThread));
        Assert.Equal(0, waiting.Queued);
        Assert.False(_posted.Reader.TryRead(out _));
    }

    private AliveDispatcher Started(
        SessionQueue? queue = null,
        IAliveFacts? actor = null,
        ILogger? logger = null,
        int maxMessageSize = MaxMessageSize)
    {
        var started = new AliveDispatcher(
            queue ?? _queue,
            maxMessageSize,
            _offsets,
            actor ?? _actor,
            _clock,
            logger);
        Track(started);
        Start(started);
        return started;
    }

    private void Track(AliveDispatcher dispatcher) => _dispatchers.Add(dispatcher);

    private void Start(AliveDispatcher dispatcher)
    {
        _started.Add(dispatcher);
        dispatcher.Start();
    }

    private static SessionQueue NewQueue() => new(AliveCapacity, AliveMaxBytes, breaks: false);

    private void Enqueue(RawDelivery delivery) => Enqueue(_queue, delivery);

    private static void Enqueue(SessionQueue queue, RawDelivery delivery)
        => Assert.Equal(Offer.Queued, queue.Offer(delivery));

    private async Task<string> Next()
        => (await _posted.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("an alive posted"))
            .ToString();

    private async Task<Stamp> NextStamp()
        => await _stamps.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("an alive stamp");

    private async Task<long> NextMark()
        => await _marks.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("an alive mark");

    private static string AliveXml(long product, bool subscribed, long timestamp = FixedTimestamp)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"<alive product=\"{product}\" timestamp=\"{timestamp}\" subscribed=\"{(subscribed ? 1 : 0)}\"/>");

    /// <summary>Its monotonic reading is <paramref name="receivedAt"/> plus <see cref="MonoShift"/>: never the same number as its wall one.</summary>
    private static RawDelivery Alive(string xml, long receivedAt) => Alive(xml, receivedAt, receivedAt + MonoShift);

    /// <summary>Received at <paramref name="receivedAt"/> by the SDK's wall clock and <paramref name="mono"/> by its monotonic one.</summary>
    private static RawDelivery Alive(string xml, long receivedAt, long mono)
    {
        byte[] body = Encoding.UTF8.GetBytes(xml);
        return new RawDelivery(
            body,
            body.Length,
            "-.-.-.alive.-.-.-.-",
            null,
            0,
            0,
            new Stamp(receivedAt, mono),
            null);
    }

    private sealed record Posted(string Text)
    {
        public override string ToString() => Text;
    }

    private sealed class OrderClockOffsets : ClockOffsets
    {
        private readonly List<string> _order;

        internal OrderClockOffsets(List<string> order)
            : base(id => id == 1 || id == 2) => _order = order;

        internal override long MarkAlive(long producerId, long generatedAt, Stamp received)
        {
            _order.Add("mark");
            return base.MarkAlive(producerId, generatedAt, received);
        }

        internal override void Alive(long producerId, long generatedAt, Stamp received)
        {
            _order.Add("alive");
            base.Alive(producerId, generatedAt, received);
        }
    }

    private sealed class RecordingAliveFacts : IAliveFacts
    {
        private readonly Channel<Posted> _posted;
        private readonly Channel<Stamp> _stamps;
        private readonly Channel<long> _marks;

        internal RecordingAliveFacts(Channel<Posted> posted, Channel<Stamp> stamps, Channel<long> marks)
        {
            _posted = posted;
            _stamps = stamps;
            _marks = marks;
        }

        public void Alive(
            long producerId, long generatedAt, long markAt, Stamp received, bool subscribed, long stateChanges)
        {
            _stamps.Writer.TryWrite(received);
            _marks.Writer.TryWrite(markAt);
            _posted.Writer.TryWrite(new Posted(string.Create(
                CultureInfo.InvariantCulture,
                $"{producerId} {generatedAt} {received.Wall} {(subscribed ? "true" : "false")} {Thread.CurrentThread.Name}")));
        }
    }
}
