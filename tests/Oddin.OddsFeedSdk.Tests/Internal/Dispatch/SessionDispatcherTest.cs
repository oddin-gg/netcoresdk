using System.Globalization;
using System.Text;
using Oddin.OddsFeedSdk.AMQP.EventArguments;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Dispatch.EventArguments;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Amqp;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>
/// A session's dispatcher, one delivery at a time, over the real decoder and message mapper against the
/// fakes: which callback each fixture reaches, what is acknowledged, what the recovery actor hears, and
/// that nothing a step or a callback throws stops the session.
/// </summary>
public class SessionDispatcherTest : IAsyncLifetime
{
    private static readonly string[] WinnerHandicap = ["winner", "handicap"];
    private static readonly string[] Discarded712ThenComplete = ["recoveryDiscarded 2 712", "snapshotComplete 2 712"];
    private static readonly string[] DiscardedOdds = ["recoveryDiscarded 2 2049987833"];
    private static readonly string[] DiscardedTwo = ["recoveryDiscarded 2 2049987833", "recoveryDiscarded 2 4242"];
    private static readonly string[] OddsThenBetStop = ["OnOddsChange", "OnBetStop"];
    private static readonly string[] DiscardedNineOne = ["recoveryDiscarded 2 9", "recoveryDiscarded 2 1"];

    private readonly SessionDispatchWorld _world = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _world.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    // ---- every message family reaches its callback, and is acknowledged

    [Fact]
    public void EachMessageReachesItsCallbackWithTheSessionAndIsAcknowledged()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));
        long receivedFirst = _world.LastReceived;
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));
        _world.Handle(dispatcher, Fixtures.Read("feed/bet_settlement/bet_settlement.xml"));
        _world.Handle(dispatcher, SessionDispatchWorld.FromLiveProducer(
            Fixtures.Read("feed/rollback_bet_settlement/rollback_bet_settlement.xml")));
        _world.Handle(dispatcher, Fixtures.Read("feed/bet_cancel/bet_cancel.xml"));
        _world.Handle(dispatcher, SessionDispatchWorld.FromLiveProducer(
            Fixtures.Read("feed/rollback_bet_cancel/rollback_bet_cancel.xml")));
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.FixtureChange));

        Assert.Equal(
            [
                "OnOddsChange",
                "OnBetStop",
                "OnBetSettlement",
                "OnRollbackBetSettlement",
                "OnBetCancel",
                "OnRollbackBetCancel",
                "OnFixtureChange",
            ],
            _world.Listener.Messages.Select(received => received.Callback));
        Assert.All(
            _world.Listener.Messages,
            received =>
            {
                Assert.Same(dispatcher.Session, received.Session);
                Assert.Same(dispatcher.Session, received.Sender);
            });
        Assert.All(
            _world.Listener.Messages,
            received => Assert.Equal(new URN(SessionDispatchWorld.Match), ((IEventMessage<ISportEvent>)received.Message!).Event.Id));
        Assert.Equal(new ulong[] { 1, 2, 3, 4, 5, 6, 7 }, _world.Deliveries.Acked);
        Assert.Equal(7, dispatcher.Handled);
        Assert.False(_world.HasFailure);
        Assert.Equal(0, dispatcher.SdkFailures);
        Assert.Equal(0, dispatcher.CallbackFailures);

        var oddsChange = (IOddsChange<ISportEvent>)_world.Listener.Messages[0].Message!;
        Assert.Equal(3, oddsChange.Markets!.Count());
        IMessageTimestamp timestamp = oddsChange.Timestamps;
        Assert.Equal(1_777_832_981_632L, timestamp.Created);
        Assert.Equal(receivedFirst, timestamp.Received);
        Assert.Equal(receivedFirst - 500, timestamp.Sent);
        Assert.True(timestamp.Dispatched > 0);
        Assert.Equal(
            Encoding.UTF8.GetBytes(Fixtures.Read(SessionDispatchWorld.OddsChange)),
            oddsChange.RawMessage);
    }

    [Fact]
    public void ACancelCarriesItsVoidReasonAndABetStopItsGroupsSplit()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(dispatcher, Fixtures.Read("feed/bet_cancel/bet_cancel.xml"));
        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.BetStop).Replace("groups=\"all\"", "groups=\"winner|handicap\""));
        var cancel = (IBetCancel<ISportEvent>)_world.Listener.Messages[0].Message!;
        Assert.Equal(new int?[] { 0, 0, 1 }, cancel.Markets!.Select(market => market.VoidReason));
        var stop = (IBetStop<ISportEvent>)_world.Listener.Messages[1].Message!;
        Assert.Equal(WinnerHandicap, stop.Groups);
    }

    [Fact]
    public void TheExtendedListenerGetsEveryMessageDecodedBeforeTheSessionsCallback()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.LiveMessagesOnly);
        string alive = SessionDispatchWorld.Alive(2, true);
        string odds = Fixtures.Read(SessionDispatchWorld.OddsChange);
        _world.Handle(dispatcher, alive);
        _world.Handle(dispatcher, odds);
        Assert.Equal(
            [
                "OnRawFeedMessageReceived ALIVE live -.-.-.alive.-.-.-.-",
                "OnRawFeedMessageReceived ODDS_CHANGE live hi.-.live.odds_change.-.od:match.198314.-",
                "OnOddsChange",
            ],
            _world.Listener.Calls);
        Assert.Equal(new[] { alive, odds }, _world.Listener.RawBodies);
        Assert.Equal(
            1_777_832_981_632L,
            ((IOddsChange<ISportEvent>)_world.Listener.Messages[0].Message!).Timestamps.Created);
    }

    // ---- the recovery actor's facts

    [Fact]
    public void TheRecoveryActorHearsOfEveryMessageAliveAndSnapshotCompleteTheSessionFinished()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));
        _world.Handle(dispatcher, SessionDispatchWorld.Alive(2, false));
        _world.Handle(dispatcher, SessionDispatchWorld.SnapshotComplete(2, 712));

        Assert.Equal(
            [
                "processed 2 1777832981632 request=2049987833",
                "processed 2 1777832981632 request=0",
                "alive 2 1777832981632 subscribed=false",
                "snapshotComplete 2 712",
            ],
            _world.Facts.Facts);
        Assert.Equal(3, _world.Facts.Taken.Count);
        Assert.All(
            _world.Facts.Taken,
            taken =>
            {
                Assert.True(taken.Wall > 0);
                Assert.True(taken.Mono > 0);
            });
        Assert.Equal(2, _world.Listener.Messages.Count);
        Assert.Equal(4, _world.Deliveries.Acked.Count);
    }

    [Fact]
    public void EveryFactCarriesTheEpochOfTheQueueItsDeliveryCameFrom()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Epoch = 3;
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));
        _world.Handle(dispatcher, SessionDispatchWorld.Alive(2, false));
        // a delivery of the channel that replaced it, and then one the old channel had in flight
        _world.Epoch = 4;
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));
        _world.Handle(dispatcher, SessionDispatchWorld.SnapshotComplete(2, 712));
        _world.Epoch = 3;
        _world.Handle(dispatcher, SessionDispatchWorld.Alive(2, true));
        // a disabled producer's snapshot complete is still a snapshot complete of its queue
        _world.Producers.SetProducerState(2, false);
        _world.Epoch = 5;
        _world.Handle(dispatcher, SessionDispatchWorld.SnapshotComplete(2, 713));

        Assert.Equal(
            [
                "processed 2 1777832981632 request=2049987833",
                "alive 2 1777832981632 subscribed=false",
                "processed 2 1777832981632 request=0",
                "snapshotComplete 2 712",
                "alive 2 1777832981632 subscribed=true",
                "recoveryDiscarded 2 713",
                "snapshotComplete 2 713",
            ],
            _world.Facts.Facts);
        Assert.Equal(new long[] { 3, 3, 4, 4, 3, 5 }, _world.Facts.Epochs);
    }

    [Fact]
    public void EveryFactCarriesBothReadingsOfTheFeedClockFromWhenTheDispatcherTookTheDelivery()
    {
        _world.Split = new SplitClock(wall: 5_000, nanos: -3_000_000_000);
        _world.Clock = FeedClock.Of(_world.Split);
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        // the clock moves while the facts are posted: the stamp is the dispatcher's, not the post's
        _world.Facts.BeforePost = () =>
        {
            _world.Split.Wall += 100;
            _world.Split.Nanos += 100_000_000;
        };

        _world.Split.Nanos += 2_000_000_000;
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));
        _world.Split.Wall = 9_000;
        _world.Split.Nanos = 10_000_000_000L;
        _world.Handle(dispatcher, SessionDispatchWorld.Alive(2, true));

        Assert.Equal(new[] { new Stamp(5_000, 2_001), new Stamp(9_000, 13_001) }, _world.Facts.Taken);
    }

    /// <summary>The time a session spends on a replayed message excuses what queued behind it: the end is the callback's.</summary>
    [Fact]
    public void AMessageSaysWhenItsHandlingEndedTheClientsCallbackIncluded()
    {
        _world.Split = new SplitClock(wall: 5_000, nanos: 1_000_000_000);
        _world.Clock = FeedClock.Of(_world.Split);
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        // the client spends 700 ms in its callback
        _world.Listener.OnOdds = _ => _world.Split.Nanos += 700_000_000;

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));

        Assert.Single(_world.Facts.Done);
        Assert.Equal(700, _world.Facts.Done[0] - _world.Facts.Taken[0].Mono);
    }

    /// <summary>The marks are the SDK's: the client's message keeps the stamp the producer gave it.</summary>
    [Fact]
    public void TheRecoveryActorTakesAMessageStampedAheadOfItsProducerAtTheProducersNowAtReceipt()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));
        long ahead = _world.Clock.WallMillis() + (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        _world.Handle(dispatcher, SessionDispatchWorld.Stamped(Fixtures.Read(SessionDispatchWorld.BetStop), ahead));
        long received = _world.LastReceived;
        _world.Handle(dispatcher, SessionDispatchWorld.Stamped(SessionDispatchWorld.Alive(2, true), ahead));

        Assert.Equal(
            [
                "processed 2 1777832981632 request=0",
                "processed 2 " + ahead.ToString(CultureInfo.InvariantCulture) + " request=0",
                "alive 2 " + ahead.ToString(CultureInfo.InvariantCulture) + " subscribed=true",
            ],
            _world.Facts.Facts);
        Assert.Equal(1_777_832_981_632L, _world.Facts.Marks[0]);
        Assert.Equal(received, _world.Facts.Marks[1]);
        Assert.Equal(_world.LastReceived, _world.Facts.Marks[2]);
        Assert.Equal(
            ahead,
            ((IBetStop<ISportEvent>)_world.Listener.Messages[1].Message!).Timestamps.Created);
    }

    [Fact]
    public void TheMarkOfAnEventMessageStampedAheadIsBoundedByTheReceiptAndTakenIsTheLaterTime()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        long received = _world.Clock.WallMillis();
        long ahead = received + (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        string xml = SessionDispatchWorld.Stamped(Fixtures.Read(SessionDispatchWorld.BetStop), ahead);
        RawDelivery delivery = _world.Delivery(
            Encoding.UTF8.GetBytes(xml),
            FeedMessages.RoutingKey(xml));
        _world.Split.Advance(TimeSpan.FromSeconds(30));
        long laterWall = _world.Clock.WallMillis();
        long laterMono = _world.Clock.MonoMillis();

        dispatcher.Handle(delivery);

        Assert.True(laterWall > received);
        Assert.Equal(received, Assert.Single(_world.Facts.Marks));
        Assert.Equal(new Stamp(laterWall, laterMono), Assert.Single(_world.Facts.Taken));
    }

    [Fact]
    public void TheMarkOfAnAliveStampedAheadIsBoundedByTheReceiptAndTakenIsTheLaterTime()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        long received = _world.Clock.WallMillis();
        long ahead = received + (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        string xml = SessionDispatchWorld.Stamped(SessionDispatchWorld.Alive(2, true), ahead);
        RawDelivery delivery = _world.Delivery(
            Encoding.UTF8.GetBytes(xml),
            FeedMessages.RoutingKey(xml));
        _world.Split.Advance(TimeSpan.FromSeconds(30));
        long laterWall = _world.Clock.WallMillis();
        long laterMono = _world.Clock.MonoMillis();

        dispatcher.Handle(delivery);

        Assert.True(laterWall > received);
        Assert.Equal(received, Assert.Single(_world.Facts.Marks));
        Assert.Equal(new Stamp(laterWall, laterMono), Assert.Single(_world.Facts.Taken));
    }

    /// <summary>
    /// A stamp within a second of the producer's now is not clamped to it, but no mark is later than the
    /// SDK's clock when the delivery arrived: a producer's clock ahead of the SDK's counts as the SDK's.
    /// </summary>
    [Fact]
    public void TheRecoveryActorTakesAStampAheadByNoMoreThanASecondNoLaterThanTheSdksClockAtReceipt()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        long ahead = _world.Clock.WallMillis() + 500;
        _world.Handle(dispatcher, SessionDispatchWorld.Stamped(Fixtures.Read(SessionDispatchWorld.BetStop), ahead));
        Assert.True(_world.LastReceived < ahead);
        Assert.Equal(new[] { _world.LastReceived }, _world.Facts.Marks);
    }

    /// <summary>The first alive of a producer, stamped far ahead, has no offset before it: the channel's mark is the copy's.</summary>
    [Fact]
    public void TheSessionsCopyOfAProducersFirstAliveStampedAheadIsMarkedAsTheChannelMarkedIt()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        long now = _world.Clock.WallMillis();
        long ahead = now + (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        // the alive dispatcher first: the mark before its offset is kept, then the offset
        long channel = _world.Offsets.MarkAlive(2, ahead, Stamp.Of(now));
        _world.Offsets.Alive(2, ahead, Stamp.Of(now));
        _world.Handle(dispatcher, SessionDispatchWorld.Stamped(SessionDispatchWorld.Alive(2, true), ahead));
        Assert.Equal(now, channel);
        Assert.Equal(new[] { now }, _world.Facts.Marks);
    }

    [Fact]
    public void TheSessionsCopyOfAProducersFirstAliveStampedAheadHandledBeforeTheChannelsIsMarkedByTheSdksClock()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        long ahead = _world.Clock.WallMillis() + (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        _world.Handle(dispatcher, SessionDispatchWorld.Stamped(SessionDispatchWorld.Alive(2, true), ahead));
        long received = _world.LastReceived;
        Assert.Equal(new[] { received }, _world.Facts.Marks);
        // then the channel's, with the same alive, whose offset is kept after its mark
        long channel = _world.Offsets.MarkAlive(2, ahead, Stamp.Of(received));
        _world.Offsets.Alive(2, ahead, Stamp.Of(received));
        Assert.Equal(received, channel);
        _world.Handle(dispatcher, SessionDispatchWorld.Stamped(SessionDispatchWorld.Alive(2, true), ahead));
        Assert.Equal(new[] { received, received }, _world.Facts.Marks);
    }

    [Fact]
    public void TheSessionsCopyOfAnAliveTheChannelGotTwiceIsMarkedByTheLowerOfTheTwo()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        long now = _world.Clock.WallMillis();
        long stamp = now + 2_000;
        // a resend: the first delivery is 2 s ahead of the SDK's clock, the second finds the stamp current
        long first = _world.Offsets.MarkAlive(2, stamp, Stamp.Of(now));
        _world.Offsets.Alive(2, stamp, Stamp.Of(now));
        long second = _world.Offsets.MarkAlive(2, stamp, Stamp.Of(stamp));
        _world.Offsets.Alive(2, stamp, Stamp.Of(stamp));
        Assert.Equal(now, first);
        Assert.Equal(stamp, second);
        // the session's copy of the first, handled after the second
        _world.Handle(dispatcher, SessionDispatchWorld.Stamped(SessionDispatchWorld.Alive(2, true), stamp));
        Assert.Equal(new[] { now }, _world.Facts.Marks);
    }

    /// <summary>Every session binds the alive key too: its copy comes after the alive dispatcher kept the offset.</summary>
    [Fact]
    public void TheSessionsCopyOfAnAliveStampedAheadIsMarkedByTheOffsetBeforeIt()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        long now = _world.Clock.WallMillis();
        long ahead = now + (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        Stamp reading = _world.Clock.Stamp();
        // as the alive dispatcher kept them: an alive of a clock 2.5 s behind, then this one's own offset
        _world.Offsets.Alive(2, now - 2_500, reading);
        _world.Offsets.Alive(2, ahead, reading);
        _world.Handle(dispatcher, SessionDispatchWorld.Stamped(SessionDispatchWorld.Alive(2, true), ahead));
        Assert.Equal(new[] { _world.LastReceived - 2_500 }, _world.Facts.Marks);
    }

    [Fact]
    public void AReplaySessionAndAClientsAliveOnlySessionPostNoFacts()
    {
        _world.Handle(_world.Dispatcher(MessageInterest.AllMessages, true), Fixtures.Read(SessionDispatchWorld.OddsChange));
        _world.Handle(
            _world.Dispatcher(MessageInterest.SystemAliveOnlyMessages, false),
            SessionDispatchWorld.Alive(2, true));
        _world.Handle(
            _world.Dispatcher(MessageInterest.SystemAliveOnlyMessages, false),
            SessionDispatchWorld.SnapshotComplete(2, 712));
        Assert.Empty(_world.Facts.Facts);
        Assert.Single(_world.Listener.Messages);
    }

    // ---- the filter

    [Fact]
    public void AMessageOfAProducerTheListDoesNotHaveIsDroppedAndAcknowledged()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.BetStop).Replace("product=\"2\"", "product=\"7\""));
        Assert.Empty(_world.Listener.Messages);
        Assert.Empty(_world.Facts.Facts);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Equal(1, dispatcher.UnknownProducers);
    }

    [Fact]
    public void AMessageOfADisabledProducerOrOneOutsideTheInterestIsDropped()
    {
        SessionDispatcher prematch = _world.Dispatcher(MessageInterest.PrematchMessagesOnly);
        _world.Handle(prematch, Fixtures.Read(SessionDispatchWorld.BetStop));
        _world.Handle(prematch, SessionDispatchWorld.WithStatusAt("5", _world.Clock.WallMillis()));
        Assert.Empty(_world.Listener.Messages);

        _world.Producers.SetProducerState(2, false);
        SessionDispatcher all = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(all, Fixtures.Read(SessionDispatchWorld.BetStop));
        _world.Handle(all, SessionDispatchWorld.WithStatusAt("5", _world.Clock.WallMillis()));
        Assert.Empty(_world.Listener.Messages);
        Assert.Equal(4, _world.Deliveries.Acked.Count);
        Assert.Empty(_world.Facts.Facts);

        _world.Producers.SetProducerState(2, true);
        _world.Handle(all, Fixtures.Read(SessionDispatchWorld.BetStop));
        Assert.Single(_world.Listener.Messages);
        Assert.Empty(_world.Caches.Calls);
    }

    [Fact]
    public void ASnapshotCompleteOfADisabledProducerTellsTheRecoveryActorItWasDiscardedAndThenCompletesAndNothingElse()
    {
        _world.Producers.SetProducerState(2, false);
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));
        _world.Handle(dispatcher, SessionDispatchWorld.Alive(2, true));
        _world.Handle(dispatcher, SessionDispatchWorld.SnapshotComplete(2, 712));

        Assert.Equal(Discarded712ThenComplete, _world.Facts.Facts);
        Assert.Empty(_world.Facts.Marks);
        Assert.Empty(_world.Listener.Messages);
        Assert.Equal(3, _world.Deliveries.Acked.Count);
    }

    [Fact]
    public void TheSnapshotMessagesOfARecoveryDiscardedWhileTheProducerIsDisabledAreToldOnceAndTheClientHearsNoneOfThem()
    {
        _world.Producers.SetProducerState(2, false);
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        for (int message = 0; message < 3; message++)
        {
            _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));
        }

        Assert.Equal(DiscardedOdds, _world.Facts.Facts);
        Assert.Empty(_world.Facts.Marks);
        Assert.Empty(_world.Listener.Messages);
        Assert.Equal(3, _world.Deliveries.Acked.Count);
    }

    [Fact]
    public void TheSnapshotMessagesOfSeveralRecoveriesDiscardedTogetherAreToldOncePerRecovery()
    {
        _world.Producers.SetProducerState(2, false);
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        string other = Fixtures.Read(SessionDispatchWorld.OddsChange).Replace("2049987833", "4242");
        for (int round = 0; round < 3; round++)
        {
            _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));
            _world.Handle(dispatcher, other);
        }

        Assert.Equal(DiscardedTwo, _world.Facts.Facts);
    }

    /// <summary>
    /// A recovery's completion waits for each session's copy of the snapshot complete, so the copy must be told only
    /// when the session's own thread takes it from its queue: after the callback of the message before it has returned,
    /// and not when the broker's thread queues it.
    /// </summary>
    [Fact]
    public async Task ASnapshotCompleteIsToldOnlyAfterTheCallbackOfTheMessageQueuedBeforeItHasReturned()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        var inCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        _world.Listener.OnOdds = _ =>
        {
            inCallback.TrySetResult();
            release.Wait();
        };
        dispatcher.Start();
        try
        {
            string replay = Fixtures.Read(SessionDispatchWorld.OddsChange);
            Assert.Equal(
                Offer.Queued,
                _world.Deliveries.Offer(_world.Delivery(
                    Encoding.UTF8.GetBytes(replay),
                    FeedMessages.RoutingKey(replay))));
            await inCallback.Task.OrHang("the callback entered");
            string marker = SessionDispatchWorld.SnapshotComplete(2, SessionDispatchWorld.OddsChangeRequest);
            Assert.Equal(
                Offer.Queued,
                _world.Deliveries.Offer(_world.Delivery(
                    Encoding.UTF8.GetBytes(marker),
                    FeedMessages.RoutingKey(marker))));
            Assert.Empty(_world.Facts.Facts);
        }
        finally
        {
            release.Set();
        }

        await _world.Facts.WhenFactsAsync(2).OrHang("the two facts");
        Assert.Equal(2, _world.Facts.Facts.Count);
        Assert.Equal("snapshotComplete 2 2049987833", _world.Facts.Facts[^1]);
        dispatcher.Stop();
        await dispatcher.Ended.OrHang("the dispatcher ended");
    }

    [Fact]
    public void ALiveMessageOfADisabledProducerTellsTheRecoveryActorNothing()
    {
        _world.Producers.SetProducerState(2, false);
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));
        _world.Handle(dispatcher, SessionDispatchWorld.Alive(2, true));

        Assert.Empty(_world.Facts.Facts);
        Assert.Equal(2, _world.Deliveries.Acked.Count);
    }

    [Fact]
    public void ASnapshotMessageDiscardedBeforeTheProducerWasEnabledAgainIsToldAndTheOnesAfterItAreProcessed()
    {
        _world.Producers.SetProducerState(2, false);
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));
        _world.Producers.SetProducerState(2, true);
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));
        _world.Handle(dispatcher, SessionDispatchWorld.SnapshotComplete(2, SessionDispatchWorld.OddsChangeRequest));

        Assert.Equal(
            [
                "recoveryDiscarded 2 2049987833",
                "processed 2 1777832981632 request=2049987833",
                "snapshotComplete 2 2049987833",
            ],
            _world.Facts.Facts);
    }

    [Fact]
    public void AMessageOfAProducerOutsideTheSessionsInterestTellsNothingWhenDisabled()
    {
        SessionDispatcher prematch = _world.Dispatcher(MessageInterest.PrematchMessagesOnly);
        _world.Producers.SetProducerState(2, false);
        _world.Handle(prematch, Fixtures.Read(SessionDispatchWorld.OddsChange));
        _world.Handle(prematch, SessionDispatchWorld.SnapshotComplete(2, SessionDispatchWorld.OddsChangeRequest));

        Assert.Empty(_world.Facts.Facts);
        Assert.Equal(2, _world.Deliveries.Acked.Count);
    }

    [Fact]
    public void ASnapshotCompleteOfAProducerOutsideTheSessionsInterestIsIgnoredWhetherItIsEnabledOrNot()
    {
        SessionDispatcher prematch = _world.Dispatcher(MessageInterest.PrematchMessagesOnly);
        _world.Handle(prematch, SessionDispatchWorld.SnapshotComplete(2, 712));
        _world.Producers.SetProducerState(2, false);
        _world.Handle(prematch, SessionDispatchWorld.SnapshotComplete(2, 713));
        Assert.Empty(_world.Facts.Facts);
        Assert.Equal(2, _world.Deliveries.Acked.Count);
    }

    [Fact]
    public void AFixtureChangeDeliveredOnceInAnySessionIsNotDeliveredAgain()
    {
        SessionDispatcher hi = _world.Dispatcher(MessageInterest.HighPriorityMessages);
        SessionDispatcher all = _world.Dispatcher(MessageInterest.AllMessages);
        string change = SessionDispatchWorld.Stamped(Fixtures.Read(SessionDispatchWorld.FixtureChange), 1_000);
        _world.Handle(hi, change);
        _world.Handle(all, change);
        _world.Handle(hi, change);
        _world.Handle(all, SessionDispatchWorld.Stamped(change, 1_001));
        Assert.Equal(
            new long[] { 1_000, 1_001 },
            _world.Listener.Messages.Select(
                received => ((IFixtureChange<ISportEvent>)received.Message!).Timestamps.Created));
        Assert.Equal(2, hi.RepeatedFixtureChanges + all.RepeatedFixtureChanges);
        Assert.Equal(4, _world.Deliveries.Acked.Count);
    }

    // ---- the failure policy

    [Fact]
    public async Task ACallbackThatThrowsIsReportedAndTheNextMessageArrives()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Listener.OnOdds = _ => throw new InvalidOperationException("the client's bug");
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));
        Assert.Equal(
            OddsThenBetStop,
            _world.Listener.Messages.Select(received => received.Callback));
        Assert.Empty(_world.Listener.Unparsable);
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("OnOddsChange", failure.Callback);
        Assert.True(failure.IsClientCode);
        Assert.Same(dispatcher.Session, failure.Session);
        Assert.Equal("the client's bug", failure.Exception.Message);
        Assert.Equal(2, _world.Deliveries.Acked.Count);
        Assert.Equal(2, _world.Facts.Facts.Count);
        Assert.Equal(1, dispatcher.CallbackFailures);
    }

    [Fact]
    public async Task ARawCallbackThatThrowsIsReportedAndTheMessageGoesOn()
    {
        for (int round = 0; round < 2; round++)
        {
            SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
            _world.Listener.ClearCalls();
            _world.Facts.Clear();
            _world.Listener.ThrowingRaw = "OnRawFeedMessageReceived";
            _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));
            Assert.Equal(
                [
                    "OnRawFeedMessageReceived ODDS_CHANGE all hi.-.live.odds_change.-.od:match.198314.-",
                    "OnOddsChange",
                ],
                _world.Listener.Calls);
            CallbackFailureEventArgs failure = await _world.NextFailureAsync();
            Assert.Equal("OnRawFeedMessageReceived", failure.Callback);
            Assert.True(failure.IsClientCode);
            Assert.Equal("the client's bug in OnRawFeedMessageReceived", failure.Exception.Message);
            Assert.Single(_world.Facts.Facts);
            Assert.Equal(1, dispatcher.CallbackFailures);
        }

        Assert.Equal(2, _world.Deliveries.Acked.Count);
        Assert.Empty(_world.Listener.Unparsable);
    }

    [Fact]
    public void AnErrorFromACallbackDoesNotStopTheSession()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Listener.OnOdds = _ => throw new ClientError("an error of the client's");
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));
        Assert.Equal(2, _world.Listener.Messages.Count);
        Assert.Equal(2, _world.Deliveries.Acked.Count);
    }

    [Fact]
    public async Task ABodyThatDoesNotDecodeIsUnparsableAndAcknowledged()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        byte[] broken = Encoding.UTF8.GetBytes("<odds_change product=\"2\"");
        dispatcher.Handle(_world.Delivery(broken, "hi.-.live.odds_change.-.od:match.198314.-"));
        UnparsableMessageEventArgs unparsable = Assert.Single(_world.Listener.Unparsable);
        Assert.Equal("198314", unparsable.EventId);
        Assert.Equal(broken, Encoding.UTF8.GetBytes(unparsable.GetRawMessage()!));
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("decode", failure.Callback);
        Assert.False(failure.IsClientCode);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Empty(_world.Facts.Facts);
        Assert.Equal(1, dispatcher.Unparsable);
    }

    [Fact]
    public void ABodyOverTheMaximumSizeIsUnparsableWithoutItsBytes()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        dispatcher.Handle(new RawDelivery(
            null,
            2 << 20,
            "hi.-.live.odds_change.-.od:match.198314.-",
            null,
            ++_world.Tag,
            0,
            Stamp.Of(1),
            null));
        UnparsableMessageEventArgs unparsable = Assert.Single(_world.Listener.Unparsable);
        Assert.Null(unparsable.GetRawMessage());
        Assert.Equal(1, dispatcher.Oversized);
        Assert.Single(_world.Deliveries.Acked);
    }

    [Fact]
    public async Task AGzipBodyThatCouldNotBeDecodedIsUnparsableWithoutItsBytesAndNotCountedAsOversized()
    {
        byte[] truncated = SessionDispatchWorld.CutGzip(Fixtures.Read(SessionDispatchWorld.OddsChange));
        string reason = MessageBody.Read(truncated, "gzip", SessionDispatchWorld.MaxMessageSize).Refusal!;
        const string key = "hi.-.live.odds_change.-.od:match.198314.-";
        var log = new CapturingLogger();
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, logger: log);
        dispatcher.Handle(new RawDelivery(truncated, truncated.Length, key, "gzip", ++_world.Tag, 0, Stamp.Of(1), null));

        UnparsableMessageEventArgs unparsable = Assert.Single(_world.Listener.Unparsable);
        Assert.Equal("198314", unparsable.EventId);
        Assert.Null(unparsable.GetRawMessage());
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("decode", failure.Callback);
        Assert.False(failure.IsClientCode);
        Assert.Equal(reason + ", on " + key, failure.Exception.Message);
        Assert.Equal(1, dispatcher.Unparsable);
        Assert.Equal(0, dispatcher.Oversized);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Empty(_world.Facts.Facts);
        string line = Assert.Single(log.Lines);
        Assert.StartsWith("WARN The decode of a message failed;", line, StringComparison.Ordinal);
        Assert.Contains(reason, Assert.Single(log.Exceptions)!.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheRoutingKeyInTheTextOfADeliveryWithoutABodyIsOneLineAndCut()
    {
        const string key = "hi.-.live.odds_change.-.od:match.198314.-";
        string hostile = key + "\r\nERROR forged\u2028line\u0000" + new string('x', 300);
        byte[] truncated = SessionDispatchWorld.CutGzip(Fixtures.Read(SessionDispatchWorld.OddsChange));
        string reason = MessageBody.Read(truncated, "gzip", SessionDispatchWorld.MaxMessageSize).Refusal!;
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);

        dispatcher.Handle(new RawDelivery(null, 2 << 20, hostile, null, ++_world.Tag, 0, Stamp.Of(1), null));
        string tooLarge = (await _world.NextFailureAsync()).Exception.Message;
        dispatcher.Handle(new RawDelivery(truncated, truncated.Length, hostile, "gzip", ++_world.Tag, 0, Stamp.Of(1), null));
        string refused = (await _world.NextFailureAsync()).Exception.Message;

        const string shown = "hi.-.live.odds_change.-.od:match.198314.-??ERROR forged?line?xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx…";
        Assert.Equal(
            "a message of " + (2 << 20).ToString(CultureInfo.InvariantCulture)
            + " bytes, over the maximum message size, on " + shown,
            tooLarge);
        Assert.Equal(reason + ", on " + shown, refused);
        Assert.Equal(1, dispatcher.Oversized);
    }

    [Fact]
    public void AnUnparsableMessageWhoseRoutingKeyNamesNoEventReachesTheClientWithoutAnEventId()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        dispatcher.Handle(_world.Delivery(Encoding.UTF8.GetBytes("<alive"), "-.-.-.alive.-.-.-.-"));
        UnparsableMessageEventArgs unparsable = Assert.Single(_world.Listener.Unparsable);
        Assert.Equal(MessageType.ALIVE, unparsable.MessageType);
        Assert.Equal(string.Empty, unparsable.Producer);
        Assert.Equal(string.Empty, unparsable.EventId);
        Assert.Equal("<alive", unparsable.GetRawMessage());
        Assert.Empty(_world.Listener.Messages);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Equal(1, dispatcher.Unparsable);

        dispatcher.Handle(_world.Delivery(
            Encoding.UTF8.GetBytes("<alive"),
            "-.-.-.odds_change.-.od:match.198314.-"));
        Assert.Equal(2, _world.Listener.Unparsable.Count);
        UnparsableMessageEventArgs named = _world.Listener.Unparsable[1];
        Assert.Equal(MessageType.ODDS_CHANGE, named.MessageType);
        Assert.Equal(string.Empty, named.Producer);
        Assert.Equal("198314", named.EventId);
        Assert.Equal("<alive", named.GetRawMessage());
        Assert.Null(typeof(UnparsableMessageEventArgs).GetProperty("Event"));
        Assert.Empty(_world.Listener.Messages);
        Assert.Equal(2, _world.Deliveries.Acked.Count);
        Assert.Equal(2, dispatcher.Unparsable);
    }

    [Fact]
    public async Task AMessageTheSdkCannotBuildReachesNoCallbackAndIsReported()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.BetStop).Replace("od:match:198314", "od:tournament:7"),
            "hi.-.live.bet_stop.-.od:tournament.7.-");
        Assert.Empty(_world.Listener.Messages);
        Assert.Single(_world.Listener.Unparsable);
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("build", failure.Callback);
        Assert.False(failure.IsClientCode);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Single(_world.Facts.Facts);
    }

    [Fact]
    public async Task AMessageTheSdkCannotBuildStillWritesItsCaches()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.BetStop).Replace("od:match:198314", "od:tournament:1042"),
            "hi.-.live.bet_stop.5.od:tournament.1042.-");
        Assert.Single(_world.Listener.Messages);
        Assert.Empty(_world.Caches.Calls);

        // the tournament's own id in the key and the message, but no sport in the key: the SDK cannot build it
        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.FixtureChange).Replace("od:match:198314", "od:tournament:1042"),
            "hi.-.live.fixture_change.-.od:tournament.1042.-");
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("build", failure.Callback);
        Assert.Contains("TournamentFixtureChange od:tournament:1042", _world.Caches.Calls);
        Assert.Single(_world.Listener.Messages);

        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.BetStop).Replace("od:match:198314", "od:tournament:1042"),
            "hi.-.live.bet_stop.5.od:tournament.1042.-");
        Assert.Equal(2, _world.Listener.Messages.Count);
    }

    [Fact]
    public void AnOddsChangeOfATournamentWithAStatusWritesNoCache()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        string xml = Fixtures.Read(SessionDispatchWorld.WithStatus).Replace("od:match:198314", "od:tournament:7");

        _world.Handle(dispatcher, xml, "hi.-.live.odds_change.5.od:tournament.7.-");

        Assert.Empty(_world.Caches.Calls);
        Assert.Single(_world.Deliveries.Acked);
        var received = Assert.Single(_world.Listener.Messages);
        Assert.Equal("OnOddsChange", received.Callback);
        Assert.Equal(
            new URN("od:tournament:7"),
            ((IEventMessage<ISportEvent>)received.Message!).Event.Id);
        Assert.Empty(_world.Listener.Unparsable);
        Assert.Equal(0, dispatcher.Unparsable);
        Assert.Equal(0, dispatcher.SdkFailures);
    }

    [Fact]
    public void AnInterruptACallbackLeavesIsCleared()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Listener.OnOdds = _ => Thread.CurrentThread.Interrupt();
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));
        using var probe = new ManualResetEvent(true);
        Assert.True(probe.WaitOne());
    }

    // ---- closing

    [Fact]
    public async Task ADeliveryTakenOnceTheCloseBeganReachesNoCallbackAndIsNotAcknowledged()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        dispatcher.Start();
        try
        {
            await Wait.UntilAsync(
                () => (dispatcher.Thread.ThreadState & ThreadState.WaitSleepJoin) != 0,
                "the dispatcher waiting");
            // the close begins as the dispatcher waits; the broker delivers before the connection closes
            dispatcher.Stop();
            string xml = Fixtures.Read(SessionDispatchWorld.OddsChange);
            Assert.Equal(
                Offer.Closed,
                _world.Deliveries.Offer(_world.Delivery(
                    Encoding.UTF8.GetBytes(xml),
                    FeedMessages.RoutingKey(xml))));
            Assert.True(await dispatcher.AwaitStop(_world.Clock.MonoMillis() + 10_000, Thread.CurrentThread)
                .OrHang("the dispatcher stopped"));
        }
        finally
        {
            dispatcher.Stop();
        }

        Assert.Empty(_world.Listener.Messages);
        Assert.Empty(_world.Listener.RawCalls);
        Assert.Empty(_world.Deliveries.Acked);
        Assert.Empty(_world.Facts.Facts);
        Assert.Equal(0, dispatcher.Handled);
    }

    [Fact]
    public void ADeliveryPolledBeforeTheCloseBeganButCalledAfterItReachesNoListenerAndIsNotAcknowledged()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        // the close begins after the poll, in the raw callback: the session's listener is next
        _world.Listener.OnRaw = dispatcher.Stop;
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));
        Assert.Single(_world.Listener.RawCalls);
        Assert.Empty(_world.Listener.Messages);
        Assert.Empty(_world.Deliveries.Acked);
        Assert.Empty(_world.Facts.Facts);
        Assert.Equal(0, dispatcher.Handled);
    }

    [Fact]
    public void ADeliveryPolledBeforeTheCloseBeganButClosedInTheFirstRawCallbackReachesNoLaterCallbackAndIsNotAcknowledged()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        // the close begins in the raw callback: no typed callback is next
        _world.Listener.OnRaw = dispatcher.Stop;
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));
        Assert.StartsWith(
            "OnRawFeedMessageReceived",
            Assert.Single(_world.Listener.RawCalls),
            StringComparison.Ordinal);
        Assert.Empty(_world.Listener.Messages);
        Assert.Empty(_world.Deliveries.Acked);
        Assert.Empty(_world.Facts.Facts);
        Assert.Equal(0, dispatcher.Handled);
    }

    [Fact]
    public void ADeliveryHandledOnceTheFeedsCloseBeganButBeforeThisSessionWasStoppedReachesNothingAndIsNotAcknowledged()
    {
        foreach (string xml in new[]
                 {
                     Fixtures.Read(SessionDispatchWorld.OddsChange),
                     SessionDispatchWorld.Alive(2, true),
                     SessionDispatchWorld.SnapshotComplete(2, 712),
                 })
        {
            SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
            // the feed has marked itself closed; it has not got to this dispatcher yet
            _world.Listener.OnRaw = () => _world.FeedClosed = true;
            _world.Handle(dispatcher, xml);
            Assert.Empty(_world.Listener.Messages);
            Assert.Empty(_world.Facts.Facts);
            Assert.Empty(_world.Deliveries.Acked);
            Assert.Equal(0, dispatcher.Handled);
            _world.FeedClosed = false;
        }
    }

    [Fact]
    public async Task ADeliveryWhoseMessageBuildFailsOnceTheCloseBeganPostsNoFactAndIsNotAcknowledged()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        // the close begins before the build, which then fails, as one the close cuts short does: the
        // delivery returns early, without reaching a listener
        _world.Listener.OnRaw = dispatcher.Stop;
        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.BetStop).Replace("od:match:198314", "od:tournament:7"),
            "hi.-.live.bet_stop.-.od:tournament.7.-");
        Assert.Equal("build", (await _world.NextFailureAsync()).Callback);
        Assert.Empty(_world.Listener.Messages);
        Assert.Empty(_world.Facts.Facts);
        Assert.Empty(_world.Deliveries.Acked);
        Assert.Equal(0, dispatcher.Handled);
    }

    [Fact]
    public void AnAliveOrSnapshotCompletePolledBeforeTheCloseBeganButHandledAfterItPostsNoFactAndIsNotAcknowledged()
    {
        foreach (string message in new[]
                 {
                     SessionDispatchWorld.Alive(2, true),
                     SessionDispatchWorld.SnapshotComplete(2, 712),
                 })
        {
            SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
            // the close begins after the poll, in the raw callback: the fact would be next
            _world.Listener.OnRaw = dispatcher.Stop;
            _world.Handle(dispatcher, message);
            Assert.Single(_world.Listener.RawCalls);
            Assert.Empty(_world.Facts.Facts);
            Assert.Empty(_world.Deliveries.Acked);
            Assert.Equal(0, dispatcher.Handled);
            _world.Listener.ClearCalls();
        }
    }

    [Fact]
    public void ACallbackThatClosesTheSessionStillEndsItsDeliveryWithItsFactAndAcknowledgement()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        // the close begins inside the callback admitted for the delivery: what it began is finished
        _world.Listener.OnOdds = _ => dispatcher.Stop();
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));
        Assert.Single(_world.Listener.Messages);
        Assert.StartsWith("processed", Assert.Single(_world.Facts.Facts), StringComparison.Ordinal);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Equal(1, dispatcher.Handled);
    }

    [Fact]
    public void ACallbackThatClosesTheFeedStillEndsItsDeliveryWithItsFactAndAcknowledgement()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        // the feed's close signal is set inside the callback, before this session was stopped
        _world.Listener.OnOdds = _ => _world.FeedClosed = true;
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));
        Assert.Single(_world.Listener.Messages);
        Assert.StartsWith("processed", Assert.Single(_world.Facts.Facts), StringComparison.Ordinal);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Equal(1, dispatcher.Handled);
    }

    [Fact]
    public void AnAliveOrSnapshotCompleteWhoseFactIsPostedAsTheCloseBeginsIsAcknowledgedWithIt()
    {
        foreach (string message in new[]
                 {
                     SessionDispatchWorld.Alive(2, true),
                     SessionDispatchWorld.SnapshotComplete(2, 712),
                 })
        {
            SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
            // the close begins after the check before the fact, and before the delivery's end: the
            // fact and the acknowledgement go together, as they do after a callback
            _world.Facts.BeforePost = dispatcher.Stop;
            _world.Handle(dispatcher, message);
            Assert.Single(_world.Facts.Facts);
            Assert.Single(_world.Deliveries.Acked);
            Assert.Equal(1, dispatcher.Handled);
            _world.Facts.Clear();
            _world.Deliveries.ClearAcks();
        }
    }

    [Fact]
    public void ADiscardOfADisabledProducersRecoveryWhoseFactIsPostedAsTheCloseBeginsIsAcknowledgedWithIt()
    {
        _world.Producers.SetProducerState(2, false);
        foreach (string message in new[]
                 {
                     Fixtures.Read(SessionDispatchWorld.OddsChange),
                     SessionDispatchWorld.SnapshotComplete(2, SessionDispatchWorld.OddsChangeRequest),
                 })
        {
            SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
            // the close begins after the check before the discard's fact, and before the delivery's end
            _world.Facts.BeforePost = dispatcher.Stop;
            _world.Handle(dispatcher, message);
            Assert.Equal("recoveryDiscarded 2 2049987833", _world.Facts.Facts[0]);
            Assert.Single(_world.Deliveries.Acked);
            Assert.Equal(1, dispatcher.Handled);
            _world.Facts.Clear();
            _world.Deliveries.ClearAcks();
        }
    }

    [Fact]
    public void ADiscardedRecoveryIsToldAgainOnlyOnceEightOthersWereToldAfterIt()
    {
        _world.Producers.SetProducerState(2, false);
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        for (int request = 1; request <= 8; request++)
        {
            _world.Handle(dispatcher, SnapshotMessageOf(request));
        }

        _world.Handle(dispatcher, SnapshotMessageOf(1));
        Assert.Equal(8, _world.Facts.Facts.Count);

        _world.Handle(dispatcher, SnapshotMessageOf(9));
        _world.Handle(dispatcher, SnapshotMessageOf(1));
        Assert.Equal(10, _world.Facts.Facts.Count);
        Assert.Equal(
            DiscardedNineOne,
            _world.Facts.Facts.Skip(8));
    }

    [Fact]
    public async Task AnInterruptedCloseStillWaitsForTheCallbackAndKeepsTheInterrupt()
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        _world.Clock = FeedClock.Of(time);
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        _world.Listener.OnOdds = _ =>
        {
            entered.TrySetResult();
            release.Wait();
        };
        dispatcher.Start();
        try
        {
            string xml = Fixtures.Read(SessionDispatchWorld.OddsChange);
            Assert.Equal(
                Offer.Queued,
                _world.Deliveries.Offer(_world.Delivery(
                    Encoding.UTF8.GetBytes(xml),
                    FeedMessages.RoutingKey(xml))));
            await entered.Task.OrHang("the callback entered");
            dispatcher.Stop();
            Thread.CurrentThread.Interrupt();
            Task<bool> waiting = dispatcher.AwaitStop(_world.Clock.MonoMillis() + 10_000, Thread.CurrentThread);
            bool interrupted = false;
            try
            {
                using var probe = new ManualResetEvent(true);
                probe.WaitOne();
            }
            catch (ThreadInterruptedException)
            {
                interrupted = true;
            }

            Assert.True(interrupted);
            await time.WhenTimersAsync(1).OrHang("the deadline timer");
            release.Set();
            Assert.True(await waiting.OrHang("the wait"));
            Assert.Single(_world.Deliveries.Acked);
            Assert.Single(_world.Facts.Facts);
            Assert.Equal(1, dispatcher.Handled);
        }
        finally
        {
            release.Set();
            dispatcher.Stop();
        }
    }

    [Fact]
    public void ADeliveryHandledOnceTheCloseBeganReachesNothingEvenWithoutARawSubscriber()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, attach: false);
        dispatcher.Stop();

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));

        Assert.Empty(_world.Caches.Calls);
        Assert.Empty(_world.Facts.Facts);
        Assert.Empty(_world.Deliveries.Acked);
        Assert.Equal(0, dispatcher.Handled);
    }

    [Fact]
    public void AnInterruptLeftBeforeTheAckIsConsumedBeforeTheAck()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Facts.BeforePost = () => Thread.CurrentThread.Interrupt();
        bool interrupted = false;
        _world.Deliveries.OnAck = () =>
        {
            try
            {
                using var probe = new ManualResetEvent(true);
                probe.WaitOne();
            }
            catch (ThreadInterruptedException)
            {
                interrupted = true;
            }
        };

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));

        Assert.False(interrupted);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Equal(1, dispatcher.Handled);
    }

    [Fact]
    public void AnUnparsableMessageWhoseHandlerBeginsTheCloseIsStillHandledAndAcknowledged()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, attach: false);
        bool heard = false;
        dispatcher.Session.OnUnparsableMessageReceived += (_, _) =>
        {
            heard = true;
            dispatcher.Stop();
        };

        dispatcher.Handle(_world.Delivery(
            Encoding.UTF8.GetBytes("<odds_change product=\"2\""),
            "hi.-.live.odds_change.-.od:match.198314.-"));

        Assert.True(heard);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Equal(1, dispatcher.Handled);
    }

    [Fact]
    public async Task AnInterruptWhileTheDispatcherWaitsForADeliveryDoesNotEndIt()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        dispatcher.Start();
        try
        {
            await Wait.UntilAsync(
                () => (dispatcher.Thread.ThreadState & ThreadState.WaitSleepJoin) != 0,
                "the dispatcher waiting");
            dispatcher.Thread.Interrupt();
            string xml = Fixtures.Read(SessionDispatchWorld.OddsChange);
            Assert.Equal(
                Offer.Queued,
                _world.Deliveries.Offer(_world.Delivery(
                    Encoding.UTF8.GetBytes(xml),
                    FeedMessages.RoutingKey(xml))));
            Task facts = _world.Facts.WhenFactsAsync(1);
            Assert.Same(facts, await Task.WhenAny(facts, dispatcher.Ended).OrHang("the delivery handled or the dispatcher ended"));
            await facts.OrHang("the delivery handled");
            // the fact is posted before the acknowledgement and the count: wait for the delivery's end
            dispatcher.Stop();
            await dispatcher.Ended.OrHang("the dispatcher ended");
            Assert.Single(_world.Listener.Messages);
            Assert.Single(_world.Deliveries.Acked);
            Assert.Equal(1, dispatcher.Handled);
        }
        finally
        {
            dispatcher.Stop();
            await dispatcher.Ended.OrHang("the dispatcher ended");
        }
    }

    [Fact]
    public void TheSessionsCopyOfAnAliveStampedAheadTakesTheChannelsMarkNotItsOwn()
    {
        _world.Split = new SplitClock(wall: 5_000, nanos: 0);
        _world.Clock = FeedClock.Of(_world.Split);
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        long ahead = 5_000 + (long)TimeSpan.FromMinutes(10).TotalMilliseconds;
        long channel = _world.Offsets.MarkAlive(2, ahead, Stamp.Of(5_000));
        _world.Offsets.Alive(2, ahead, Stamp.Of(5_000));
        Assert.Equal(5_000, channel);
        _world.Split.Wall = 5_000 + (long)TimeSpan.FromMinutes(5).TotalMilliseconds;
        _world.Split.Nanos = 300_000_000_000L;

        _world.Handle(dispatcher, SessionDispatchWorld.Stamped(SessionDispatchWorld.Alive(2, true), ahead));

        Assert.Equal(5_000L, Assert.Single(_world.Facts.Marks));
    }

    [Fact]
    public void ACacheWriteGetsTheTimeOfTheReceiptNotOfTheHandle()
    {
        _world.Split = new SplitClock(wall: 5_000, nanos: 0);
        _world.Clock = FeedClock.Of(_world.Split);
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        string xml = SessionDispatchWorld.WithStatusAt("5", _world.Clock.WallMillis());
        RawDelivery delivery = _world.Delivery(Encoding.UTF8.GetBytes(xml), FeedMessages.RoutingKey(xml));
        _world.Split.Wall = 6_000;
        _world.Split.Nanos = 1_000_000_000L;

        dispatcher.Handle(delivery);

        Assert.Equal("OddsChange od:match:198314 2 5000 1000 1 True 5", Assert.Single(_world.Caches.Calls));
    }

    [Fact]
    public void ATypedEventStopsBeforeALaterSubscriberWhenTheFirstBeginsTheClose()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, attach: false);
        bool first = false;
        bool second = false;
        dispatcher.Session.OnOddsChange += (_, _) =>
        {
            first = true;
            dispatcher.Stop();
        };
        dispatcher.Session.OnOddsChange += (_, _) => second = true;

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));

        Assert.True(first);
        Assert.False(second);
    }

    [Fact]
    public void ARawEventStopsBeforeALaterSubscriberWhenTheFirstBeginsTheClose()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, attach: false);
        bool first = false;
        bool second = false;
        dispatcher.Session.OnRawFeedMessageReceived += (_, _) =>
        {
            first = true;
            dispatcher.Stop();
        };
        dispatcher.Session.OnRawFeedMessageReceived += (_, _) => second = true;

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.OddsChange));

        Assert.True(first);
        Assert.False(second);
    }

    [Fact]
    public void AnUnparsableEventStopsBeforeALaterSubscriberWhenTheFirstBeginsTheClose()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, attach: false);
        bool first = false;
        bool second = false;
        dispatcher.Session.OnUnparsableMessageReceived += (_, _) =>
        {
            first = true;
            dispatcher.Stop();
        };
        dispatcher.Session.OnUnparsableMessageReceived += (_, _) => second = true;

        dispatcher.Handle(_world.Delivery(
            Encoding.UTF8.GetBytes("<odds_change product=\"2\""),
            "hi.-.live.odds_change.-.od:match.198314.-"));

        Assert.True(first);
        Assert.False(second);
    }

    private static string SnapshotMessageOf(long requestId)
        => Fixtures.Read(SessionDispatchWorld.OddsChange).Replace(
            "2049987833",
            requestId.ToString(CultureInfo.InvariantCulture));

    private sealed class ClientError : Exception
    {
        internal ClientError(string message)
            : base(message)
        {
        }
    }
}
