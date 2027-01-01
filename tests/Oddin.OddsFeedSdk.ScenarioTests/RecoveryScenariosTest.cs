using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>
/// The recovery over the transport at its edges: a full samples queue when the channel is lost, a refusal
/// of the credentials that holds until a later success of any call, the broker's limit of one connection,
/// and the feed without recovery.
/// </summary>
public class RecoveryScenariosTest : ScenarioTest
{
    private const string WhoamiPath = "/v1/users/whoami";
    private const string SportsPath = "/sports/en/sports";

    public RecoveryScenariosTest(FakeBroker broker)
        : base(broker)
    {
    }

    [Fact]
    public async Task AFullSampleQueueAndAChannelLostAtTheSameMomentRecoverFromTheLastMessageTakenIn()
    {
        const int SampleCapacity = 2;
        const int Messages = 6;
        await using RecoveryScenario scenario = await StartFeedAsync(SampleCapacity);
        long firstRequest = await BringUpAsync(scenario, RecoveryScenario.PrematchProducer);

        RecoveryActor actor = scenario.Open.Actor!;
        Action<Fact> recorded = actor.BeforeHandle;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        int held = 0;
        actor.BeforeHandle = fact =>
        {
            recorded(fact);
            if (fact is Fact.Processed && Interlocked.Exchange(ref held, 1) == 0)
            {
                entered.TrySetResult();
                release.Wait(TestContext.Current.CancellationToken);
            }
        };
        long lastStamp;
        try
        {
            await scenario.PublishLiveOddsChangeAsync(RecoveryScenario.PrematchProducer, "od:match:1");
            await entered.Task.OrHang("the actor took the first message and is held");
            lastStamp = 0;
            for (int i = 2; i <= Messages; i++)
            {
                Clock.Advance(TimeSpan.FromMilliseconds(1));
                lastStamp = await scenario.PublishLiveOddsChangeAsync(
                    RecoveryScenario.PrematchProducer,
                    "od:match:" + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            // the handler of the last message ran, so the samples of the messages before it were posted
            await scenario.WaitForMessageAsync(1, "od:match:" + Messages.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .OrHang("the last message delivered to the handler");
            Assert.True(actor.Counters().FactsDropped() > 0, "the full samples queue dropped a sample");
            string queue = await scenario.SessionQueueAsync(0);
            await Broker.CloseChannelAsync(queue).OrHang("closing the session's channel");
        }
        finally
        {
            release.Set();
            actor.BeforeHandle = recorded;
        }

        await scenario.WaitForStatusAsync(RecoveryScenario.PrematchProducer, down: true)
            .OrHang("the prematch producer down");
        RecordedRequest second = await scenario
            .WaitForRecoveryAsync(RecoveryScenario.PrematchProducer, 2)
            .OrHang("the recovery after the lost channel");
        long secondId = RecoveryScenario.RequestId(second);
        Assert.NotEqual(firstRequest, secondId);

        // the checkpoint the recovery starts from is the last message the actor took in before the loss
        IReadOnlyList<Fact> facts = scenario.Facts.Items;
        int lost = IndexOf(facts, 0, fact => fact is Fact.ChannelLost);
        Assert.True(lost >= 0, "the actor handled the lost channel");
        int reopened = IndexOf(facts, lost + 1, fact => fact is Fact.ChannelReopened { Session: 1 });
        Assert.True(reopened > lost, "the actor handled the reopened channel");
        long lastTaken = 0;
        for (int i = reopened - 1; i >= 0; i--)
        {
            if (facts[i] is Fact.Processed processed)
            {
                lastTaken = processed.GeneratedAt;
                break;
            }
        }

        Assert.True(lastTaken > 0, "the actor took a message in before the channel was lost");
        Assert.True(lastStamp > lastTaken, "the dropped messages lie after the last message taken in");
        long? after = RecoveryScenario.After(second);
        Assert.NotNull(after);
        Assert.True(
            after <= lastTaken,
            $"the recovery starts at {after}, later than the last message taken in {lastTaken}");

        await scenario.PublishSnapshotCompleteAsync(RecoveryScenario.PrematchProducer, secondId);
        await scenario.WaitForStatusAsync(RecoveryScenario.PrematchProducer, down: false, count: 2)
            .OrHang("the prematch producer up again");
        Assert.False(scenario.Producers.IsProducerDown(RecoveryScenario.PrematchProducer));
    }

    [Fact]
    public async Task A401HoldsUntilALaterSuccessOfAnyCallReleasesIt()
    {
        int recoveryPosts = 0;
        long refusedAt = 0;
        long requestAt = 0;
        await using RecoveryScenario scenario = await StartFeedAsync();
        Rest.RespondWith(request =>
        {
            if (string.Equals(request.Method, "GET", StringComparison.Ordinal)
                && string.Equals(request.Path, WhoamiPath, StringComparison.Ordinal))
            {
                return new Reply(401, Unauthorized());
            }

            if (string.Equals(request.Method, "POST", StringComparison.Ordinal)
                && string.Equals(request.Path, RecoveryScenario.PrematchRecoveryPath, StringComparison.Ordinal))
            {
                if (Interlocked.Increment(ref recoveryPosts) == 1)
                {
                    return new Reply(401, Unauthorized());
                }

                Volatile.Write(ref requestAt, scenario.Clock.MonoMillis());
                return new Reply(202, string.Empty);
            }

            return null;
        });
        RecoveryActor actor = scenario.Open.Actor!;
        Action<Fact> recorded = actor.BeforeHandle;
        actor.BeforeHandle = fact =>
        {
            recorded(fact);
            if (fact is Fact.Answered answered && answered.ProducerId == RecoveryScenario.PrematchProducer)
            {
                Volatile.Write(ref refusedAt, scenario.Clock.MonoMillis());
            }
        };

        await scenario.PublishAliveAsync(RecoveryScenario.PrematchProducer);
        RecordedRequest first = await scenario
            .WaitForRecoveryAsync(RecoveryScenario.PrematchProducer, 1)
            .OrHang("the refused recovery request");
        await scenario.WaitForFactHandledAsync(fact =>
                fact is Fact.Answered answered && answered.RequestId == RecoveryScenario.RequestId(first))
            .OrHang("the refusal handled");
        long refused = Volatile.Read(ref refusedAt);
        Assert.True(refused > 0, "the refusal was handled");
        Assert.True(scenario.Producers.IsProducerDown(RecoveryScenario.PrematchProducer));
        Assert.DoesNotContain(scenario.Status.Items, record =>
            record.ProducerId == RecoveryScenario.PrematchProducer && !record.Down);

        // the refusal holds past the backoff: no further request goes out
        TimeSpan backoff = RecoverySettings.Defaults.FirstReissueBackoff;
        long backoffAt = refused + (long)backoff.TotalMilliseconds;
        Clock.Advance(backoff + TimeSpan.FromSeconds(1));
        long pastBackoff = scenario.Clock.MonoMillis();
        actor.Wake();
        await scenario.WaitForFactHandledAsync(fact => fact is Fact.Tick tick && tick.At >= pastBackoff)
            .OrHang("the tick past the backoff handled");
        Assert.Equal(1, scenario.RecoveryCount(RecoveryScenario.PrematchProducer));
        Assert.True(scenario.Producers.IsProducerDown(RecoveryScenario.PrematchProducer));

        // the SDK's own who-am-I check answers 401 too and releases nothing
        Clock.Advance(RecoverySettings.Defaults.Cooldown);
        await scenario.PublishAliveAsync(RecoveryScenario.PrematchProducer);
        await scenario.WaitForAliveHandledAsync(RecoveryScenario.PrematchProducer, 2)
            .OrHang("the alive after the cool-down");
        actor.Wake();
        await Rest.AwaitRequestAsync("GET", WhoamiPath).OrHang("the who-am-I check");
        Clock.Advance(TimeSpan.FromSeconds(1));
        long afterWhoami = scenario.Clock.MonoMillis();
        actor.Wake();
        await scenario.WaitForFactHandledAsync(fact => fact is Fact.Tick tick && tick.At >= afterWhoami)
            .OrHang("the tick after the who-am-I check handled");
        Assert.Equal(1, scenario.RecoveryCount(RecoveryScenario.PrematchProducer));
        Assert.True(scenario.Producers.IsProducerDown(RecoveryScenario.PrematchProducer));

        // a successful read of another call, through the same last success, releases the request
        await scenario.Reader.GetAsync<sportsEndpoint>(Pool.Catalog, SportsPath, TestContext.Current.CancellationToken);
        long readAt = scenario.LastSuccess.AtMono;
        Assert.True(readAt > refused, "the read succeeded after the refusal");

        RecordedRequest second = await scenario
            .WaitForRecoveryAsync(RecoveryScenario.PrematchProducer, 2)
            .OrHang("the recovery request after the successful read");
        long secondId = RecoveryScenario.RequestId(second);
        long sent = Volatile.Read(ref requestAt);
        Assert.True(sent >= backoffAt, $"the request went out at {sent}, before the backoff {backoffAt}");
        Assert.True(sent >= readAt, $"the request went out at {sent}, before the read at {readAt}");
        Fact.Tick tick = Assert.Single(
            scenario.Facts.Items.OfType<Fact.Tick>().Where(each => each.At >= readAt).Take(1));
        Assert.True(tick.At >= backoffAt, $"the tick was at {tick.At}, before the backoff {backoffAt}");
        Assert.True(sent >= tick.At, $"the request went out at {sent}, before the tick at {tick.At}");

        await scenario.PublishSnapshotCompleteAsync(RecoveryScenario.PrematchProducer, secondId);
        await scenario.WaitForStatusAsync(RecoveryScenario.PrematchProducer, down: false)
            .OrHang("the prematch producer up");
        Assert.False(scenario.Producers.IsProducerDown(RecoveryScenario.PrematchProducer));
        Assert.Equal(2, scenario.RecoveryCount(RecoveryScenario.PrematchProducer));
    }

    [Fact]
    public async Task WithOneConnectionAllowedACutRecoversOncePerProducerAfterARefusal()
    {
        await using RecoveryScenario scenario = await StartFeedAsync();
        long firstPrematch = await BringUpAsync(scenario, RecoveryScenario.PrematchProducer);
        long firstLive = await BringUpAsync(scenario, RecoveryScenario.LiveProducer);
        await Broker.SetLimitAsync("max-connections", 1).OrHang("the connection limit");
        try
        {
            Broker.CutClientsOnly();
            await scenario.Connection
                .WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal))
                .OrHang("the connection down");
            await scenario.WaitForStatusAsync(RecoveryScenario.PrematchProducer, down: true)
                .OrHang("the prematch producer down");
            await scenario.WaitForStatusAsync(RecoveryScenario.LiveProducer, down: true)
                .OrHang("the live producer down");
            await WaitUntilAsync(
                () => scenario.Connection.Reasons.Any(reason =>
                    reason.Contains("limit", StringComparison.Ordinal)),
                "a refusal for the connection limit");

            await Broker.CloseConnectionsAsync().OrHang("freeing the connection slot");
            await scenario.Connection.WhenCountAsync("up", 2).OrHang("the connection up again");

            RecordedRequest prematch = await scenario
                .WaitForRecoveryAsync(RecoveryScenario.PrematchProducer, 2)
                .OrHang("the prematch producer's recovery after the reconnect");
            RecordedRequest live = await scenario
                .WaitForRecoveryAsync(RecoveryScenario.LiveProducer, 2)
                .OrHang("the live producer's recovery after the reconnect");
            long prematchId = RecoveryScenario.RequestId(prematch);
            long liveId = RecoveryScenario.RequestId(live);
            Assert.NotEqual(firstPrematch, prematchId);
            Assert.NotEqual(firstLive, liveId);
            Assert.Equal(2, scenario.RecoveryCount(RecoveryScenario.PrematchProducer));
            Assert.Equal(2, scenario.RecoveryCount(RecoveryScenario.LiveProducer));

            // the management API publishes over a connection of its own, which the limit would refuse
            await Broker.SetLimitAsync("max-connections", -1).OrHang("removing the connection limit");
            await scenario.PublishSnapshotCompleteAsync(RecoveryScenario.PrematchProducer, prematchId);
            await scenario.WaitForStatusAsync(RecoveryScenario.PrematchProducer, down: false, count: 2)
                .OrHang("the prematch producer up again");
            await scenario.PublishSnapshotCompleteAsync(RecoveryScenario.LiveProducer, liveId);
            await scenario.WaitForStatusAsync(RecoveryScenario.LiveProducer, down: false, count: 2)
                .OrHang("the live producer up again");
            Assert.False(scenario.Producers.IsProducerDown(RecoveryScenario.PrematchProducer));
            Assert.False(scenario.Producers.IsProducerDown(RecoveryScenario.LiveProducer));
            Assert.Equal(2, scenario.RecoveryCount(RecoveryScenario.PrematchProducer));
            Assert.Equal(2, scenario.RecoveryCount(RecoveryScenario.LiveProducer));
        }
        finally
        {
            await Broker.SetLimitAsync("max-connections", -1).OrHang("removing the connection limit");
        }
    }

    [Fact]
    public async Task WithoutRecoveryMessagesFlowAndNoRequestGoesOutAlsoAfterACutConnection()
    {
        await using RecoveryScenario scenario = await StartFeedAsync(recovery: false);
        Assert.Null(scenario.Open.Actor);
        Assert.Null(scenario.Open.Alives);

        await scenario.PublishAliveAsync(RecoveryScenario.PrematchProducer);
        await scenario.PublishLiveOddsChangeAsync(RecoveryScenario.PrematchProducer, "od:match:1");
        await scenario.WaitForMessageAsync(1, "od:match:1").OrHang("the first odds change delivered");
        AssertNoRecoveryRequest(scenario);

        await Broker.CutConnectionsAsync().OrHang("the connection cut");
        await scenario.Connection
            .WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal))
            .OrHang("the connection down");
        await scenario.Connection.WhenCountAsync("up", 2).OrHang("the connection up again");
        await WaitForSessionQueueAsync();

        await scenario.PublishAliveAsync(RecoveryScenario.PrematchProducer);
        await scenario.PublishLiveOddsChangeAsync(RecoveryScenario.PrematchProducer, "od:match:2");
        await scenario.WaitForMessageAsync(1, "od:match:2").OrHang("the odds change after the cut delivered");
        AssertNoRecoveryRequest(scenario);
    }

    /// <summary>Waits until the broker lists a queue bound with every key of the all-messages session.</summary>
    private async Task WaitForSessionQueueAsync()
    {
        IReadOnlyList<string> expected = RoutingKeys.ForSession(MessageInterest.AllMessages, null);
        long started = Clock.GetTimestamp();
        while (true)
        {
            IReadOnlyDictionary<string, IReadOnlyList<string>> bindings = await Broker
                .ClientBindingsAsync()
                .OrHang("the queue bindings");
            if (bindings.Values.Any(keys => expected.All(key => keys.Contains(key, StringComparer.Ordinal))))
            {
                return;
            }

            Assert.True(
                Clock.GetElapsedTime(started) < TimeSpan.FromSeconds(30),
                "the session's queue is bound again");
            await Task.Delay(TimeSpan.FromMilliseconds(50), Clock, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Brings one producer up by its first recovery and gives the request id.</summary>
    private static async Task<long> BringUpAsync(RecoveryScenario scenario, long producerId)
    {
        await scenario.PublishAliveAsync(producerId);
        RecordedRequest request = await scenario
            .WaitForRecoveryAsync(producerId, 1)
            .OrHang($"the first recovery of producer {producerId}");
        long requestId = RecoveryScenario.RequestId(request);
        await scenario.PublishSnapshotCompleteAsync(producerId, requestId);
        await scenario.WaitForStatusAsync(producerId, down: false)
            .OrHang($"producer {producerId} up");
        return requestId;
    }

    private static int IndexOf(IReadOnlyList<Fact> facts, int start, Func<Fact, bool> match)
    {
        for (int i = start; i < facts.Count; i++)
        {
            if (match(facts[i]))
            {
                return i;
            }
        }

        return -1;
    }

    private void AssertNoRecoveryRequest(RecoveryScenario scenario)
    {
        Assert.Equal(0, scenario.RecoveryCount(RecoveryScenario.PrematchProducer));
        Assert.Equal(0, scenario.RecoveryCount(RecoveryScenario.LiveProducer));
        Assert.DoesNotContain(Rest.Requests(), request => string.Equals(request.Method, "POST", StringComparison.Ordinal));
    }

    private static string Unauthorized() =>
        "<response response_code=\"UNAUTHORIZED\"><action>recovery</action>"
        + "<message>the access token was refused</message></response>";
}
