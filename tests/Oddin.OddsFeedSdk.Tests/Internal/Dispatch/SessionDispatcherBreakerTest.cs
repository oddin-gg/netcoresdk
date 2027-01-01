using System.Text.RegularExpressions;
using Oddin.OddsFeedSdk.AMQP.EventArguments;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Dispatch.EventArguments;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>
/// A session's dispatcher's breaker tests: the routing key and the payload name one event, in every
/// family and every shape of id, and what a message that names none, or another, does to the
/// callbacks, the caches, the recovery and the log.
/// </summary>
public class SessionDispatcherBreakerTest : IAsyncLifetime
{
    private static readonly string[] EveryId =
    [
        string.Empty,
        " ",
        "&#9;",
        "&#10;",
        "od:match:",
        " od:match:198314",
        "od:match:1983 14",
    ];

    private static readonly string[] BigIds =
    [
        "od:match:9223372036854775807",
        "od:match:9223372036854775808",
        "od:match:99999999999999999999999999",
        "od:match:-198314",
        "od:match:198314.0",
        "od:match:0x30562",
    ];

    private static readonly (string Name, string Xml)[] AllFamilies =
    [
        ("odds_change", Live(SessionDispatchWorld.OddsChange)),
        ("bet_stop", Live(SessionDispatchWorld.BetStop)),
        ("bet_settlement", Live("feed/bet_settlement/bet_settlement.xml")),
        ("rollback_bet_settlement", Live("feed/rollback_bet_settlement/rollback_bet_settlement.xml")),
        ("bet_cancel", Live("feed/bet_cancel/bet_cancel.xml")),
        ("rollback_bet_cancel", Live("feed/rollback_bet_cancel/rollback_bet_cancel.xml")),
        ("fixture_change", Live(SessionDispatchWorld.FixtureChange)),
    ];

    private readonly SessionDispatchWorld _world = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _world.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    public static IEnumerable<object[]> FamiliesWithEveryId()
    {
        foreach ((string name, string xml) in AllFamilies)
        {
            foreach (string id in EveryId)
            {
                yield return [name + " [" + id + "]", xml, id];
            }
        }
    }

    public static IEnumerable<object[]> FamiliesWithABigId()
    {
        foreach ((string name, string xml) in AllFamilies)
        {
            foreach (string id in BigIds)
            {
                yield return [name + " " + id, xml, id];
            }
        }
    }

    public static IEnumerable<object[]> Families() =>
        AllFamilies.Select(family => new object[] { family.Name, family.Xml });

    public static IEnumerable<object[]> Scenarios() =>
        AllFamilies.Take(2).Select(family => new object[] { family.Name, family.Xml });

    public static IEnumerable<object[]> FixtureRoutes() => RoutesWithNoUsableEvent("fixture_change");

    public static IEnumerable<object[]> OddsRoutes() => RoutesWithNoUsableEvent("odds_change");

    [Theory]
    [MemberData(nameof(FamiliesWithEveryId))]
    public void AnEmptyBlankOrBrokenPayloadIdIsUnparsableInEveryFamily(string name, string xml, string id)
    {
        Assert.False(string.IsNullOrEmpty(name));
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(dispatcher, WithId(xml, id), RouteOf(xml));
        Assert.Single(_world.Listener.Unparsable);
        AssertNothingDeliveredNothingCached();
        Assert.Single(_world.Deliveries.Acked);
    }

    [Theory]
    [MemberData(nameof(Families))]
    public void APayloadIdWithATrailingSpaceIsTheSameEventInEveryFamily(string family, string xml)
    {
        Assert.False(string.IsNullOrEmpty(family));
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(dispatcher, WithId(xml, "od:match:198314 "), RouteOf(xml));
        Assert.Empty(_world.Listener.Unparsable);
        var received = Assert.Single(_world.Listener.Messages);
        Assert.Equal(
            SessionDispatchWorld.Match,
            ((IEventMessage<ISportEvent>)received.Message!).Event.Id.ToString());
        Assert.Single(_world.Deliveries.Acked);
    }

    [Theory]
    [MemberData(nameof(FamiliesWithABigId))]
    public void ABigOrOddNumberInThePayloadIsUnparsableInEveryFamily(string name, string xml, string id)
    {
        Assert.False(string.IsNullOrEmpty(name));
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(dispatcher, WithId(xml, id), RouteOf(xml));
        Assert.Single(_world.Listener.Unparsable);
        AssertNothingDeliveredNothingCached();
    }

    [Fact]
    public void NonAsciiDigitsOfAnotherNumberAreAnotherEvent()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.BetStop).Replace("od:match:198314", "od:match:١٩٨٣١٥"),
            "hi.-.live.bet_stop.-.od:match.198314.-");
        Assert.Single(_world.Listener.Unparsable);
        Assert.Empty(_world.Listener.Messages);
    }

    [Fact]
    public void ATrailingColonInThePayloadIdIsTheSameEventForCallbackAndCaches()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        long now = _world.Clock.WallMillis();
        long received = _world.Clock.MonoMillis();
        string change = SessionDispatchWorld.WithStatusAt("5", now)
            .Replace("od:match:198314", "od:match:198314:");
        _world.Handle(dispatcher, change, "hi.-.live.odds_change.-.od:match.198314.-");
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop), "hi.-.live.bet_stop.-.od:match.198314.-");
        Assert.Empty(_world.Listener.Unparsable);
        Assert.Equal(
            ["OnOddsChange", "OnBetStop"],
            _world.Listener.Messages.Select(received => received.Callback));
        Assert.Equal(
            new URN(SessionDispatchWorld.Match),
            ((IEventMessage<ISportEvent>)_world.Listener.Messages[0].Message!).Event.Id);
        string call = Assert.Single(_world.Caches.Calls);
        Assert.Equal($"OddsChange od:match:198314 2 {now} 0 {received} True 5", call);
    }

    [Fact]
    public void TheLargestNumberOnBothSidesIsOneEvent()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(
            dispatcher,
            WithId(Fixtures.Read(SessionDispatchWorld.BetStop), "od:match:9223372036854775807"),
            "hi.-.live.bet_stop.-.od:match.9223372036854775807.-");
        Assert.Empty(_world.Listener.Unparsable);
        var received = Assert.Single(_world.Listener.Messages);
        Assert.Equal("OnBetStop", received.Callback);
        Assert.Equal(
            "od:match:9223372036854775807",
            ((IEventMessage<ISportEvent>)received.Message!).Event.Id.ToString());
        Assert.Equal(0, dispatcher.SdkFailures);
        Assert.Equal(0, dispatcher.Unparsable);
        Assert.Single(_world.Deliveries.Acked);
    }

    [Theory]
    [MemberData(nameof(FixtureRoutes))]
    public void AFixtureChangeThatItsRoutingKeyGivesNoEventForRemembersNothing(string name, string route)
    {
        Assert.False(string.IsNullOrEmpty(name));
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(dispatcher, Live(SessionDispatchWorld.FixtureChange), route);
        Assert.Equal(0, _world.FixtureChanges.Size);

        _world.Handle(dispatcher, Live(SessionDispatchWorld.FixtureChange));
        var received = Assert.Single(_world.Listener.Messages);
        Assert.Equal("OnFixtureChange", received.Callback);
    }

    [Fact]
    public void ATrueFixtureChangeIsNotDroppedAsARepeatOfOneWhoseRoutingKeyNamedNoEvent()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(dispatcher, Live(SessionDispatchWorld.FixtureChange), "-.-.-.fixture_change.-.-.-.-");
        _world.Handle(dispatcher, Live(SessionDispatchWorld.FixtureChange));
        Assert.Single(_world.Listener.Messages);
        Assert.Equal(0, dispatcher.RepeatedFixtureChanges);
    }

    [Theory]
    [MemberData(nameof(OddsRoutes))]
    public void AnOddsChangeThatItsRoutingKeyGivesNoEventForWritesNoStatus(string name, string route)
    {
        Assert.False(string.IsNullOrEmpty(name));
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(dispatcher, SessionDispatchWorld.WithStatusAt("5", _world.Clock.WallMillis()), route);
        Assert.Empty(_world.Listener.Messages);
        Assert.Empty(_world.Caches.Calls);

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));
        Assert.Single(_world.Listener.Messages);
    }

    [Theory]
    [MemberData(nameof(OddsRoutes))]
    public void AMessageThatItsRoutingKeyGivesNoEventForReachesNoTypedCallback(string name, string route)
    {
        Assert.False(string.IsNullOrEmpty(name));
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(dispatcher, Live(SessionDispatchWorld.OddsChange), route);
        Assert.Empty(_world.Listener.Messages);
        Assert.Equal(1, dispatcher.Unparsable);
        Assert.Single(_world.Deliveries.Acked);
    }

    [Theory]
    [MemberData(nameof(Families))]
    public void APayloadWithNoEventIdForARoutedEventReachesNoTypedCallback(string family, string xml)
    {
        Assert.False(string.IsNullOrEmpty(family));
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        string body = Regex.Replace(xml, " event_id=\"[^\"]*\"", string.Empty);
        Assert.DoesNotContain("event_id=", body, StringComparison.Ordinal);
        _world.Handle(dispatcher, body, RouteOf(xml));
        Assert.Empty(_world.Listener.Messages);
        Assert.Equal(1, dispatcher.Unparsable);
    }

    [Fact]
    public void AMismatchBetweenTwoValidMessagesTouchesNoStateAndKeepsTheOrder()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        long now = _world.Clock.WallMillis();
        _world.Handle(
            dispatcher,
            SessionDispatchWorld.WithStatusAt("5", now),
            "hi.-.live.odds_change.-.od:match.198314.-");
        string other = SessionDispatchWorld.WithStatusAt("4", now + 10);
        _world.Handle(dispatcher, other, "hi.-.live.odds_change.-.od:match.198315.-");
        _world.Handle(
            dispatcher,
            WithId(SessionDispatchWorld.WithStatusAt("4", now + 20), "od:match:198315"),
            "hi.-.live.odds_change.-.od:match.198314.-");
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));

        Assert.Equal(
            ["OnOddsChange", "OnBetStop"],
            _world.Listener.Messages.Select(received => received.Callback));
        Assert.Equal(2, _world.Listener.Unparsable.Count);
        Assert.Equal(new ulong[] { 1, 2, 3, 4 }, _world.Deliveries.Acked);
        Assert.Equal(2, _world.Facts.Facts.Count);
        string call = Assert.Single(_world.Caches.Calls);
        Assert.EndsWith(" 5", call, StringComparison.Ordinal);
    }

    [Fact]
    public void AMismatchedFixtureChangeBetweenTwoValidOnesIsNotTheSecondOnesRepeat()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        string xml = Live(SessionDispatchWorld.FixtureChange);
        _world.Handle(dispatcher, xml, "hi.-.live.fixture_change.-.od:match.198315.-");
        Assert.Equal(0, _world.FixtureChanges.Size);
        _world.Handle(dispatcher, xml);
        _world.Handle(dispatcher, xml);
        Assert.Single(_world.Listener.Messages);
        Assert.Equal(1, dispatcher.RepeatedFixtureChanges);
    }

    [Fact]
    public async Task AMismatchingMessageStampedFarAheadLogsNoClockWarningAndTakesNoneOfTheProducersWarnings()
    {
        var log = new CapturingLogger();
        await using var world = new SessionDispatchWorld(log);
        SessionDispatcher dispatcher = world.Dispatcher(MessageInterest.AllMessages);
        string ahead = SessionDispatchWorld.Stamped(
            Live(SessionDispatchWorld.BetStop),
            world.Clock.WallMillis() + 3_600_000);
        world.Handle(dispatcher, ahead, "hi.-.live.bet_stop.-.od:match.198315.-");
        Assert.Single(world.Listener.Unparsable);
        Assert.Empty(log.Lines);

        world.Handle(dispatcher, ahead);
        Assert.Single(world.Listener.Messages);
        string line = Assert.Single(log.Lines);
        Assert.Contains("ahead of its clock", line, StringComparison.Ordinal);
    }

    [Fact]
    public void TheRawListenerStillSeesAMessageWhoseIdsDisagreeBeforeItsUnparsableCallback()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        int unparsableAtRaw = -1;
        _world.Listener.OnRaw = () => unparsableAtRaw = _world.Listener.Unparsable.Count;
        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.BetStop),
            "hi.-.live.bet_stop.-.od:match.198315.-");
        Assert.Equal(0, unparsableAtRaw);
        Assert.Equal(
            "OnRawFeedMessageReceived BET_STOP all hi.-.live.bet_stop.-.od:match.198315.-",
            Assert.Single(_world.Listener.RawCalls));
        UnparsableMessageEventArgs unparsable = Assert.Single(_world.Listener.Unparsable);
        Assert.Equal(Fixtures.Read(SessionDispatchWorld.BetStop), unparsable.GetRawMessage());
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task AMismatchIsToTheRecoveryWhatAnUndecodableBodyIs(string name, string fixture)
    {
        Assert.False(string.IsNullOrEmpty(name));
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        string xml = fixture;
        const string route = "hi.-.live.odds_change.-.od:match.198315.-";

        _world.Handle(dispatcher, "<not-a-feed-message", route);
        _world.Handle(dispatcher, SessionDispatchWorld.SnapshotComplete(2, SessionDispatchWorld.OddsChangeRequest));
        Seen undecodable = await SeenAsync(dispatcher, 1);
        _world.Forget();
        long unparsableBefore = dispatcher.Unparsable;
        long handledBefore = dispatcher.Handled;

        _world.Handle(dispatcher, xml, route);
        _world.Handle(dispatcher, SessionDispatchWorld.SnapshotComplete(2, SessionDispatchWorld.OddsChangeRequest));
        Seen mismatch = await SeenAsync(dispatcher, 1);

        Assert.Equal(undecodable.Facts, mismatch.Facts);
        Assert.Equal(undecodable.Marks, mismatch.Marks);
        Assert.Equal(undecodable.Epochs, mismatch.Epochs);
        Assert.Equal(undecodable.Acked, mismatch.Acked);
        Assert.Equal(undecodable.Messages, mismatch.Messages);
        Assert.Equal(undecodable.UnparsableCallbacks, mismatch.UnparsableCallbacks);
        Assert.Equal(["decode false"], undecodable.FailureCallbacks);
        Assert.Equal(undecodable.FailureCallbacks, mismatch.FailureCallbacks);
        Assert.Equal(undecodable.Unparsable, mismatch.Unparsable - unparsableBefore);
        Assert.Equal(undecodable.Handled, mismatch.Handled - handledBefore);
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task AMismatchOfADisabledProducerIsDiscardedAsAnyMessageOfItIs(string name, string fixture)
    {
        Assert.False(string.IsNullOrEmpty(name));
        _world.Producers.SetProducerState(2, false);
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        string xml = fixture;

        _world.Handle(dispatcher, xml);
        _world.Handle(dispatcher, SessionDispatchWorld.SnapshotComplete(2, SessionDispatchWorld.OddsChangeRequest));
        Seen matching = await SeenAsync(dispatcher, 0);
        await _world.FlushEventsAsync();
        Assert.False(_world.HasFailure);
        Assert.Equal(0, dispatcher.SdkFailures);
        Assert.Equal(0, dispatcher.CallbackFailures);
        _world.Forget();
        SessionDispatcher another = _world.Dispatcher(MessageInterest.AllMessages);
        long unparsableBefore = another.Unparsable;

        _world.Handle(another, xml, "hi.-.live.odds_change.-.od:match.198315.-");
        _world.Handle(another, SessionDispatchWorld.SnapshotComplete(2, SessionDispatchWorld.OddsChangeRequest));
        Seen mismatch = await SeenAsync(another, 0);
        await _world.FlushEventsAsync();
        Assert.False(_world.HasFailure);
        Assert.Equal(0, another.SdkFailures);
        Assert.Equal(0, another.CallbackFailures);

        Assert.Equal(matching.Facts, mismatch.Facts);
        Assert.Equal(0, mismatch.Messages);
        Assert.Equal(0, mismatch.UnparsableCallbacks);
        Assert.Equal(0, mismatch.Unparsable - unparsableBefore);
    }

    [Fact]
    public void AMismatchOfAnUnknownProducerIsDroppedSilentlyAsAnyMessageOfOneIs()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        string xml = Live(SessionDispatchWorld.BetStop).Replace("product=\"2\"", "product=\"99\"");
        _world.Handle(dispatcher, xml, "hi.-.live.bet_stop.-.od:match.198314.-");
        int matching = _world.Listener.Unparsable.Count;
        _world.Handle(dispatcher, xml, "hi.-.live.bet_stop.-.od:match.198315.-");
        Assert.Equal(0, matching);
        Assert.Equal(matching, _world.Listener.Unparsable.Count);
        Assert.Empty(_world.Listener.Messages);
        Assert.Equal(0, dispatcher.SdkFailures);
    }

    [Fact]
    public void AMismatchAfterTheCloseBeganIsDroppedUnacknowledgedAsAnUndecodableBodyIs()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        dispatcher.Stop();
        _world.Handle(dispatcher, "<not-a-feed-message", "hi.-.live.bet_stop.-.od:match.198315.-");
        int undecodable = _world.Deliveries.Acked.Count;
        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.BetStop),
            "hi.-.live.bet_stop.-.od:match.198315.-");
        Assert.Equal(undecodable, _world.Deliveries.Acked.Count);
        Assert.Empty(_world.Listener.Unparsable);
    }

    [Fact]
    public async Task AThrowingUnparsableCallbackForAMismatchIsTheClientsFailureAndTheSessionGoesOn()
    {
        bool thrown = false;
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        dispatcher.Session.OnUnparsableMessageReceived += (_, _) =>
        {
            thrown = true;
            throw new InvalidOperationException("the client's bug");
        };
        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.BetStop),
            "hi.-.live.bet_stop.-.od:match.198315.-");
        Assert.True(thrown);
        CallbackFailureEventArgs decode = await _world.NextFailureAsync();
        CallbackFailureEventArgs client = await _world.NextFailureAsync();
        Assert.Equal("decode", decode.Callback);
        Assert.Equal("OnUnparsableMessageReceived", client.Callback);
        Assert.True(client.IsClientCode);
        Assert.Single(_world.Deliveries.Acked);

        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));
        var delivered = Assert.Single(_world.Listener.Messages);
        Assert.Equal("OnBetStop", delivered.Callback);
        Assert.Equal(new ulong[] { 1, 2 }, _world.Deliveries.Acked);
        Assert.Equal(2, dispatcher.Handled);
    }

    [Fact]
    public void AMismatchOfAProducerOutsideTheSessionsInterestIsDroppedAsAnyMessageOfItIs()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.PrematchMessagesOnly);
        string xml = Live(SessionDispatchWorld.BetStop);
        _world.Handle(dispatcher, xml, "hi.-.live.bet_stop.-.od:match.198314.-");
        int acked = _world.Deliveries.Acked.Count;
        int facts = _world.Facts.Facts.Count;

        _world.Handle(dispatcher, xml, "hi.-.live.bet_stop.-.od:match.198315.-");

        Assert.Empty(_world.Listener.Messages);
        Assert.Empty(_world.Listener.Unparsable);
        Assert.Equal(0, dispatcher.SdkFailures);
        Assert.Equal(0, dispatcher.Unparsable);
        Assert.Equal(facts, _world.Facts.Facts.Count);
        Assert.Equal(acked + 1, _world.Deliveries.Acked.Count);
    }

    [Fact]
    public async Task TheFailureOfAnIdThatIsNoUrnQuotesOnlyABoundedPreviewOfTheBrokersText()
        => await AssertABoundedPreviewAsync(
            WithId(Live(SessionDispatchWorld.BetStop), "x&#10;ERROR forged line " + new string('y', 300)),
            "hi.-.live.bet_stop.-.od:match.198314.-",
            "the message's event id is no URN: x?ERROR forged line ");

    [Fact]
    public async Task TheFailureOfARoutingKeyThatNamesNoEventQuotesOnlyABoundedPreviewOfTheBrokersText()
        => await AssertABoundedPreviewAsync(
            Live(SessionDispatchWorld.BetStop),
            "x\nERROR forged line " + new string('y', 300),
            "the routing key names no usable event: x?ERROR forged line ");

    [Fact]
    public async Task ADeliveryTakenAfterTheCloseBeganIsNotEvenCountedAndTellsNoOne()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages, attach: false);
        dispatcher.Stop();
        _world.Handle(dispatcher, "<not-a-feed-message", "hi.-.live.bet_stop.-.od:match.198314.-");
        Assert.Equal(0, dispatcher.Unparsable);
        Assert.Equal(0, dispatcher.Handled);
        Seen seen = await SeenAsync(dispatcher, 0);
        Assert.Empty(seen.Facts);
        Assert.Empty(seen.Epochs);
        Assert.Equal(0, seen.Acked);
        await _world.FlushEventsAsync();
        Assert.False(_world.HasFailure);
        Assert.Equal(0, dispatcher.SdkFailures);
        Assert.Equal(0, dispatcher.CallbackFailures);
    }

    private static IEnumerable<object[]> RoutesWithNoUsableEvent(string type)
    {
        yield return ["dash", "-.-.-." + type + ".-.-.-.-"];
        yield return ["sport and no event", "hi.-.live." + type + ".5.-.-.-"];
        yield return ["too big", "hi.-.live." + type + ".-.od:match.99999999999999999999999.-"];
        yield return ["arabic digits", "hi.-.live." + type + ".-.od:match.١٩٨٣١٤.-"];
        yield return ["no shape", "garbage"];
    }

    private static string RouteOf(string xml) => FeedMessages.RoutingKey(xml);

    private static string WithId(string xml, string id) => xml.Replace("od:match:198314", id);

    private static string Live(string fixture) => SessionDispatchWorld.FromLiveProducer(Fixtures.Read(fixture));

    private static async Task AssertABoundedPreviewAsync(string xml, string route, string expectedStart)
    {
        var log = new CapturingLogger();
        await using var world = new SessionDispatchWorld(log);
        SessionDispatcher dispatcher = world.Dispatcher(MessageInterest.AllMessages, logger: log);
        world.Handle(dispatcher, xml, route);
        CallbackFailureEventArgs failure = await world.NextFailureAsync();
        Assert.StartsWith(expectedStart, failure.Exception.Message, StringComparison.Ordinal);
        for (Exception? told = failure.Exception; told is not null; told = told.InnerException)
        {
            AssertBounded(told.Message);
        }

        Assert.NotEmpty(log.Lines);
        Assert.All(log.Lines, AssertBounded);
        foreach (Exception? logged in log.Exceptions)
        {
            for (Exception? told = logged; told is not null; told = told.InnerException)
            {
                AssertBounded(told.Message);
            }
        }
    }

    private static void AssertBounded(string text)
    {
        Assert.DoesNotContain('\n', text);
        Assert.DoesNotContain('\r', text);
        Assert.DoesNotContain(new string('y', 150), text, StringComparison.Ordinal);
    }

    private async Task<Seen> SeenAsync(SessionDispatcher dispatcher, int expectedFailures)
    {
        await _world.FlushEventsAsync();
        var failed = new List<string>();
        while (_world.Failures.Reader.TryRead(out CallbackFailureEventArgs? failure))
        {
            failed.Add(failure.Callback + " " + (failure.IsClientCode ? "true" : "false"));
        }

        Assert.Equal(expectedFailures, failed.Count);
        return new Seen(
            [.. _world.Facts.Facts],
            [.. _world.Facts.Marks],
            [.. _world.Facts.Epochs],
            _world.Deliveries.Acked.Count,
            dispatcher.Unparsable,
            dispatcher.Handled,
            _world.Listener.Messages.Count,
            _world.Listener.Unparsable.Count,
            failed);
    }

    private void AssertNothingDeliveredNothingCached()
    {
        Assert.Empty(_world.Listener.Messages);
        Assert.Equal(0, _world.FixtureChanges.Size);
        Assert.Empty(_world.Facts.Facts);
        Assert.Empty(_world.Caches.Calls);
    }

    private sealed record Seen(
        List<string> Facts,
        List<long> Marks,
        List<long> Epochs,
        int Acked,
        long Unparsable,
        long Handled,
        int Messages,
        int UnparsableCallbacks,
        List<string> FailureCallbacks);
}
