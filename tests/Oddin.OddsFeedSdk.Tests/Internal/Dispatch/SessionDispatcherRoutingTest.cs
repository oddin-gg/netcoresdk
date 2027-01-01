using Oddin.OddsFeedSdk.AMQP.EventArguments;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Dispatch.EventArguments;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>
/// The rest of the session dispatcher's tests: the routing key and the payload name one event, and
/// what a message that names none, or another, does to the callbacks, the caches and the recovery.
/// </summary>
public class SessionDispatcherRoutingTest : IAsyncLifetime
{
    private readonly SessionDispatchWorld _world = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _world.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    public static IEnumerable<object[]> EventFamilies() =>
    [
        ["odds_change", Live(SessionDispatchWorld.OddsChange)],
        ["bet_stop", Live(SessionDispatchWorld.BetStop)],
        ["bet_settlement", Live("feed/bet_settlement/bet_settlement.xml")],
        ["rollback_bet_settlement", Live("feed/rollback_bet_settlement/rollback_bet_settlement.xml")],
        ["bet_cancel", Live("feed/bet_cancel/bet_cancel.xml")],
        ["rollback_bet_cancel", Live("feed/rollback_bet_cancel/rollback_bet_cancel.xml")],
        ["fixture_change", Live(SessionDispatchWorld.FixtureChange)],
    ];

    [Fact]
    public async Task AFixtureChangeWhoseEventIdIsNoUrnIsUnparsableAndNotRemembered()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        const string key = "hi.-.live.fixture_change.-.od:match.198314.-";
        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.FixtureChange).Replace("od:match:198314", new string('x', 16_384)),
            key);
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("decode", failure.Callback);
        Assert.True(failure.Exception.Message.Length < 200);
        Assert.Empty(_world.Listener.Messages);
        UnparsableMessageEventArgs unparsable = Assert.Single(_world.Listener.Unparsable);
        Assert.Equal("198314", unparsable.EventId);
        Assert.Equal(0, _world.FixtureChanges.Size);
        Assert.Single(_world.Deliveries.Acked);
    }

    [Fact]
    public void AFixtureChangeWhoseRoutingKeyNamesAnotherEventInvalidatesNothing()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));
        Assert.Single(_world.Listener.Messages);

        string change = Fixtures.Read(SessionDispatchWorld.FixtureChange);
        _world.Handle(dispatcher, change, RoutedToAnotherMatch(change));
        Assert.Single(_world.Listener.Unparsable);
        Assert.Empty(_world.Caches.Calls);

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));
        Assert.Equal(2, _world.Listener.Messages.Count);
    }

    [Fact]
    public async Task AFixtureChangeWithNoEventIdIsUnparsableAndNotRemembered()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        const string key = "hi.-.live.fixture_change.-.od:match.198314.-";
        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.FixtureChange).Replace(" event_id=\"od:match:198314\"", string.Empty),
            key);
        Assert.Equal("decode", (await _world.NextFailureAsync()).Callback);
        Assert.Empty(_world.Listener.Messages);
        Assert.Single(_world.Listener.Unparsable);
        Assert.Equal(0, _world.FixtureChanges.Size);
        Assert.Single(_world.Deliveries.Acked);
    }

    [Fact]
    public async Task AMessageThatCarriesNoEventIdIsUnparsableForTheRoutingKeysEvent()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        string stop = Fixtures.Read(SessionDispatchWorld.BetStop);
        _world.Handle(
            dispatcher,
            stop.Replace(" event_id=\"od:match:198314\"", string.Empty),
            RoutedToAnotherMatch(stop));
        Assert.Empty(_world.Listener.Messages);
        UnparsableMessageEventArgs unparsable = Assert.Single(_world.Listener.Unparsable);
        Assert.Equal("198315", unparsable.EventId);
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("decode", failure.Callback);
        Assert.Contains("no event id", failure.Exception.Message, StringComparison.Ordinal);
        Assert.Empty(_world.Facts.Facts);
    }

    [Theory]
    [MemberData(nameof(EventFamilies))]
    public async Task AMessageWhoseRoutingKeyNamesAnotherEventIsUnparsableWhateverItsFamily(string family, string xml)
    {
        Assert.False(string.IsNullOrEmpty(family));
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(dispatcher, xml, RoutedToAnotherMatch(xml));

        UnparsableMessageEventArgs unparsable = Assert.Single(_world.Listener.Unparsable);
        Assert.Equal("198315", unparsable.EventId);
        Assert.Equal(xml, unparsable.GetRawMessage());
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("decode", failure.Callback);
        Assert.False(failure.IsClientCode);
        Assert.Equal(
            "the routing key names od:match:198315 and the message names od:match:198314",
            failure.Exception.Message);
        Assert.Empty(_world.Listener.Messages);
        Assert.Equal(0, _world.FixtureChanges.Size);
        Assert.Empty(_world.Facts.Facts);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Equal(1, dispatcher.Unparsable);
        Assert.Equal(1, dispatcher.Handled);

        _world.Handle(dispatcher, xml);
        var received = Assert.Single(_world.Listener.Messages);
        Assert.Equal(
            new URN(SessionDispatchWorld.Match),
            ((IEventMessage<ISportEvent>)received.Message!).Event.Id);
    }

    [Theory]
    [MemberData(nameof(EventFamilies))]
    public void AReplaySessionTakesAMessageWhoseRoutingKeyNamesAnotherEventAsUnparsableToo(
        string family,
        string xml)
    {
        Assert.False(string.IsNullOrEmpty(family));
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, replay: true);
        _world.Handle(dispatcher, xml, RoutedToAnotherMatch(xml));
        Assert.Single(_world.Listener.Unparsable);
        Assert.Empty(_world.Listener.Messages);
        Assert.Equal(0, _world.FixtureChanges.Size);
    }

    [Fact]
    public void ARecoveryMessageOfADisabledProducerIsDiscardedWhateverItsRoutingKeyNames()
    {
        _world.Producers.SetProducerState(2, false);
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        string xml = Fixtures.Read(SessionDispatchWorld.OddsChange);
        _world.Handle(dispatcher, xml, RoutedToAnotherMatch(xml));

        Assert.Equal(
            ["recoveryDiscarded 2 " + SessionDispatchWorld.OddsChangeRequest],
            _world.Facts.Facts);
        Assert.Empty(_world.Listener.Unparsable);
        Assert.Equal(0, dispatcher.Unparsable);
    }

    [Fact]
    public void ARecoveryMessageWhoseRoutingKeyNamesAnotherEventIsToldToNoOneAndTheSnapshotCompleteStillCompletes()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        string xml = Fixtures.Read(SessionDispatchWorld.OddsChange);
        _world.Handle(dispatcher, xml, RoutedToAnotherMatch(xml));
        _world.Handle(dispatcher, SessionDispatchWorld.SnapshotComplete(2, SessionDispatchWorld.OddsChangeRequest));

        Assert.Single(_world.Listener.Unparsable);
        Assert.Empty(_world.Listener.Messages);
        Assert.Equal(
            ["snapshotComplete 2 " + SessionDispatchWorld.OddsChangeRequest],
            _world.Facts.Facts);
        Assert.Empty(_world.Facts.Marks);
        Assert.Equal(2, _world.Deliveries.Acked.Count);
    }

    [Fact]
    public void ARoutingKeyOfAnotherTypeOfEventThanTheMessageNamesIsUnparsable()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.BetStop),
            "hi.-.live.bet_stop.5.od:tournament.198314.-");
        Assert.Single(_world.Listener.Unparsable);
        Assert.Empty(_world.Listener.Messages);
    }

    [Fact]
    public async Task ARoutingKeyThatNamesNoEventMakesTheMessageUnparsableAndWritesNoCache()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(
            dispatcher,
            SessionDispatchWorld.WithStatusAt("5", _world.Clock.WallMillis()),
            "-.-.-.odds_change.-.-.-.-");
        Assert.Single(_world.Listener.Unparsable);
        Assert.Empty(_world.Listener.Messages);
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("decode", failure.Callback);
        Assert.Contains("no usable event", failure.Exception.Message, StringComparison.Ordinal);
        Assert.Empty(_world.Facts.Facts);
        Assert.Equal(1, dispatcher.Unparsable);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Empty(_world.Caches.Calls);

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));
        Assert.Single(_world.Listener.Messages);
        Assert.Empty(_world.Caches.Calls);
    }

    [Theory]
    [InlineData("od:match:0198314")]
    [InlineData("od:match:+198314")]
    public void AnIdInAnotherFormOfTheSameNumberIsTheSameEvent(string id)
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.BetStop).Replace("od:match:198314", id),
            "hi.-.live.bet_stop.-.od:match.198314.-");
        string change = SessionDispatchWorld.WithStatusAt("5", _world.Clock.WallMillis())
            .Replace("od:match:198314", id);
        _world.Handle(dispatcher, change, "hi.-.live.odds_change.-.od:match.198314.-");
        Assert.Empty(_world.Listener.Unparsable);
        Assert.Equal(2, _world.Listener.Messages.Count);
        string call = Assert.Single(_world.Caches.Calls);
        Assert.StartsWith("OddsChange od:match:198314 2 ", call, StringComparison.Ordinal);
        Assert.EndsWith(" 5", call, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("OD:match:198314")]
    [InlineData("od:Match:198314")]
    [InlineData("xx:match:198314")]
    [InlineData("od:match:198314:1")]
    [InlineData("bad")]
    [InlineData("")]
    public void AnIdThatIsNotTheRoutingKeysUrnIsAnotherEvent(string id)
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.BetStop).Replace("od:match:198314", id),
            "hi.-.live.bet_stop.-.od:match.198314.-");
        Assert.Single(_world.Listener.Unparsable);
        Assert.Empty(_world.Listener.Messages);
    }

    [Fact]
    public async Task AnOddsChangeThatNamesNoEventReachesNoCallbackIsReportedAndTheSessionGoesOn()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(
            dispatcher,
            SessionDispatchWorld.WithStatusAt("5", _world.Clock.WallMillis())
                .Replace(" event_id=\"od:match:198314\"", string.Empty),
            "hi.-.live.odds_change.-.od:match.198314.-");
        Assert.Empty(_world.Listener.Messages);
        Assert.Equal("decode", (await _world.NextFailureAsync()).Callback);
        Assert.Single(_world.Deliveries.Acked);
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));
        Assert.Single(_world.Listener.Messages);
    }

    [Fact]
    public void AnOddsChangeWhoseRoutingKeyNamesAnotherEventWritesNoStatus()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        string change = SessionDispatchWorld.WithStatusAt("5", _world.Clock.WallMillis());
        _world.Handle(dispatcher, change, RoutedToAnotherMatch(change));
        Assert.Single(_world.Listener.Unparsable);
        Assert.Empty(_world.Caches.Calls);

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));
        Assert.Single(_world.Listener.Messages);
    }

    private static string Live(string fixture) => SessionDispatchWorld.FromLiveProducer(Fixtures.Read(fixture));

    private static string RoutedToAnotherMatch(string xml)
        => FeedMessages.RoutingKey(xml).Replace("od:match.198314", "od:match.198315");
}
