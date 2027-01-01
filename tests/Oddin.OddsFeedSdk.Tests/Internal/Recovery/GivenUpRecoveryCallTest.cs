using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;
using RecordedHttpRequest = Oddin.OddsFeedSdk.TestFakes.RecordedRequest;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>
/// A recovery request that got a 429 and waits for its Retry-After, through the real REST client
/// against the fake API: what happens to it when the machine gives the request up, and when the feed
/// closes.
/// </summary>
public class GivenUpRecoveryCallTest
{
    private const string PreRecovery = "/v1/pre/recovery/initiate_request";
    private const string LiveRecovery = "/v1/live/recovery/initiate_request";
    private const string LiveEventOdds = "/v1/live/odds/events/od:match:1/initiate_request";

    [Fact]
    public async Task ASnapshotRequestWaitingForItsRetryAfterIsNotSentAfterTheChannelWasLost()
    {
        await using Feed feed = await StartAsync();
        // the API asks to wait 2 s; the second reply is what an obsolete request would get
        feed.Api.Respond(PreRecovery, new Reply(429, string.Empty).WithHeader("Retry-After", "2"), new Reply(202, string.Empty));
        long now = feed.Now();
        feed.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedHttpRequest first = await feed.Api.AwaitRequestAsync("POST", PreRecovery);
        string requestId = Parameter(first, "request_id");
        await feed.PauseArmed.OrHang("the Retry-After pause");

        // the machine gives the request up: its snapshot would have gone with the channel
        feed.Session.ChannelLost();
        await feed.GivenUp.Task.OrHang("the request given up");
        // the machine cancels the call before it tells it gave up: what was sent so far was sent before
        int sentBefore = Requests(feed.Api, PreRecovery).Count;

        await feed.Answered.Task.OrHang("the answer of the given-up call");
        await IdleAsync(feed);
        Assert.Equal(sentBefore, Requests(feed.Api, PreRecovery).Count);
        Assert.All(Requests(feed.Api, PreRecovery), request => Assert.Equal(requestId, Parameter(request, "request_id")));
        // the Retry-After passes, and the given-up request is not sent again
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        feed.Actor.Wake();
        await feed.Actor.Barrier().OrHang("the retry time passed");
        Assert.Equal(sentBefore, Requests(feed.Api, PreRecovery).Count);
    }

    [Fact]
    public async Task ASnapshotRequestWaitingForItsRetryAfterIsNotSentAfterTheConnectionWasLost()
    {
        await using Feed feed = await StartAsync();
        feed.Api.Respond(PreRecovery, new Reply(429, string.Empty).WithHeader("Retry-After", "2"), new Reply(202, string.Empty));
        long now = feed.Now();
        feed.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedHttpRequest first = await feed.Api.AwaitRequestAsync("POST", PreRecovery);
        string requestId = Parameter(first, "request_id");
        await feed.PauseArmed.OrHang("the Retry-After pause");

        feed.Actor.Down("test: the connection was lost");
        await feed.GivenUp.Task.OrHang("the request given up");
        // the machine cancels the call before it tells it gave up: what was sent so far was sent before
        int sentBefore = Requests(feed.Api, PreRecovery).Count;

        await feed.Answered.Task.OrHang("the answer of the given-up call");
        await IdleAsync(feed);
        Assert.Equal(sentBefore, Requests(feed.Api, PreRecovery).Count);
        Assert.All(Requests(feed.Api, PreRecovery), request => Assert.Equal(requestId, Parameter(request, "request_id")));
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        feed.Actor.Wake();
        await feed.Actor.Barrier().OrHang("the retry time passed");
        Assert.Equal(sentBefore, Requests(feed.Api, PreRecovery).Count);
    }

    [Fact]
    public async Task AnEventRequestWaitingForItsRetryAfterIsNotSentAfterTheChannelWasLost()
    {
        await using Feed feed = await StartAsync();
        // the producer up first, by a snapshot the API accepts at once
        long now = feed.Now();
        feed.Actor.Alive(Harness.Live, now, Stamp.Of(now), true);
        RecordedHttpRequest snapshot = await feed.Api.AwaitRequestAsync("POST", LiveRecovery);
        feed.Session.SnapshotComplete(Harness.Live, RequestIdOf(snapshot));
        await feed.UpAsync(Harness.Live);
        await IdleAsync(feed);
        await feed.Actor.Barrier().OrHang("the first recovery handled");

        feed.Api.Respond(LiveEventOdds, new Reply(429, string.Empty).WithHeader("Retry-After", "2"), new Reply(202, string.Empty));
        feed.ResetAnswered();
        Task<EventRecoveryReply> reply = feed.Actor.RecoverEvent(Harness.Live, Harness.Match, false);
        RecordedHttpRequest first = await feed.Api.AwaitRequestAsync("POST", LiveEventOdds);
        string requestId = Parameter(first, "request_id");
        await feed.PauseArmed.OrHang("the Retry-After pause");

        feed.Session.ChannelLost();
        await feed.GivenUp.Task.OrHang("the event request given up");
        // the machine cancels the call before it tells it gave up: what was sent so far was sent before
        int sentBefore = Requests(feed.Api, LiveEventOdds).Count;

        await feed.Answered.Task.OrHang("the answer of the given-up call");
        await IdleAsync(feed);
        Assert.Equal(sentBefore, Requests(feed.Api, LiveEventOdds).Count);
        Assert.All(Requests(feed.Api, LiveEventOdds), request => Assert.Equal(requestId, Parameter(request, "request_id")));
        // the caller hears the request was not accepted, once the reply thread has completed it
        var failed = Assert.IsType<EventRecoveryReply.Failed>(await reply.OrHang("the reply"));
        Assert.Equal("its snapshot went with a lost queue", failed.Reason);
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        feed.Actor.Wake();
        await feed.Actor.Barrier().OrHang("the retry time passed");
        Assert.Equal(sentBefore, Requests(feed.Api, LiveEventOdds).Count);
    }

    [Fact]
    public async Task ASnapshotRequestWaitingForItsRetryAfterIsNotSentAfterTheActorClosedWithTheClientOpen()
    {
        await using Feed feed = await StartAsync();
        feed.Api.Respond(PreRecovery, new Reply(429, string.Empty).WithHeader("Retry-After", "2"), new Reply(202, string.Empty));
        long now = feed.Now();
        feed.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        await feed.Api.AwaitRequestAsync("POST", PreRecovery);
        await feed.PauseArmed.OrHang("the Retry-After pause");

        // the client stays open, as the feed's shared REST client does when only the recovery stops
        Assert.True(await feed.Actor.Close().OrHang("the actor's close"));
        // ended with the clock standing still, so without waiting for the 2 s of Retry-After
        Assert.Equal(0, feed.Actor.TrackedTasks());
        Assert.Single(Requests(feed.Api, PreRecovery));
        feed.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Single(Requests(feed.Api, PreRecovery));
    }

    [Fact]
    public async Task ClosingTheFeedEndsAWaitForARetryAfterAtOnceAndSendsNothingMore()
    {
        await using Feed feed = await StartAsync();
        feed.Api.Respond(PreRecovery, new Reply(429, string.Empty).WithHeader("Retry-After", "5"), new Reply(202, string.Empty));
        long now = feed.Now();
        feed.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        await feed.Api.AwaitRequestAsync("POST", PreRecovery);
        await feed.PauseArmed.OrHang("the Retry-After pause");

        // the actor is told that the close begins and the REST client is closed, before anything is waited for
        feed.Actor.Closing();
        feed.Transport.Dispose();
        await feed.Answered.Task.OrHang("the answer of the closed call");
        await IdleAsync(feed);
        // the wait ended with the clock standing still, and no second request went out
        Assert.Single(Requests(feed.Api, PreRecovery));
        feed.Clock.Advance(TimeSpan.FromSeconds(5));
        feed.Actor.Wake();
        await feed.Actor.Barrier().OrHang("the retry time passed");
        Assert.Single(Requests(feed.Api, PreRecovery));
    }

    [Fact]
    public async Task ARequestWaitingForItsRetryAfterStillGoesOutWhileTheMachineTracksIt()
    {
        await using Feed feed = await StartAsync();
        feed.Api.Respond(PreRecovery, new Reply(429, string.Empty).WithHeader("Retry-After", "0"), new Reply(202, string.Empty));
        long now = feed.Now();
        feed.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        await feed.Api.AwaitRequestAsync("POST", PreRecovery);
        await feed.PauseArmed.OrHang("the backoff pause");

        // the transport pauses for its backoff before the second attempt; the clock moves past it
        feed.Clock.Advance(TimeSpan.FromSeconds(1));
        IReadOnlyList<RecordedHttpRequest> sent = await feed.Api.AwaitRequestsAsync("POST", PreRecovery, 2);
        Assert.All(sent, request => Assert.Equal(Parameter(sent[0], "request_id"), Parameter(request, "request_id")));
        feed.Session.SnapshotComplete(Harness.Pre, RequestIdOf(sent[0]));
        await feed.UpAsync(Harness.Pre);
        await feed.Answered.Task.OrHang("the answer of the retry");
        await IdleAsync(feed);
        Assert.Equal(2, Requests(feed.Api, PreRecovery).Count);
    }

    [Fact]
    public async Task ARequestAnsweredAtOnceIsNotAffectedByTheEndOfItsRecovery()
    {
        await using Feed feed = await StartAsync();
        feed.Api.Respond(PreRecovery, new Reply(202, string.Empty));
        long now = feed.Now();
        feed.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedHttpRequest first = await feed.Api.AwaitRequestAsync("POST", PreRecovery);
        await feed.Answered.Task.OrHang("the answer of the call");
        await IdleAsync(feed); // the worker ended with its answer

        feed.Session.SnapshotComplete(Harness.Pre, RequestIdOf(first));
        await feed.UpAsync(Harness.Pre);
        Assert.Single(Requests(feed.Api, PreRecovery)); // sent once
    }

    private static async Task<Feed> StartAsync()
    {
        FakeRestServer api = await FakeRestServer.StartAsync();
        var clock = new HarnessClock(false);
        var time = new PauseClock(clock);
        var settings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(30));
        FeedClock feedClock = FeedClock.Following(time);
        RestTransport transport = RestTestSupport.Transport(settings, feedClock);
        var requests = new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);
        var producers = new ProducersType(Harness.List(4320), clock);
        var told = new Told();
        var log = new CapturingLogger();
        var givenUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        log.OnLine = line =>
        {
            if (line.Contains("given up", StringComparison.Ordinal))
            {
                givenUp.TrySetResult();
            }
        };
        var actor = new RecoveryActor(
            producers,
            Harness.Settings(),
            requests,
            told,
            feedClock,
            log,
            new Random(1),
            RecoveryActor.ControlCapacity,
            RecoveryActor.SampleCapacity,
            RecoveryActor.IssuedKept,
            RecoveryActor.RequestsPerTurn,
            RecoveryActor.SamplesPerTurn);
        var feed = new Feed(api, clock, time, transport, actor, producers, told, givenUp);
        Action<Fact> hook = actor.BeforeHandle;
        actor.BeforeHandle = fact =>
        {
            hook(fact);
            if (fact is Fact.Answered or Fact.EventAnswered)
            {
                feed.Answered.TrySetResult();
            }
        };
        feed.Session = actor.OpenSession(
            new SessionInfo(1, MessageInterest.AllMessages, true),
            new FakeTransport());
        actor.Start();
        actor.Up();
        return feed;
    }

    private static List<RecordedHttpRequest> Requests(FakeRestServer api, string path)
        => api.Requests().Where(request => request.Method == "POST" && request.Path == path).ToList();

    private static long RequestIdOf(RecordedHttpRequest request)
        => long.Parse(Parameter(request, "request_id"), CultureInfo.InvariantCulture);

    private static string Parameter(RecordedHttpRequest request, string name)
    {
        foreach (string pair in (request.Query ?? string.Empty).Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int equals = pair.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0 && pair[..equals] == name)
            {
                return Uri.UnescapeDataString(pair[(equals + 1)..]);
            }
        }

        throw new InvalidOperationException($"{name} not in {request.Query}");
    }

    private static async Task IdleAsync(Feed feed)
        => await Task.Run(
            () => SpinWait.SpinUntil(() => feed.Actor.TrackedTasks() == 0),
            TestContext.Current.CancellationToken).OrHang("the workers idle");

    /// <summary>
    /// The harness clock, and a signal when a timer shorter than the call's deadline is armed: the pause of a
    /// Retry-After or of the backoff before the next attempt.
    /// </summary>
    private sealed class PauseClock : TimeProvider
    {
        private readonly HarnessClock _inner;
        private TaskCompletionSource _pause = NewSignal();

        internal PauseClock(HarnessClock inner) => _inner = inner;

        internal Task PauseArmed => Volatile.Read(ref _pause).Task;

        public override DateTimeOffset GetUtcNow() => _inner.GetUtcNow();

        public override long GetTimestamp() => _inner.GetTimestamp();

        public override long TimestampFrequency => _inner.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            ITimer timer = _inner.CreateTimer(callback, state, dueTime, period);
            if (dueTime != Timeout.InfiniteTimeSpan && dueTime <= TimeSpan.FromSeconds(10))
            {
                Volatile.Read(ref _pause).TrySetResult();
            }

            return timer;
        }

        private static TaskCompletionSource NewSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Feed : IAsyncDisposable
    {
        private TaskCompletionSource _answered = NewSignal();

        internal Feed(
            FakeRestServer api,
            HarnessClock clock,
            PauseClock time,
            RestTransport transport,
            RecoveryActor actor,
            ProducersType producers,
            Told told,
            TaskCompletionSource givenUp)
        {
            Api = api;
            Clock = clock;
            Time = time;
            Transport = transport;
            Actor = actor;
            Producers = producers;
            Told = told;
            GivenUp = givenUp;
        }

        internal FakeRestServer Api { get; }

        internal HarnessClock Clock { get; }

        internal PauseClock Time { get; }

        internal Task PauseArmed => Time.PauseArmed;

        internal RestTransport Transport { get; }

        internal RecoveryActor Actor { get; }

        internal ProducersType Producers { get; }

        internal Told Told { get; }

        internal TaskCompletionSource GivenUp { get; }

        internal ISessionFacts Session { get; set; } = null!;

        internal TaskCompletionSource Answered => Volatile.Read(ref _answered);

        internal long Now() => Clock.GetUtcNow().ToUnixTimeMilliseconds();

        internal async Task UpAsync(long producerId)
        {
            await Told.WaitForCauseAsync(producerId, false).OrHang("the producer up");
            await Actor.Barrier().OrHang("the completion handled");
            Assert.False(Producers.IsProducerDown(producerId));
        }

        internal void ResetAnswered() => Volatile.Write(ref _answered, NewSignal());

        public async ValueTask DisposeAsync()
        {
            await Actor.Close().OrHang("the actor's close");
            Transport.Dispose();
            await Api.DisposeAsync();
        }

        private static TaskCompletionSource NewSignal() =>
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
