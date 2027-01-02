using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>
/// The recovery joined to the transport, the dispatchers and the REST client, over a real broker and the
/// fake API: the first recovery after the start, the recoveries after a cut connection and a closed channel,
/// the snapshot complete of an abandoned request, and the message path while a recovery request is held.
/// </summary>
public class RecoveryOverTheTransportTest : ScenarioTest
{
    public RecoveryOverTheTransportTest(FakeBroker broker)
        : base(broker)
    {
    }

    [Fact]
    public async Task EveryProducerComesUpByARecoveryAfterTheStart()
    {
        await using RecoveryScenario scenario = await StartFeedAsync();
        await scenario.PublishAliveAsync(RecoveryScenario.PrematchProducer);
        await scenario.PublishAliveAsync(RecoveryScenario.LiveProducer);

        RecordedRequest prematch = await scenario
            .WaitForRecoveryAsync(RecoveryScenario.PrematchProducer, 1)
            .OrHang("the first recovery of the prematch producer");
        RecordedRequest live = await scenario
            .WaitForRecoveryAsync(RecoveryScenario.LiveProducer, 1)
            .OrHang("the first recovery of the live producer");
        long prematchId = RecoveryScenario.RequestId(prematch);
        long liveId = RecoveryScenario.RequestId(live);
        Assert.NotEqual(prematchId, liveId);

        long observed = Clock.GetUtcNow().ToUnixTimeMilliseconds();
        long start = scenario.StartWallMillis;
        long interval = (long)RecoveryScenario.InitialSnapshotInterval.TotalMilliseconds;
        Assert.InRange(RecoveryScenario.After(prematch)!.Value, start - interval, observed - interval);
        Assert.InRange(RecoveryScenario.After(live)!.Value, start - interval, observed - interval);

        // alives alone bring none up: another alive reaches the actor and both producers stay down
        await scenario.PublishAliveAsync(RecoveryScenario.PrematchProducer);
        await scenario.PublishAliveAsync(RecoveryScenario.LiveProducer);
        await scenario.WaitForAliveHandledAsync(RecoveryScenario.PrematchProducer, 2)
            .OrHang("the actor took the second alive of the prematch producer");
        await scenario.WaitForAliveHandledAsync(RecoveryScenario.LiveProducer, 2)
            .OrHang("the actor took the second alive of the live producer");
        Assert.True(scenario.Producers.IsProducerDown(RecoveryScenario.PrematchProducer));
        Assert.True(scenario.Producers.IsProducerDown(RecoveryScenario.LiveProducer));
        Assert.DoesNotContain(scenario.Status.Items, record => !record.Down);

        // only the snapshot complete of the request brings a producer up
        await scenario.PublishSnapshotCompleteAsync(RecoveryScenario.PrematchProducer, prematchId);
        await scenario.WaitForStatusAsync(RecoveryScenario.PrematchProducer, down: false)
            .OrHang("the prematch producer up");
        Assert.False(scenario.Producers.IsProducerDown(RecoveryScenario.PrematchProducer));
        Assert.True(scenario.Producers.IsProducerDown(RecoveryScenario.LiveProducer));
        Assert.DoesNotContain(scenario.Status.Items, record =>
            record.ProducerId == RecoveryScenario.LiveProducer && !record.Down);

        await scenario.PublishSnapshotCompleteAsync(RecoveryScenario.LiveProducer, liveId);
        await scenario.WaitForStatusAsync(RecoveryScenario.LiveProducer, down: false)
            .OrHang("the live producer up");
        Assert.False(scenario.Producers.IsProducerDown(RecoveryScenario.LiveProducer));

        Assert.Equal(1, scenario.RecoveryCount(RecoveryScenario.PrematchProducer));
        Assert.Equal(1, scenario.RecoveryCount(RecoveryScenario.LiveProducer));
    }

    [Fact]
    public async Task ACutConnectionRecoversFromTheCheckpointBeforeTheLoss()
    {
        await using RecoveryScenario scenario = await StartFeedAsync();
        long firstPrematch = await BringUpAsync(scenario, RecoveryScenario.PrematchProducer);
        long firstLive = await BringUpAsync(scenario, RecoveryScenario.LiveProducer);

        // clear of the first recovery's completion, so the message is taken in a later millisecond than it
        Clock.Advance(TimeSpan.FromSeconds(1));
        long prematchStamp = await scenario.PublishLiveOddsChangeAsync(
            RecoveryScenario.PrematchProducer,
            "od:match:1");
        long liveStamp = await scenario.PublishLiveOddsChangeAsync(RecoveryScenario.LiveProducer, "od:match:3");
        await scenario.WaitForMessageAsync(1, "od:match:1").OrHang("the prematch odds change delivered");
        await scenario.WaitForMessageAsync(1, "od:match:3").OrHang("the live odds change delivered");
        await scenario.WaitForProcessedAsync(RecoveryScenario.PrematchProducer, prematchStamp)
            .OrHang("the actor took the prematch message");
        await scenario.WaitForProcessedAsync(RecoveryScenario.LiveProducer, liveStamp)
            .OrHang("the actor took the live message");

        await Broker.CutConnectionsAsync().OrHang("the connection cut");
        await scenario.Connection
            .WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal))
            .OrHang("the connection down");
        await scenario.WaitForStatusAsync(RecoveryScenario.PrematchProducer, down: true)
            .OrHang("the prematch producer down");
        await scenario.WaitForStatusAsync(RecoveryScenario.LiveProducer, down: true)
            .OrHang("the live producer down");

        RecordedRequest prematch = await scenario
            .WaitForRecoveryAsync(RecoveryScenario.PrematchProducer, 2)
            .OrHang("the prematch producer's recovery after the cut");
        RecordedRequest live = await scenario
            .WaitForRecoveryAsync(RecoveryScenario.LiveProducer, 2)
            .OrHang("the live producer's recovery after the cut");
        long prematchId = RecoveryScenario.RequestId(prematch);
        long liveId = RecoveryScenario.RequestId(live);
        Assert.NotEqual(firstPrematch, prematchId);
        Assert.NotEqual(firstLive, liveId);
        Assert.Equal(prematchStamp, RecoveryScenario.After(prematch));
        Assert.Equal(liveStamp, RecoveryScenario.After(live));
        await scenario.Connection.WhenCountAsync("up", 2).OrHang("the second up");

        // the old request's snapshot complete, after the reconnect, brings nothing up
        int from = scenario.Facts.Count;
        await scenario.PublishSnapshotCompleteAsync(RecoveryScenario.PrematchProducer, firstPrematch);
        Fact.SnapshotComplete complete = await scenario
            .WaitForSnapshotCompleteHandledAsync(RecoveryScenario.PrematchProducer, firstPrematch, from)
            .OrHang("the old snapshot complete handled");
        Assert.Equal(1, complete.Session);
        Assert.Equal(scenario.NewestChannelReopenedEpoch(1), complete.QueueEpoch);
        Assert.True(scenario.Producers.IsProducerDown(RecoveryScenario.PrematchProducer));
        Assert.Equal(
            1,
            scenario.Status.Items.Count(record =>
                record.ProducerId == RecoveryScenario.PrematchProducer && !record.Down));
        Assert.True(scenario.Producers.IsProducerDown(RecoveryScenario.LiveProducer));

        await scenario.PublishSnapshotCompleteAsync(RecoveryScenario.PrematchProducer, prematchId);
        await scenario.WaitForStatusAsync(RecoveryScenario.PrematchProducer, down: false, count: 2)
            .OrHang("the prematch producer up again");
        await scenario.PublishSnapshotCompleteAsync(RecoveryScenario.LiveProducer, liveId);
        await scenario.WaitForStatusAsync(RecoveryScenario.LiveProducer, down: false, count: 2)
            .OrHang("the live producer up again");
        Assert.False(scenario.Producers.IsProducerDown(RecoveryScenario.PrematchProducer));
        Assert.False(scenario.Producers.IsProducerDown(RecoveryScenario.LiveProducer));
    }

    [Fact]
    public async Task AClosedChannelTakesDownOnlyTheProducersOfThatSession()
    {
        await using RecoveryScenario scenario = await StartFeedAsync(
            MessageInterest.PrematchMessagesOnly,
            MessageInterest.LiveMessagesOnly);
        long firstPrematch = await BringUpAsync(scenario, RecoveryScenario.PrematchProducer);
        await BringUpAsync(scenario, RecoveryScenario.LiveProducer);

        // clear of the first recovery's completion, so the message is taken in a later millisecond than it
        Clock.Advance(TimeSpan.FromSeconds(1));
        long prematchStamp = await scenario.PublishLiveOddsChangeAsync(
            RecoveryScenario.PrematchProducer,
            "od:match:1");
        long liveStamp = await scenario.PublishLiveOddsChangeAsync(RecoveryScenario.LiveProducer, "od:match:3");
        MessageRecord prematchMessage = await scenario
            .WaitForMessageAsync(1, "od:match:1")
            .OrHang("the prematch session's odds change");
        MessageRecord liveMessage = await scenario
            .WaitForMessageAsync(2, "od:match:3")
            .OrHang("the live session's odds change");
        Assert.Equal(1, prematchMessage.SessionId);
        Assert.Equal(2, liveMessage.SessionId);
        await scenario.WaitForProcessedAsync(RecoveryScenario.PrematchProducer, prematchStamp)
            .OrHang("the actor took the prematch message");
        await scenario.WaitForProcessedAsync(RecoveryScenario.LiveProducer, liveStamp)
            .OrHang("the actor took the live message");

        string queue = await scenario.SessionQueueAsync(0);
        await Broker.CloseChannelAsync(queue).OrHang("closing the prematch session's channel");
        await scenario.WaitForFactAsync(fact => fact is Fact.ChannelLost lost && lost.Session == 1)
            .OrHang("the channel loss handled");
        await scenario.WaitForStatusAsync(RecoveryScenario.PrematchProducer, down: true)
            .OrHang("the prematch producer down");
        Assert.True(scenario.Producers.IsProducerDown(RecoveryScenario.PrematchProducer));
        Assert.False(scenario.Producers.IsProducerDown(RecoveryScenario.LiveProducer));
        Assert.DoesNotContain(scenario.Status.Items, record =>
            record.ProducerId == RecoveryScenario.LiveProducer && record.Down);

        RecordedRequest prematch = await scenario
            .WaitForRecoveryAsync(RecoveryScenario.PrematchProducer, 2)
            .OrHang("the prematch producer's recovery after the reopened channel");
        long prematchId = RecoveryScenario.RequestId(prematch);
        Assert.NotEqual(firstPrematch, prematchId);
        Assert.Equal(prematchStamp, RecoveryScenario.After(prematch));
        Assert.Equal(1, scenario.RecoveryCount(RecoveryScenario.LiveProducer));

        // the old request's snapshot complete, on the reopened channel, brings nothing up
        int from = scenario.Facts.Count;
        await scenario.PublishSnapshotCompleteAsync(RecoveryScenario.PrematchProducer, firstPrematch);
        Fact.SnapshotComplete complete = await scenario
            .WaitForSnapshotCompleteHandledAsync(RecoveryScenario.PrematchProducer, firstPrematch, from)
            .OrHang("the old snapshot complete handled");
        Assert.Equal(1, complete.Session);
        Assert.Equal(scenario.NewestChannelReopenedEpoch(1), complete.QueueEpoch);
        Assert.True(scenario.Producers.IsProducerDown(RecoveryScenario.PrematchProducer));
        Assert.Equal(
            1,
            scenario.Status.Items.Count(record =>
                record.ProducerId == RecoveryScenario.PrematchProducer && !record.Down));

        await scenario.PublishSnapshotCompleteAsync(RecoveryScenario.PrematchProducer, prematchId);
        await scenario.WaitForStatusAsync(RecoveryScenario.PrematchProducer, down: false, count: 2)
            .OrHang("the prematch producer up again");
        Assert.False(scenario.Producers.IsProducerDown(RecoveryScenario.PrematchProducer));
        Assert.False(scenario.Producers.IsProducerDown(RecoveryScenario.LiveProducer));
        Assert.Equal(
            1,
            scenario.Status.Items.Count(record =>
                record.ProducerId == RecoveryScenario.LiveProducer && !record.Down));
        Assert.DoesNotContain(scenario.Status.Items, record =>
            record.ProducerId == RecoveryScenario.LiveProducer && record.Down);
    }

    [Fact]
    public async Task ACutWithARecoveryUnderWayIgnoresTheOldRequestsSnapshotComplete()
    {
        await using RecoveryScenario scenario = await StartFeedAsync();
        await scenario.PublishAliveAsync(RecoveryScenario.PrematchProducer);
        RecordedRequest old = await scenario
            .WaitForRecoveryAsync(RecoveryScenario.PrematchProducer, 1)
            .OrHang("the recovery under way");
        long oldId = RecoveryScenario.RequestId(old);

        await Broker.CutConnectionsAsync().OrHang("the connection cut");
        await scenario.Connection
            .WhenAsync(e => e.StartsWith("down:", StringComparison.Ordinal))
            .OrHang("the connection down");
        await scenario.Connection.WhenCountAsync("up", 2).OrHang("the second up");
        RecordedRequest fresh = await scenario
            .WaitForRecoveryAsync(RecoveryScenario.PrematchProducer, 2)
            .OrHang("the recovery after the reconnect");
        long freshId = RecoveryScenario.RequestId(fresh);
        Assert.NotEqual(oldId, freshId);

        int from = scenario.Facts.Count;
        await scenario.PublishSnapshotCompleteAsync(RecoveryScenario.PrematchProducer, oldId);
        Fact.SnapshotComplete complete = await scenario
            .WaitForSnapshotCompleteHandledAsync(RecoveryScenario.PrematchProducer, oldId, from)
            .OrHang("the old snapshot complete handled");
        Assert.Equal(1, complete.Session);
        Assert.Equal(scenario.NewestChannelReopenedEpoch(1), complete.QueueEpoch);
        Assert.True(scenario.Producers.IsProducerDown(RecoveryScenario.PrematchProducer));
        Assert.DoesNotContain(scenario.Status.Items, record =>
            record.ProducerId == RecoveryScenario.PrematchProducer && !record.Down);

        await scenario.PublishSnapshotCompleteAsync(RecoveryScenario.PrematchProducer, freshId);
        await scenario.WaitForStatusAsync(RecoveryScenario.PrematchProducer, down: false)
            .OrHang("the prematch producer up");
        Assert.False(scenario.Producers.IsProducerDown(RecoveryScenario.PrematchProducer));
    }

    [Fact]
    public async Task TheMessagePathDoesNotWaitForARecoveryRequest()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Rest.RespondWith(request =>
            string.Equals(request.Method, "POST", StringComparison.Ordinal)
            && string.Equals(request.Path, RecoveryScenario.PrematchRecoveryPath, StringComparison.Ordinal)
                ? new Reply(202, string.Empty).After(release.Task)
                : null);
        await using RecoveryScenario scenario = await StartFeedAsync(
            MessageInterest.PrematchMessagesOnly,
            MessageInterest.LiveMessagesOnly);
        try
        {
            await scenario.PublishAliveAsync(RecoveryScenario.PrematchProducer);
            await scenario.PublishAliveAsync(RecoveryScenario.LiveProducer);
            RecordedRequest held = await scenario
                .WaitForRecoveryAsync(RecoveryScenario.PrematchProducer, 1)
                .OrHang("the held recovery request");
            RecordedRequest live = await scenario
                .WaitForRecoveryAsync(RecoveryScenario.LiveProducer, 1)
                .OrHang("the live producer's recovery request");
            long heldId = RecoveryScenario.RequestId(held);
            long liveId = RecoveryScenario.RequestId(live);

            await scenario.WaitForFactAsync(fact =>
                    fact is Fact.Answered answered
                    && answered.ProducerId == RecoveryScenario.LiveProducer
                    && answered.RequestId == liveId)
                .OrHang("the live producer's request answered");
            await scenario.PublishSnapshotCompleteAsync(RecoveryScenario.LiveProducer, liveId);
            await scenario.WaitForStatusAsync(RecoveryScenario.LiveProducer, down: false)
                .OrHang("the live producer up");

            // while the prematch recovery request is held, messages of both sessions reach their handlers
            await scenario.PublishLiveOddsChangeAsync(RecoveryScenario.PrematchProducer, "od:match:1");
            await scenario.PublishLiveOddsChangeAsync(RecoveryScenario.LiveProducer, "od:match:3");
            MessageRecord prematchMessage = await scenario
                .WaitForMessageAsync(1, "od:match:1")
                .OrHang("the prematch session's odds change");
            MessageRecord liveMessage = await scenario
                .WaitForMessageAsync(2, "od:match:3")
                .OrHang("the live session's odds change");
            Assert.Equal(1, prematchMessage.SessionId);
            Assert.Equal(2, liveMessage.SessionId);
            Assert.True(scenario.Producers.IsProducerDown(RecoveryScenario.PrematchProducer));
            Assert.DoesNotContain(scenario.Status.Items, record =>
                record.ProducerId == RecoveryScenario.PrematchProducer && !record.Down);

            // and an alive reaches the actor while the request is held
            await scenario.PublishAliveAsync(RecoveryScenario.PrematchProducer);
            await scenario.WaitForAliveHandledAsync(RecoveryScenario.PrematchProducer, 2)
                .OrHang("the actor took the second alive of the prematch producer");
            Assert.True(scenario.Producers.IsProducerDown(RecoveryScenario.PrematchProducer));

            // the request is released: the API accepts it and its snapshot complete brings the producer up
            release.TrySetResult();
            await scenario.WaitForFactAsync(fact =>
                    fact is Fact.Answered answered
                    && answered.ProducerId == RecoveryScenario.PrematchProducer
                    && answered.RequestId == heldId)
                .OrHang("the held request answered");
            await scenario.PublishSnapshotCompleteAsync(RecoveryScenario.PrematchProducer, heldId);
            await scenario.WaitForStatusAsync(RecoveryScenario.PrematchProducer, down: false)
                .OrHang("the prematch producer up");
        }
        finally
        {
            release.TrySetResult();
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
}
