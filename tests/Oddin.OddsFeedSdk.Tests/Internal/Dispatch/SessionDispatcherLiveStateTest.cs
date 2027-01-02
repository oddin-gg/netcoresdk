using System.Globalization;
using System.Text;
using Oddin.OddsFeedSdk.AMQP.Enums;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Entity;
using Xunit;
using Stamp = Oddin.OddsFeedSdk.Internal.Clock.Stamp;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>
/// What a feed message leaves in a match's live state and what a fixture change drops, over the real
/// match and profile caches against the fake API: the status a callback reads, the watermarks that
/// refuse an older message, the takeover of a stamp ahead of its producer, and replay.
/// </summary>
public class SessionDispatcherLiveStateTest : IAsyncLifetime
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private const string Summary = "/v1/sports/en/sport_events/od:match:198314/summary";
    private const string Tournament = "od:tournament:1042";

    private EntityWorld _entities = null!;
    private SessionDispatchWorld _world = null!;

    public async ValueTask InitializeAsync()
    {
        _entities = await EntityWorld.StartAsync();
        _world = new SessionDispatchWorld(entities: _entities);
    }

    public async ValueTask DisposeAsync()
    {
        await _world.DisposeAsync();
        await _entities.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    // ---- what the callback reads from the caches

    [Fact]
    public void AFixtureChangeInvalidatesTheMatchBeforeItsCallbackReadsIt()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.BetStop));
        var message = (IEventMessage<ISportEvent>)_world.Listener.Messages[0].Message!;
        Assert.Equal("Team Alpha vs Team Beta", MatchName(message.Event.Id));
        _world.Entities!.Api.Respond(
            Summary,
            200,
            Fixtures.Read("rest/match_summary/match_summary.xml")
                .Replace("name=\"Team Alpha vs Team Beta\"", "name=\"Team Alpha vs Team Gamma\""));

        _world.Listener.OnFixture = change => _world.Listener.AddRead(MatchName(change.Event.Id));
        _world.Handle(dispatcher, Fixtures.Read(SessionDispatchWorld.FixtureChange));
        Assert.Equal(new object?[] { "Team Alpha vs Team Gamma" }, _world.Listener.Read);
    }

    [Fact]
    public void AFixtureChangeOfATournamentInvalidatesTheTournamentBeforeItsCallbackReadsIt()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.BetStop).Replace("od:match:198314", Tournament),
            "hi.-.live.bet_stop.5.od:tournament.1042.-");
        var message = (IEventMessage<ISportEvent>)_world.Listener.Messages[0].Message!;
        Assert.Equal("Test Tournament", TournamentName(message.Event.Id));
        _world.Entities!.Api.Respond(
            "/v1/sports/en/tournaments/" + Tournament + "/info",
            200,
            Fixtures.Read("rest/tournament_info/tournament_info.xml")
                .Replace("name=\"Test Tournament\"", "name=\"Renamed Tournament\""));

        _world.Listener.OnFixture = change => _world.Listener.AddRead(TournamentName(change.Event.Id));
        _world.Handle(
            dispatcher,
            Fixtures.Read(SessionDispatchWorld.FixtureChange).Replace("od:match:198314", Tournament),
            "hi.-.live.fixture_change.5.od:tournament.1042.-");
        Assert.Equal(new object?[] { "Renamed Tournament" }, _world.Listener.Read);
    }

    [Fact]
    public void AnOddsChangesStatusIsInTheMatchWhenItsCallbackRuns()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Listener.OnOdds = message => _world.Listener.AddRead(StatusOf(_world, message));
        long now = _world.Clock.WallMillis();
        _world.Handle(dispatcher, SessionDispatchWorld.WithStatusAt("5", now));
        _world.Handle(dispatcher, SessionDispatchWorld.WithStatusAt("99", now + 1));
        _world.Handle(dispatcher, SessionDispatchWorld.WithoutStatusAttribute(now + 2));
        Assert.Equal(
            new object?[] { EventStatus.Cancelled, EventStatus.Unknown, EventStatus.Unknown },
            _world.Listener.Read);
    }

    /// <summary>
    /// The live state counts how long ago the feed wrote by the monotonic reading the delivery was
    /// received at, not by its wall one: one clock for the dispatcher and the caches, the monotonic
    /// reading hours from the wall's, so a write stamped with the wrong one never goes quiet.
    /// </summary>
    [Fact]
    public async Task ALiveWriteIsStampedWithTheMonotonicReceiptReadingAndGoesQuietByIt()
    {
        _world.Split.AdvanceMono(TimeSpan.FromHours(5));
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Listener.OnOdds = message => _world.Listener.AddRead(StatusOf(_world, message));
        string live = SessionDispatchWorld.WithStatusAt("1", _world.Clock.WallMillis());
        _world.Handle(dispatcher, live);
        Assert.Equal(new object?[] { EventStatus.Live }, _world.Listener.Read);
        int summaries = _world.Entities!.Requests("GET", Summary).Count;

        _world.Split.AdvanceMono(TimeSpan.FromMilliseconds(LiveState<URN>.StatusAgeMillis - 60_000));
        Assert.NotNull(await _world.Matches!.LiveAsync(new URN(SessionDispatchWorld.Match), Ct));
        Assert.Equal(summaries, _world.Entities.Requests("GET", Summary).Count);

        _world.Split.AdvanceMono(TimeSpan.FromMinutes(2));
        Assert.NotNull(await _world.Matches!.LiveAsync(new URN(SessionDispatchWorld.Match), Ct));
        Assert.Equal(summaries + 1, _world.Entities.Requests("GET", Summary).Count);
    }

    [Fact]
    public void AnOlderMessageDoesNotReplaceTheStatusOfANewerOne()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Listener.OnOdds = message => _world.Listener.AddRead(StatusOf(_world, message));
        long now = _world.Clock.WallMillis();
        _world.Handle(dispatcher, SessionDispatchWorld.WithStatusAt("5", now));
        _world.Handle(dispatcher, SessionDispatchWorld.WithStatusAt("1", now - 5_000));
        Assert.Equal(new object?[] { EventStatus.Cancelled, EventStatus.Cancelled }, _world.Listener.Read);
        Assert.Equal(2, _world.Listener.Messages.Count);
    }

    /// <summary>KD-14: the age is the producer's own, by the offset its alives show.</summary>
    [Fact]
    public void AMessageOlderThanTheStatusAgeByItsProducersClockWritesNoStatus()
    {
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Listener.OnOdds = message => _world.Listener.AddRead(StatusOf(_world, message));
        long now = _world.Clock.WallMillis();
        long halfAnHourAgo = now - (long)TimeSpan.FromMinutes(30).TotalMilliseconds;
        _world.Handle(dispatcher, SessionDispatchWorld.WithStatusAt("5", halfAnHourAgo));
        Assert.Equal(new object?[] { EventStatus.Finished }, _world.Listener.Read);

        // a producer whose clock is half an hour behind the SDK's sent it just now
        _world.Offsets.Alive(2, halfAnHourAgo, Stamp.Of(now));
        _world.Handle(dispatcher, SessionDispatchWorld.WithStatusAt("5", halfAnHourAgo + 1));
        Assert.Equal(EventStatus.Cancelled, Assert.IsType<EventStatus>(_world.Listener.Read[^1]));
    }

    /// <summary>
    /// KD-14 across a step of the SDK's wall clock: the offset an alive measured before it is read as
    /// of the message's own reading, so a fresh message is not refused for the step, and an old one
    /// is not taken for fresh by it.
    /// </summary>
    [Theory]
    [InlineData(30L)]
    [InlineData(-30L)]
    public void TheStatusAgeOfAMessageIsNotMovedByAStepOfTheWallClockAfterItsProducersOffsetWasMeasured(
        long step)
    {
        _world.Split.AdvanceMono(TimeSpan.FromHours(5));
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        _world.Listener.OnOdds = message => _world.Listener.AddRead(StatusOf(_world, message));
        // a producer whose clock is the SDK's: the alive measured no offset
        Stamp alive = _world.Clock.Stamp();
        _world.Offsets.Alive(2, alive.Wall, alive);
        _world.Split.StepWall(TimeSpan.FromMinutes(step));

        // the producer's clock did not step. A message 25 minutes old by it is that old whatever way
        // the wall clock stepped: older than the status age less the minutes the step would add or take
        long producerNow = alive.Wall;
        _world.Handle(
            dispatcher,
            SessionDispatchWorld.WithStatusAt(
                "1",
                producerNow - (long)TimeSpan.FromMinutes(25).TotalMilliseconds));
        Assert.Equal(new object?[] { EventStatus.Finished }, _world.Listener.Read);

        // and one sent now is as fresh as it was, not older than the status age by the step
        _world.Handle(dispatcher, SessionDispatchWorld.WithStatusAt("5", producerNow));
        Assert.Equal(EventStatus.Cancelled, Assert.IsType<EventStatus>(_world.Listener.Read[^1]));
    }

    // ---- a stamp ahead of its producer does not hold back the correct messages that follow

    /// <summary>
    /// A message stamped ten minutes ahead, and then the correct ones, whatever the producer's alives
    /// show - its clock 2.5 s behind the SDK's, or its alives 3 s or 25 s late: the correct one writes
    /// the status the callback reads. Offsets are always established through the alives; an empty map
    /// is a different case (below).
    /// </summary>
    [Theory]
    [InlineData(2_500L)]
    [InlineData(3_000L)]
    [InlineData(25_000L)]
    public async Task AMessageStampedAheadOfItsProducerDoesNotHoldBackTheStatusOfTheOnesThatFollow(long offset)
    {
        await using var feed = new OnSplitClock(_entities);
        feed.Alive(offset);
        feed.Deliver("5", (long)TimeSpan.FromMinutes(10).TotalMilliseconds);
        Assert.Equal(new object?[] { EventStatus.Cancelled }, feed.Read);

        feed.At(1_000);
        feed.Deliver("1", 1_000 - offset - 100);
        feed.At(2_000);
        feed.Deliver("5", 2_000 - offset - 100);
        feed.At(2_500);
        feed.Deliver("1", 2_000 - offset - 600);

        Assert.Equal(
            new object?[] { EventStatus.Cancelled, EventStatus.Live, EventStatus.Cancelled, EventStatus.Cancelled },
            feed.Read);
    }

    [Fact]
    public async Task TheSwapsOfOrdinaryTrafficAreStillRefusedWhateverTheAlivesShow()
    {
        foreach (long offset in new long[] { 100, 3_000, 25_000 })
        {
            await using var feed = new OnSplitClock(_entities);
            feed.Alive(offset);
            feed.Deliver("5", -offset);
            feed.At(2_300);
            feed.Deliver("1", -offset - 2_000);
            feed.At(2_400);
            feed.Deliver("1", -offset + 20_000);
            Assert.Equal(
                new object?[] { EventStatus.Cancelled, EventStatus.Cancelled, EventStatus.Live },
                feed.Read);
        }
    }

    [Fact]
    public async Task BeforeTheFirstAliveABadStampDoesNotHoldBackTheCorrectOnesAndAProducerFarBehindKeepsTheOldRule()
    {
        await using (var feed = new OnSplitClock(_entities))
        {
            feed.Deliver("5", (long)TimeSpan.FromMinutes(10).TotalMilliseconds);
            feed.At(1_000);
            feed.Deliver("1", 1_000 - 50);
            Assert.Equal(new object?[] { EventStatus.Cancelled, EventStatus.Live }, feed.Read);
        }

        await using (var feed = new OnSplitClock(_entities))
        {
            feed.Deliver("5", (long)TimeSpan.FromMinutes(10).TotalMilliseconds);
            feed.At(1_000);
            feed.Deliver("1", 1_000 - 120_000);
            Assert.Equal(new object?[] { EventStatus.Cancelled, EventStatus.Cancelled }, feed.Read);
        }
    }

    /// <summary>
    /// Two sessions, the one that lags handling an older message last: it was received before the
    /// newer one, which a session cannot tell from its own queue, and it does not roll the status back.
    /// </summary>
    [Fact]
    public async Task AMessageReceivedBeforeTheOneThatWroteIsRefusedWhicheverSessionHandlesItLast()
    {
        await using var feed = new OnSplitClock(_entities);
        feed.Alive(100);
        feed.At(10_000);
        feed.Deliver(feed.Dispatcher, "5", (long)TimeSpan.FromMinutes(10).TotalMilliseconds, 10_000);
        feed.At(10_100);
        feed.Deliver(feed.Other, "1", 9_000 - 200, 9_000);
        Assert.Equal(new object?[] { EventStatus.Cancelled, EventStatus.Cancelled }, feed.Read);

        feed.Deliver(feed.Other, "1", 10_100 - 200, 10_100);
        Assert.Equal(EventStatus.Live, Assert.IsType<EventStatus>(feed.Read[^1]));
    }

    /// <summary>
    /// The same update U, then F by its newer stamp, then C received a moment after U but stamped
    /// before it: C is older than U, which wrote correctly, and is refused; one stamped after U takes
    /// over.
    /// </summary>
    [Fact]
    public async Task AMessageOlderThanTheUpdateBeforeAJumpIsRefusedAndOneNewerThanItTakesOver()
    {
        await using var feed = new OnSplitClock(_entities);
        feed.Alive(100);
        feed.At(1_200);
        feed.Deliver(feed.Dispatcher, "5", 1_000 - 200, 1_000);
        feed.Deliver(feed.Other, "1", (long)TimeSpan.FromMinutes(10).TotalMilliseconds, 900);
        feed.Deliver(feed.Other, "5", 1_001 - 250, 1_001);
        Assert.Equal(new object?[] { EventStatus.Cancelled, EventStatus.Live, EventStatus.Live }, feed.Read);

        feed.Deliver(feed.Other, "5", 1_100 - 200, 1_100);
        Assert.Equal(EventStatus.Cancelled, Assert.IsType<EventStatus>(feed.Read[^1]));
    }

    /// <summary>Two sessions: the update received first writes first, then a bad stamp received before it, then a timely one between.</summary>
    [Fact]
    public async Task AMessageReceivedBeforeAnUpdateThatWroteIsRefusedWhateverTheWatermarksReceiptIs()
    {
        await using var feed = new OnSplitClock(_entities);
        feed.Alive(100);
        feed.At(1_100);
        feed.Deliver(feed.Dispatcher, "5", 1_000 - 200, 1_000);
        feed.Deliver(feed.Other, "1", (long)TimeSpan.FromMinutes(10).TotalMilliseconds, 900);
        feed.Deliver(feed.Other, "5", 850, 950);
        Assert.Equal(new object?[] { EventStatus.Cancelled, EventStatus.Live, EventStatus.Live }, feed.Read);
    }

    /// <summary>
    /// A message that answers a recovery request never takes the status over from a later stamp: a
    /// recovery must not move the live state back, and the next live message repairs a bad stamp.
    /// </summary>
    [Fact]
    public async Task AMessageThatAnswersARecoveryRequestNeverTakesTheStatusOverFromALaterStamp()
    {
        await using var feed = new OnSplitClock(_entities);
        feed.Alive(100);
        feed.Deliver("5", (long)TimeSpan.FromMinutes(10).TotalMilliseconds);
        feed.At(1_000);
        feed.DeliverAsAnswerToARecovery("1", 1_000 - 200);
        Assert.Equal(new object?[] { EventStatus.Cancelled, EventStatus.Cancelled }, feed.Read);

        feed.At(2_000);
        feed.Deliver("1", 2_000 - 200);
        Assert.Equal(EventStatus.Live, Assert.IsType<EventStatus>(feed.Read[^1]));
    }

    [Fact]
    public void AReplaysOldMessagesWriteTheStatusAsCurrent()
    {
        SessionDispatcher replay = _world.Dispatcher(MessageInterest.AllMessages, replay: true);
        _world.Listener.OnOdds = message => _world.Listener.AddRead(StatusOf(_world, message));
        _world.Handle(
            replay,
            SessionDispatchWorld.WithStatusAt(
                "5",
                _world.Clock.WallMillis() - (long)TimeSpan.FromDays(1).TotalMilliseconds));
        Assert.Equal(new object?[] { EventStatus.Cancelled }, _world.Listener.Read);
    }

    [Fact]
    public void AReplayPlayedAgainWritesTheStatusOfEachRun()
    {
        SessionDispatcher replay = _world.Dispatcher(MessageInterest.AllMessages, replay: true);
        _world.Listener.OnOdds = message => _world.Listener.AddRead(StatusOf(_world, message));
        long dayAgo = _world.Clock.WallMillis() - (long)TimeSpan.FromDays(1).TotalMilliseconds;
        _world.Handle(replay, SessionDispatchWorld.WithStatusAt("1", dayAgo));
        _world.Handle(replay, SessionDispatchWorld.WithStatusAt("5", dayAgo + 60_000));
        // the same match again, with the timestamps it had the first time
        _world.Handle(replay, SessionDispatchWorld.WithStatusAt("1", dayAgo));
        Assert.Equal(
            new object?[] { EventStatus.Live, EventStatus.Cancelled, EventStatus.Live },
            _world.Listener.Read);
    }

    // ---- helpers

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static T Wait<T>(ValueTask<T> task)
    {
#pragma warning disable VSTHRD002 // the callback reads the caches synchronously, as a client's getter does
        return task.AsTask().OrHang("the cache read").GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
    }

    private static LiveState<URN>.LiveValues Live(SessionDispatchWorld world, URN id)
    {
        LiveState<URN>.LiveValues? values = Wait(world.Matches!.LiveAsync(id));
        Assert.NotNull(values);
        return values;
    }

    private static EventStatus? StatusOf(SessionDispatchWorld world, IEventMessage<ISportEvent> message)
        => Live(world, message.Event.Id).Get(MatchFields.Status);

    private string? MatchName(URN id)
        => Wait(_world.Matches!.MatchAsync(id, En)).Get(MatchFields.Name, En);

    private string? TournamentName(URN id)
        => Wait(_world.Entities!.Profiles.TournamentAsync(id, En)).Get(ProfileFields.TournamentName, En);

    /// <summary>The odds changes and alives of one producer, 2, on a clock the test moves: wall and monotonic together.</summary>
    private sealed class OnSplitClock : IAsyncDisposable
    {
        private readonly SessionDispatchWorld _world;
        private long _elapsed;

        internal OnSplitClock(EntityWorld entities)
        {
            _world = new SessionDispatchWorld(entities: entities);
            _world.Split.AdvanceMono(TimeSpan.FromHours(5));
            Dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
            Other = _world.Dispatcher(MessageInterest.AllMessages);
            Wall0 = _world.Clock.WallMillis();
            Mono0 = _world.Clock.MonoMillis();
            _world.Listener.OnOdds = message => _world.Listener.AddRead(StatusOf(_world, message));
        }

        internal SessionDispatcher Dispatcher { get; }

        internal SessionDispatcher Other { get; }

        internal long Wall0 { get; }

        internal long Mono0 { get; }

        internal IReadOnlyList<object?> Read => _world.Listener.Read;

        /// <summary>Moves to <paramref name="millis"/> after the start.</summary>
        internal void At(long millis)
        {
            _world.Split.Advance(TimeSpan.FromMilliseconds(millis - _elapsed));
            _elapsed = millis;
        }

        /// <summary>An alive of the producer received now, generated <paramref name="offset"/> before: its clock that far behind.</summary>
        internal void Alive(long offset)
            => _world.Offsets.Alive(2, Wall0 + _elapsed - offset, new Stamp(Wall0 + _elapsed, Mono0 + _elapsed));

        /// <summary>A live odds change with this status, stamped <paramref name="stamp"/> after the start, received now.</summary>
        internal void Deliver(string status, long stamp) => Deliver(Dispatcher, status, stamp, _elapsed);

        internal void Deliver(SessionDispatcher to, string status, long stamp, long receivedAt)
            => Deliver(to, SessionDispatchWorld.WithStatusAt(status, Wall0 + stamp), receivedAt);

        internal void DeliverAsAnswerToARecovery(string status, long stamp)
            => Deliver(
                Dispatcher,
                SessionDispatchWorld.WithStatusAt(status, Wall0 + stamp)
                    .Replace("<odds_change ", "<odds_change request_id=\"77\" "),
                _elapsed);

        public async ValueTask DisposeAsync()
        {
            await _world.DisposeAsync();
            GC.SuppressFinalize(this);
        }

        private void Deliver(SessionDispatcher to, string xml, long receivedAt)
        {
            var at = new Stamp(Wall0 + receivedAt, Mono0 + receivedAt);
            to.Handle(_world.Delivery(Encoding.UTF8.GetBytes(xml), FeedMessages.RoutingKey(xml), receivedAt: at));
        }
    }
}
