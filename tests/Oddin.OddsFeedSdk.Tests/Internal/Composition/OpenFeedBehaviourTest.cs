using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Composition;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Amqp;
using Oddin.OddsFeedSdk.Tests.Internal.Logging;
using Xunit;
using SessionRules = Oddin.OddsFeedSdk.Internal.Session.Sessions;

namespace Oddin.OddsFeedSdk.Tests.Internal.Composition;

/// <summary>
/// The composition's own behaviour over the fake broker: the order of the actor's facts, a start that
/// fails, a close that a handler blocks or calls itself, and the feed without recovery.
/// </summary>
public class OpenFeedBehaviourTest
{
    [Fact]
    public async Task TheActorsFactsArriveInOrderWithStartFirst()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed();
        RecoveryActor actor = open.Actor!;
        var facts = new List<string>();
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Tick)
            {
                return;
            }

            lock (facts)
            {
                facts.Add(Describe(fact));
            }

            if (fact is Fact.Connection { Up: true })
            {
                opened.TrySetResult();
            }
        };

        await open.StartAsync(CancellationToken.None).OrHang("the start");
        await opened.Task.OrHang("the connection up handled");

        lock (facts)
        {
            Assert.Equal(["opened 1", "start", "reopened 1", "connection up"], facts);
        }

        Assert.True(await open.CloseAsync().OrHang("the close"));
    }

    [Fact]
    public async Task TheProducersNoSessionAsksForAreDisabledBeforeTheActorExists()
    {
        await using var world = new CompositionWorld();
        SessionRules.PlanResult plan = world.Plan(MessageInterest.LiveMessagesOnly);
        Assert.Equal(1L, Assert.Single(plan.DisabledProducers));

        OpenFeed open = world.BuildFeed(plan);

        Assert.False(world.Producers.IsProducerEnabled(1));
        Assert.True(world.Producers.IsProducerEnabled(2));
        Assert.Equal(1, world.Producers.EnableEpoch(1));
        // only the session's opening was posted: the disable came before the actor listened
        Assert.Equal(1, open.Actor!.Queued());
        Assert.True(await open.CloseAsync().OrHang("the close"));
    }

    [Fact]
    public async Task WithoutTlsTheBuildLogsOneWarningThatTheAccessTokenTravelsUnencrypted()
    {
        await using var world = new CompositionWorld(useSsl: false);
        OpenFeed open = world.BuildFeed();

        ClientLine line = await world.Client.NextAsync("the warning");
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains("access token travels unencrypted", line.Text, StringComparison.Ordinal);
        Assert.True(await open.CloseAsync().OrHang("the close"));
    }

    [Fact]
    public async Task WithTlsTheBuildLogsNoWarning()
    {
        await using var world = new CompositionWorld(useSsl: true);
        OpenFeed open = world.BuildFeed();

        Assert.Equal(0, world.Client.LogCalls);
        Assert.True(await open.CloseAsync().OrHang("the close"));
    }

    [Fact]
    public async Task AnOpenThatFailsAtTheConnectLeavesNothingRunning()
    {
        await using var world = new CompositionWorld();
        world.Broker.Script(FakeBroker.ConnectStep, StepScript.Fail());
        OpenFeed open = world.BuildFeed();

        CommunicationException thrown = await Assert.ThrowsAsync<CommunicationException>(
            () => open.StartAsync(CancellationToken.None).OrHang("the start"));
        Assert.StartsWith("Failed to open the feed: the broker", thrown.Message, StringComparison.Ordinal);
        CompositionWorld.AssertNothingRuns(world, open);
        Assert.True(open.Transport.IsClosed);
        Assert.False(open.Stop());
        Assert.True(await open.CloseAsync().OrHang("the close"));
    }

    [Fact]
    public async Task AnOpenThatFailsAtTheSecondSessionsChannelLeavesNothingRunning()
    {
        await using var world = new CompositionWorld();
        world.Broker.Script(
            FakeBroker.OpenChannelStep,
            StepScript.Pass,
            StepScript.Pass,
            StepScript.Fail());
        OpenFeed open = world.BuildFeed(
            world.Plan(MessageInterest.LiveMessagesOnly, MessageInterest.PrematchMessagesOnly));

        await Assert.ThrowsAsync<CommunicationException>(
            () => open.StartAsync(CancellationToken.None).OrHang("the start"));
        Assert.Equal(3, world.Broker.StepCount(FakeBroker.OpenChannelStep));
        CompositionWorld.AssertNothingRuns(world, open);
        Assert.True(open.Transport.IsClosed);
    }

    [Fact]
    public async Task AnOpenThatIsCancelledLeavesNothingRunning()
    {
        await using var world = new CompositionWorld();
        world.Broker.Script(FakeBroker.ConnectStep, StepScript.Hold());
        OpenFeed open = world.BuildFeed();
        using var cancellation = new CancellationTokenSource();
        Task starting = open.StartAsync(cancellation.Token);
        await world.Broker.WhenStepCountAsync(FakeBroker.ConnectStep, 1).OrHang("the connect under way");

        await cancellation.CancelAsync();

        OperationCanceledException thrown = await Assert.ThrowsAsync<OperationCanceledException>(
            () => starting.OrHang("the start"));
        Assert.Equal(cancellation.Token, thrown.CancellationToken);
        CompositionWorld.AssertNothingRuns(world, open);
        Assert.True(open.Transport.IsClosed);
    }

    [Fact]
    public async Task AnOpenThatFailsAtTheStartOfASessionDispatcherLeavesNothingRunning()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed(
            world.Plan(MessageInterest.LiveMessagesOnly, MessageInterest.PrematchMessagesOnly));
        open.StartDispatcher = dispatcher =>
        {
            if (dispatcher.Id == 2)
            {
                throw new InvalidOperationException("no thread for the session");
            }

            dispatcher.Start();
        };

        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => open.StartAsync(CancellationToken.None).OrHang("the start"));
        Assert.Equal("no thread for the session", thrown.Message);
        Assert.True(open.Sessions[0].Ended.IsCompleted);
        Assert.False(open.Sessions[1].Started);
        CompositionWorld.AssertNothingRuns(world, open);
        Assert.True(open.Transport.IsClosed);
    }

    [Fact]
    public async Task AnOpenThatFailsToStartTheActorLeavesNothingRunning()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed();
        RecoveryActor actor = open.Actor!;
        actor.BeforeThreadStart = () => throw new InvalidOperationException("no thread for the actor");

        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => open.StartAsync(CancellationToken.None).OrHang("the start"));
        Assert.Equal("no thread for the actor", thrown.Message);
        Assert.False(actor.Running());
        Assert.True(open.Alives!.Ended.IsCompleted);
        Assert.False(open.Alives.Thread.IsAlive);
        CompositionWorld.AssertNothingRuns(world, open);
        Assert.True(open.Transport.IsClosed);
        Assert.True(await open.CloseAsync().OrHang("the close"));
    }

    [Fact]
    public async Task AHandlerThatBlocksPastTheDeadlineIsClosedOverAndTheCloseReturnsFalse()
    {
        await using var world = new CompositionWorld(shutdownTimeoutSeconds: 2);
        OpenFeed open = world.BuildFeed();
        RecoveryActor actor = open.Actor!;
        SessionDispatcher dispatcher = open.Sessions[0];
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        world.Listener.OnOdds = _ =>
        {
            entered.TrySetResult();
            release.Wait(TestContext.Current.CancellationToken);
        };
        await open.StartAsync(CancellationToken.None).OrHang("the start");
        world.Deliver(world.SessionChannel(), world.StampedOddsChange());
        await entered.Task.OrHang("the handler entered");
        int offers = 0;
        long closedAt = 0;
        actor.BeforeEssentialOffer = () =>
        {
            if (Interlocked.Increment(ref offers) == 2)
            {
                Volatile.Write(ref closedAt, world.Clock.MonoMillis());
            }
        };

        // stop first and let the alives end, so the session's wait is what the close waits on next
        Assert.True(open.Stop());
        await open.Alives!.Ended.OrHang("the alives ended");
        long startedAt = world.Clock.MonoMillis();
        Task<bool> closing = open.CloseAsync();
        world.Time.Advance(TimeSpan.FromSeconds(2));
        try
        {
            bool stopped = await closing.OrHang("the close");

            Assert.False(stopped);
            // the closing told by the stop, then the session's closure after its wait ran out
            Assert.Equal(2, Volatile.Read(ref offers));
            Assert.True(
                Volatile.Read(ref closedAt) >= startedAt + 2_000,
                "the session closed before its dispatcher's wait ran out");
            Assert.False(actor.Running());
            Assert.Equal(0, world.Broker.OpenConnections);
            Assert.Equal(0, world.Broker.OpenChannels);
            Assert.False(dispatcher.Ended.IsCompleted);
        }
        finally
        {
            release.Set();
        }

        await dispatcher.Ended.OrHang("the session dispatcher ended");
    }

    [Fact]
    public async Task ACloseFromAHandlerDoesNotWaitForItsOwnThread()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed();
        RecoveryActor actor = open.Actor!;
        var closedTold = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Closed closed)
            {
                closedTold.TrySetResult(closed.Session);
            }
        };
        var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Listener.OnOdds = _ =>
        {
#pragma warning disable VSTHRD002 // The handler closes the feed from its own thread, which must not wait for itself.
            bool stopped = open.CloseAsync().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
            finished.TrySetResult(stopped);
        };
        await open.StartAsync(CancellationToken.None).OrHang("the start");
        world.Deliver(world.SessionChannel(), world.StampedOddsChange());

        Assert.True(await finished.Task.OrHang("the close from the handler"));
        Assert.Equal(1, await closedTold.Task.OrHang("the session closed to the actor"));
        Assert.False(actor.Running());
        Assert.Equal(0, world.Broker.OpenConnections);
        await open.Sessions[0].Ended.OrHang("the session dispatcher ended");
    }

    [Fact]
    public async Task TwoClosesAtOnceGetTheSameTask()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed();
        await open.StartAsync(CancellationToken.None).OrHang("the start");

        Task<bool>? first = null;
        Task<bool>? second = null;
        using var go = new ManualResetEventSlim(false);
        Task one = Task.Run(
            () =>
            {
                go.Wait(TestContext.Current.CancellationToken);
                first = open.CloseAsync();
            },
            TestContext.Current.CancellationToken);
        Task two = Task.Run(
            () =>
            {
                go.Wait(TestContext.Current.CancellationToken);
                second = open.CloseAsync();
            },
            TestContext.Current.CancellationToken);
        go.Set();
        await Task.WhenAll(one, two).OrHang("both callers");

        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.True(await first.OrHang("the close"));
        Assert.Same(first, open.CloseAsync());
        Assert.Equal(0, world.Broker.OpenConnections);
    }

    [Fact]
    public async Task ACloseEndsAtTheDeadlineWhenTheBrokerNeverAnswersTheClose()
    {
        await using var world = new CompositionWorld(shutdownTimeoutSeconds: 2);
        OpenFeed open = world.BuildFeed(recovery: false);
        await open.StartAsync(CancellationToken.None).OrHang("the start");
        world.Broker.Script(FakeBroker.CloseConnectionStep, StepScript.Never());
        // the threads end first, so the only wait as long as the timeout is the connection's
        open.Stop();
        await open.Sessions[0].Ended.OrHang("the session dispatcher ended");

        Task<bool> closing = open.CloseAsync();
        await world.Broker.WhenStepCountAsync(FakeBroker.CloseConnectionStep, 1).OrHang("the held connection close");
        await world.Time.WhenTimerDueAsync(TimeSpan.FromSeconds(2)).OrHang("the timer of the connection's close");
        Assert.False(closing.IsCompleted);

        world.Time.Advance(TimeSpan.FromSeconds(2));

        Assert.False(await closing.OrHang("the close at the deadline", TimeSpan.FromSeconds(2)));
        Assert.Contains(world.Broker.Steps, step => step.Name == FakeBroker.CutStep);
        Assert.Equal(0, world.Broker.OpenConnections);
        world.Broker.Release(FakeBroker.CloseConnectionStep);
        await open.Transport.LoopTask!.OrHang("the loop");
    }

    [Fact]
    public async Task TheConnectionStillGetsTwoHundredMillisecondsWhenTheDeadlineIsUsedUp()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed(recovery: false);
        await open.StartAsync(CancellationToken.None).OrHang("the start");
        world.Broker.Script(FakeBroker.CloseConnectionStep, StepScript.Never());
        open.Stop();
        await open.Sessions[0].Ended.OrHang("the session dispatcher ended");

        Task<bool> closing = open.AwaitStopAsync(
            Deadline.After(world.Clock, TimeSpan.Zero),
            Thread.CurrentThread);
        await world.Broker.WhenStepCountAsync(FakeBroker.CloseConnectionStep, 1).OrHang("the held connection close");
        await world.Time.WhenTimerDueAsync(TimeSpan.FromMilliseconds(200)).OrHang("the timer of the connection's close");
        Assert.False(closing.IsCompleted);
        Assert.DoesNotContain(world.Broker.Steps, step => step.Name == FakeBroker.CutStep);

        world.Time.Advance(TimeSpan.FromMilliseconds(199));
        Assert.False(closing.IsCompleted);
        Assert.DoesNotContain(world.Broker.Steps, step => step.Name == FakeBroker.CutStep);

        world.Time.Advance(TimeSpan.FromMilliseconds(1));

        Assert.False(await closing.OrHang("the close after the floor", TimeSpan.FromSeconds(2)));
        Assert.Contains(world.Broker.Steps, step => step.Name == FakeBroker.CutStep);
        Assert.Equal(0, world.Broker.OpenConnections);
        world.Broker.Release(FakeBroker.CloseConnectionStep);
        await open.Transport.LoopTask!.OrHang("the loop");
    }

    [Fact]
    public async Task ACloseWithAnAnsweringBrokerClosesInOrderAndReturnsTrue()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed();
        RecoveryActor actor = open.Actor!;
        var facts = new List<string>();
        actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Closing)
            {
                lock (facts)
                    facts.Add("closing");
            }
            else if (fact is Fact.Closed closed)
            {
                lock (facts)
                    facts.Add("closed " + closed.Session);
            }
        };
        await open.StartAsync(CancellationToken.None).OrHang("the start");

        Assert.True(await open.CloseAsync().OrHang("the close"));

        int closingAt = facts.IndexOf("closing");
        int closedAt = facts.IndexOf("closed 1");
        Assert.True(closingAt >= 0, "the actor was told the feed is closing");
        Assert.True(closedAt > closingAt, "the session is closed to the actor after the closing");
        Assert.Equal(1, facts.Count(fact => fact == "closed 1"));
        Assert.Equal(1, world.Broker.StepCount(FakeBroker.CloseConnectionStep));
        Assert.Equal(0, world.Broker.StepCount(FakeBroker.CutStep));
        Assert.Equal(FakeBroker.CloseConnectionStep, world.Broker.Steps[^1].Name);
        Assert.Equal(0, world.Broker.OpenConnections);
        Assert.Equal(0, world.Broker.OpenChannels);
    }

    [Fact]
    public async Task ACloseDuringTheOpenFailsTheStartAndLeavesNothingRunning()
    {
        await using var world = new CompositionWorld();
        world.Broker.Script(FakeBroker.ConnectStep, StepScript.Hold());
        OpenFeed open = world.BuildFeed();
        Task starting = open.StartAsync(CancellationToken.None);
        await world.Broker.WhenStepCountAsync(FakeBroker.ConnectStep, 1).OrHang("the connect under way");

        Task<bool> closing = open.CloseAsync();

        CommunicationException thrown = await Assert.ThrowsAsync<CommunicationException>(
            () => starting.OrHang("the start"));
        Assert.Equal("Failed to open the feed: the feed was closed as it opened", thrown.Message);
        Assert.True(await closing.OrHang("the close"));
        CompositionWorld.AssertNothingRuns(world, open);
    }

    [Fact]
    public async Task StopCancelsAnOpenUnderWay()
    {
        await using var world = new CompositionWorld();
        world.Broker.Script(FakeBroker.ConnectStep, StepScript.Hold());
        OpenFeed open = world.BuildFeed();
        Task starting = open.StartAsync(CancellationToken.None);
        await world.Broker.WhenStepCountAsync(FakeBroker.ConnectStep, 1).OrHang("the connect under way");

        Assert.True(open.Stop());

        CommunicationException thrown = await Assert.ThrowsAsync<CommunicationException>(
            () => starting.OrHang("the start cancelled by the stop"));
        Assert.Equal("Failed to open the feed: the feed was closed as it opened", thrown.Message);
        Assert.True(await open.AwaitStopAsync(
            Deadline.After(world.Clock, TimeSpan.FromSeconds(5)),
            Thread.CurrentThread).OrHang("the close"));
    }

    [Fact]
    public async Task AStepThatThrowsDoesNotStopTheNextOne()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed();
        RecoveryActor actor = open.Actor!;
        await open.StartAsync(CancellationToken.None).OrHang("the start");
        open.Stop();
        actor.BeforeEssentialOffer = () => throw new InvalidOperationException("the closure's post failed");

        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(
            () => open.AwaitStopAsync(Deadline.After(world.Clock, TimeSpan.FromSeconds(5)), Thread.CurrentThread)
                .OrHang("the close"));

        Assert.Equal("the closure's post failed", thrown.Message);
        Assert.False(actor.Running());
        Assert.True(open.Transport.IsClosed);
        Assert.Equal(0, world.Broker.OpenConnections);
        Assert.Equal(0, world.Broker.OpenChannels);
        ClientLine line = await world.Client.NextAsync("the failed step logged");
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains("the rest of the close goes on", line.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WithoutRecoveryNoActorOrAliveDispatcherExistsAndTheAliveQueueIsNeverEmptied()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed(recovery: false);

        Assert.Null(open.Actor);
        Assert.Null(open.Alives);
        Assert.Empty(open.Facts);
        Assert.Single(open.ToldOfTheConnection);
        Assert.Same(world.EventsDispatcher, open.ToldOfTheConnection[0]);
        Assert.Empty(open.ToldOfTheRecovery);

        await open.StartAsync(CancellationToken.None).OrHang("the start");
        world.DeliverAlives(1001, world.Now());
        Assert.Equal(1000, open.Transport.AliveQueue.Size);
        Assert.Equal(1, open.Transport.AliveQueue.Overflowed);

        var heard = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Listener.OnOdds = _ => heard.TrySetResult();
        world.Deliver(world.SessionChannel(), world.StampedOddsChange());
        await heard.Task.OrHang("the session's callback");

        Assert.True(await open.CloseAsync().OrHang("the close"));
        Assert.Equal(0, world.Requests.Count);
        Assert.Equal(0, world.Requests.CheckCount);
        Assert.Equal(0, world.Broker.OpenConnections);
    }

    [Fact]
    public async Task ASecondStartThrows()
    {
        await using var world = new CompositionWorld();
        world.Broker.Script(FakeBroker.ConnectStep, StepScript.Hold());
        OpenFeed open = world.BuildFeed();
        Task starting = open.StartAsync(CancellationToken.None);
        await world.Broker.WhenStepCountAsync(FakeBroker.ConnectStep, 1).OrHang("the connect under way");

        InvalidOperationException duringOpen = await Assert.ThrowsAsync<InvalidOperationException>(
            () => open.StartAsync(CancellationToken.None));
        Assert.Equal("the feed opens once", duringOpen.Message);

        world.Broker.Release(FakeBroker.ConnectStep);
        await starting.OrHang("the start");
        InvalidOperationException afterOpen = await Assert.ThrowsAsync<InvalidOperationException>(
            () => open.StartAsync(CancellationToken.None));
        Assert.Equal("the feed opens once", afterOpen.Message);
        Assert.True(await open.CloseAsync().OrHang("the close"));
    }

    [Fact]
    public async Task TheConnectionDownReachesTheActor()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed();
        RecoveryActor actor = open.Actor!;
        var down = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Connection { Up: false })
            {
                down.TrySetResult();
            }
        };
        await open.StartAsync(CancellationToken.None).OrHang("the start");

        world.Broker.Connections[0].LoseConnection();

        await down.Task.OrHang("the connection down handled by the actor");
        Assert.True(await open.CloseAsync().OrHang("the close"));
    }

    [Fact]
    public async Task AnAliveCountsInTheEnableEpochItWasDeliveredIn()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed();
        await open.StartAsync(CancellationToken.None).OrHang("the start");
        world.Producers.SetProducerState(2, false);
        world.Producers.SetProducerState(2, true);

        world.DeliverAlives(1, world.Now(), producer: 2);

        Oddin.OddsFeedSdk.Tests.Internal.Recovery.RecordedRequest request =
            await world.Requests.NextForAsync(2).OrHang("the recovery of the producer");
        Assert.Equal(2, request.ProducerId);
        Assert.True(await open.CloseAsync().OrHang("the close"));
    }

    [Fact]
    public async Task TheSessionTellsTheActorOfAnAliveFromItsOwnChannel()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed();
        RecoveryActor actor = open.Actor!;
        var alive = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        actor.BeforeHandle = fact =>
        {
            if (fact is Fact.SessionAlive sessionAlive)
            {
                alive.TrySetResult(sessionAlive.ProducerId);
            }
        };
        await open.StartAsync(CancellationToken.None).OrHang("the start");

        string xml = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"<alive product=\"2\" timestamp=\"{world.Now()}\" subscribed=\"1\"/>");
        world.Deliver(world.SessionChannel(), xml);

        Assert.Equal(2, await alive.Task.OrHang("the session's alive handled by the actor"));
        Assert.True(await open.CloseAsync().OrHang("the close"));
    }

    [Fact]
    public async Task TheFeedsCloseSignalStopsASessionDispatcherFromTakingDeliveries()
    {
        await using var world = new CompositionWorld();
        bool closed = true;
        OpenFeed open = world.BuildFeed(feedClosed: () => closed);
        await open.StartAsync(CancellationToken.None).OrHang("the start");

        await open.Sessions[0].Ended.OrHang("the dispatcher ended at the feed's close signal");
        Assert.True(await open.CloseAsync().OrHang("the close"));
    }

    [Fact]
    public async Task AFailureOfTheClosingAfterAFailedStartDoesNotReplaceTheStartFailure()
    {
        await using var world = new CompositionWorld();
        world.Broker.Script(FakeBroker.ConnectStep, StepScript.Fail());
        OpenFeed open = world.BuildFeed();
        RecoveryActor actor = open.Actor!;
        int offers = 0;
        actor.BeforeEssentialOffer = () =>
        {
            // the first offer is the start's; the closing's own offers then fail
            if (Interlocked.Increment(ref offers) >= 3)
            {
                throw new InvalidOperationException("the closing failed");
            }
        };

        CommunicationException thrown = await Assert.ThrowsAsync<CommunicationException>(
            () => open.StartAsync(CancellationToken.None).OrHang("the start"));

        Assert.StartsWith("Failed to open the feed: the broker", thrown.Message, StringComparison.Ordinal);
        Assert.False(actor.Running());
        Assert.Equal(0, world.Broker.OpenConnections);
        ClientLine step = await world.Client.NextAsync("the failed step logged");
        Assert.Contains("the rest of the close goes on", step.Text, StringComparison.Ordinal);
        ClientLine closing = await world.Client.NextAsync("the failed closing logged");
        Assert.Contains("the start's failure is kept", closing.Text, StringComparison.Ordinal);
    }

    private static string Describe(Fact fact) => fact switch
    {
        Fact.Opened opened => "opened " + opened.Info.Id(),
        Fact.Start => "start",
        Fact.ChannelReopened reopened => "reopened " + reopened.Session,
        Fact.Connection { Up: true } => "connection up",
        Fact.Connection => "connection down",
        Fact.Closed closed => "closed " + closed.Session,
        Fact.Closing => "closing",
        _ => fact.GetType().Name,
    };
}
