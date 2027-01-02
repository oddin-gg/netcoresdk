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
        var lostPosted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Action<Fact> afterPost = actor.AfterPostWrite;
        actor.AfterPostWrite = fact =>
        {
            afterPost(fact);
            if (fact is Fact.ChannelLost lost && lost.Session == 1)
            {
                lostPosted.TrySetResult();
            }
        };
        long lastStamp;
        long firstStamp;
        try
        {
            // clear of the first recovery's completion, so the message is taken in a later millisecond than it
            Clock.Advance(TimeSpan.FromSeconds(1));
            firstStamp = await scenario.PublishLiveOddsChangeAsync(RecoveryScenario.PrematchProducer, "od:match:1");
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
            // the loss comes after the last message's stamp, so the producer's clock has passed it
            Clock.Advance(TimeSpan.FromSeconds(1));
            string queue = await scenario.SessionQueueAsync(0);
            await Broker.CloseChannelAsync(queue).OrHang("closing the session's channel");

            // the loss is in the actor's queue while the actor is still held, so the lost queue and the full
            // samples queue are of the same moment
            await lostPosted.Task.OrHang("the channel loss posted to the actor");
        }
        finally
        {
            release.Set();
            actor.BeforeHandle = recorded;
            actor.AfterPostWrite = afterPost;
        }

        await scenario.WaitForStatusAsync(RecoveryScenario.PrematchProducer, down: true)
            .OrHang("the prematch producer down");
        RecordedRequest second = await scenario
            .WaitForRecoveryAsync(RecoveryScenario.PrematchProducer, 2)
            .OrHang("the recovery after the lost channel");
        long secondId = RecoveryScenario.RequestId(second);
        Assert.NotEqual(firstRequest, secondId);

        IReadOnlyList<Fact> facts = scenario.Facts.Items;
        Fact.ChannelLost loss = Assert.Single(facts.OfType<Fact.ChannelLost>(), lostFact => lostFact.Session == 1);
        int lost = IndexOf(facts, 0, fact => ReferenceEquals(fact, loss));
        Assert.True(lost >= 0, "the actor handled the lost channel");
        int reopened = IndexOf(
            facts,
            lost + 1,
            fact => fact is Fact.ChannelReopened reopenedFact && reopenedFact.Session == 1);
        Assert.True(reopened > lost, "the actor handled the reopened channel after the loss");
        Assert.DoesNotContain(
            facts.Skip(reopened + 1),
            fact => fact is Fact.ChannelReopened reopenedFact && reopenedFact.Session == 1);

        // The loss opens the lane's gap at the checkpoint the actor had when it handled the loss; samples of
        // the dead queue handled after it still move the checkpoint, but the gap keeps its start, so the
        // recovery asks again from there for what the lost queue held.
        long lastTaken = 0;
        for (int i = lost - 1; i >= 0; i--)
        {
            if (facts[i] is Fact.Processed processed
                && processed.Session == 1
                && processed.ProducerId == RecoveryScenario.PrematchProducer)
            {
                lastTaken = processed.GeneratedAt;
                break;
            }
        }

        Assert.Equal(firstStamp, lastTaken);
        Assert.True(lastStamp > lastTaken, "the dropped messages lie after the last message taken in");
        long? after = RecoveryScenario.After(second);
        Assert.NotNull(after);
        Assert.Equal(lastTaken, after);

        await scenario.PublishSnapshotCompleteAsync(RecoveryScenario.PrematchProducer, secondId);
        await scenario.WaitForStatusAsync(RecoveryScenario.PrematchProducer, down: false, count: 2)
            .OrHang("the prematch producer up again");
        Assert.False(scenario.Producers.IsProducerDown(RecoveryScenario.PrematchProducer));
    }

    [Fact]
    public async Task A401HoldsUntilALaterSuccessOfAnyCallReleasesIt()
    {
        int recoveryPosts = 0;
        long secondSentAt = 0;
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

                Volatile.Write(ref secondSentAt, scenario.Clock.MonoMillis());
                return new Reply(202, string.Empty);
            }

            return null;
        });
        RecoveryActor actor = scenario.Open.Actor!;
        Action<Fact> recorded = actor.BeforeHandle;
        var handled = new List<(Fact Fact, long Requested)>();
        long refusedAt = 0;
        actor.BeforeHandle = fact =>
        {
            recorded(fact);
            lock (handled)
            {
                handled.Add((fact, actor.Counters().Requested()));
            }

            if (fact is Fact.Answered { Outcome: RequestOutcome.CredentialsRejected rejected })
            {
                Volatile.Write(ref refusedAt, rejected.AtMono);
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

        // the success comes after the backoff has passed, while the actor is held at a message it took in
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        int held = 0;
        Action<Fact> observed = actor.BeforeHandle;
        actor.BeforeHandle = fact =>
        {
            observed(fact);
            if (fact is Fact.Processed processed
                && processed.ProducerId == RecoveryScenario.PrematchProducer
                && Interlocked.Exchange(ref held, 1) == 0)
            {
                entered.TrySetResult();
                release.Wait(TestContext.Current.CancellationToken);
            }
        };
        long successAt;
        try
        {
            await scenario.PublishLiveOddsChangeAsync(RecoveryScenario.PrematchProducer, "od:match:1");
            await entered.Task.OrHang("the actor held at the message");
            Clock.Advance(TimeSpan.FromSeconds(1));
            await scenario.Reader.GetAsync<sportsEndpoint>(
                Pool.Catalog, SportsPath, TestContext.Current.CancellationToken);
            successAt = scenario.LastSuccess.AtMono;
            Assert.True(successAt > refused, "the read succeeded after the refusal");
            Assert.True(successAt >= backoffAt, $"the success at {successAt} came before the backoff end {backoffAt}");
        }
        finally
        {
            release.Set();
            actor.BeforeHandle = observed;
        }

        RecordedRequest second = await scenario
            .WaitForRecoveryAsync(RecoveryScenario.PrematchProducer, 2)
            .OrHang("the recovery request after the successful read");
        long secondId = RecoveryScenario.RequestId(second);
        await actor.Barrier().OrHang("the tick that issued the request handled");

        List<(Fact Fact, long Requested)> snapshot;
        lock (handled)
        {
            snapshot = [.. handled];
        }

        actor.BeforeHandle = recorded;
        long finalRequested = actor.Counters().Requested();
        Assert.Equal(2, finalRequested);
        var ticks = new List<(long At, long Issued)>();
        long issuedOutsideTicks = 0;
        for (int i = 0; i < snapshot.Count; i++)
        {
            // the counter seen at the next fact says what the actor did while handling this one
            long next = i + 1 < snapshot.Count ? snapshot[i + 1].Requested : finalRequested;
            long issued = next - snapshot[i].Requested;
            if (snapshot[i].Fact is Fact.Tick tick)
            {
                ticks.Add((tick.At, issued));
            }
            else if (issued > 0 && snapshot[i].Fact is not Fact.Alives)
            {
                issuedOutsideTicks += issued;
            }
        }

        Assert.Equal(0, issuedOutsideTicks);
        Assert.NotEmpty(ticks);
        Assert.All(ticks.Where(tick => tick.At < successAt), tick => Assert.Equal(0, tick.Issued));
        List<(long At, long Issued)> afterSuccess = ticks.Where(tick => tick.At >= successAt).ToList();
        Assert.NotEmpty(afterSuccess);
        (long firstAt, long firstIssued) = afterSuccess[0];
        Assert.Equal(1, firstIssued);
        Assert.Equal(1, ticks.Count(tick => tick.Issued > 0));
        Assert.True(Volatile.Read(ref secondSentAt) >= firstAt, "the request went out before its tick");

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

            // the steps above take longer than the SDK's default inactivity on a busy computer
            Clock.Advance(TimeSpan.FromSeconds(SdkDefaults.MaxInactivitySeconds + 1));
            long late = scenario.Clock.MonoMillis();
            scenario.Open.Actor!.Wake();
            await scenario.WaitForFactHandledAsync(fact => fact is Fact.Tick tick && tick.At >= late)
                .OrHang("the tick that looks for silent producers handled");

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
