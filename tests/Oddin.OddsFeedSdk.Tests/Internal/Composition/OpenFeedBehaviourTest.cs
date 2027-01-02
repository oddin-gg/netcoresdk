using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Composition;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Logging;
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
    public async Task TheActorsFactsArriveInOrderWithTheSessionsOpeningBeforeTheStart()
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
    public async Task WithoutTlsAFeedThatIsBuiltStartedAndClosedLogsNoWarning()
    {
        await using var world = new CompositionWorld(useSsl: false);
        OpenFeed open = world.BuildFeed();
        await open.StartAsync(CancellationToken.None).OrHang("the start");
        Assert.True(await open.CloseAsync().OrHang("the close"));
        // the log thread delivers every queued line before the close returns
        await world.LoggerFactory.CloseAsync(TimeSpan.FromSeconds(5));

        Assert.DoesNotContain(world.Client.History, line => line.Level >= LogLevel.Warning);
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
        Assert.All(open.Sessions, dispatcher => Assert.False(dispatcher.Started));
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
        Assert.All(open.Sessions, dispatcher => Assert.False(dispatcher.Started));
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
        Assert.True(open.OpenToken.IsCancellationRequested);
        CompositionWorld.AssertNothingRuns(world, open);
        Assert.True(open.Transport.IsClosed);
    }

    [Fact]
    public async Task CancellingTheCallersTokenAfterTheStartDoesNotCancelTheFeedsSource()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed();
        using var cancellation = new CancellationTokenSource();
        await open.StartAsync(cancellation.Token).OrHang("the start");
        Assert.False(open.OpenToken.IsCancellationRequested);

        await cancellation.CancelAsync();

        Assert.False(open.OpenToken.IsCancellationRequested);
        Assert.True(open.Actor!.Running());
        Assert.Equal(1, world.Broker.OpenConnections);
        Assert.True(await open.CloseAsync().OrHang("the close"));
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
        try
        {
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
        await world.LoggerFactory.CloseAsync(TimeSpan.FromSeconds(5));

        ClientLine warning = Assert.Single(world.Client.History, line => line.Level == LogLevel.Warning);
        Assert.Equal(new EventId(1), warning.EventId);
        Assert.Equal(
            "The broker connection did not end within its limit while the feed closed: the transport's loop",
            warning.Text);
    }

    [Fact]
    public async Task ACloseDuringAPauseAfterAReconnectThatDidNotEndLogsOnlyTheReconnectsWarning()
    {
        await using var world = new CompositionWorld();
        world.Broker.Script(FakeBroker.CloseConnectionStep, StepScript.Report(closeEnded: false, disposeEnded: true));
        OpenFeed open = world.BuildFeed();
        await open.StartAsync(CancellationToken.None).OrHang("the start");
        world.Broker.Connections[0].LoseConnection();
        // told as the teardown of the lost connection ends; the clock stands, so the pause after it goes on
        while (!(await world.Client.NextAsync("the reconnect's warning")).Text.Contains(
            "While reconnecting, a connection did not end within its limit",
            StringComparison.Ordinal))
        {
        }

        Assert.True(await open.CloseAsync().OrHang("the close"));
        await world.LoggerFactory.CloseAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, world.Broker.StepCount(FakeBroker.ConnectStep));
        Assert.DoesNotContain(
            world.Client.History,
            line => line.Category == OpenFeedLog.Category && line.EventId == new EventId(1));
    }

    [Fact]
    public async Task ACloseAtTheDeadlineNamesOnlyTheLoopWhenTheLibrarysDisposeHangs()
    {
        await using var world = new CompositionWorld(shutdownTimeoutSeconds: 2);
        var fake = new FakeConnection { IsOpen = false };
        var dispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fake.CloseAsync = (_, _, _, _, _) => Task.CompletedTask;
        fake.DisposeAsync = () =>
        {
            disposeCalled.TrySetResult();
            return dispose.Task;
        };
        OpenFeed open = world.BuildFeed(recovery: false, connector: new SingleConnectionConnector(world, fake));
        await open.StartAsync(CancellationToken.None).OrHang("the start");
        // the threads end first, so the only wait as long as the timeout is the connection's
        open.Stop();
        await open.Sessions[0].Ended.OrHang("the session dispatcher ended");

        Task<bool> closing = open.CloseAsync();
        try
        {
            await disposeCalled.Task.OrHang("the dispose to start");
            await world.Time.WhenTimerDueAsync(TimeSpan.FromSeconds(2)).OrHang("the timer of the connection's close");
            world.Time.Advance(TimeSpan.FromSeconds(2));

            Assert.False(await closing.OrHang("the close at the deadline"));
        }
        finally
        {
            dispose.SetResult();
        }

        await open.Transport.LoopTask!.OrHang("the loop");
        await world.LoggerFactory.CloseAsync(TimeSpan.FromSeconds(5));

        ClientLine warning = Assert.Single(world.Client.History, line => line.Level == LogLevel.Warning);
        Assert.Equal(new EventId(1), warning.EventId);
        Assert.Equal(
            "The broker connection did not end within its limit while the feed closed: the transport's loop",
            warning.Text);
    }

    [Fact]
    public async Task ACloseWhoseLibraryDidNotEndReturnsTrueAndLogsWhatDidNotEnd()
    {
        await using var world = new CompositionWorld();
        world.Broker.Script(FakeBroker.CloseConnectionStep, StepScript.Report(closeEnded: false, disposeEnded: true));
        OpenFeed open = world.BuildFeed();
        await open.StartAsync(CancellationToken.None).OrHang("the start");

        // every thread and the transport's loop ended, so the result alone does not tell
        Assert.True(await open.CloseAsync().OrHang("the close"));
        await world.LoggerFactory.CloseAsync(TimeSpan.FromSeconds(5));

        ClientLine warning = Assert.Single(world.Client.History, line => line.Level >= LogLevel.Warning);
        Assert.Equal(
            "The broker connection did not end within its limit while the feed closed: the library's close",
            warning.Text);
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

    [Fact]
    public async Task ACloseHeldBeforeTheActorIsToldIsAwaitedByAFailedStart()
    {
        await using var world = new CompositionWorld();
        world.Broker.Script(FakeBroker.ConnectStep, StepScript.HoldThenFail());
        OpenFeed open = world.BuildFeed(
            world.Plan(MessageInterest.LiveMessagesOnly, MessageInterest.PrematchMessagesOnly));
        RecoveryActor actor = open.Actor!;
        var handled = new List<Fact>();
        var posted = new List<Fact>();
        actor.AfterPostWrite = fact =>
        {
            if (fact is Fact.Closing)
            {
                lock (posted)
                    posted.Add(fact);
            }
        };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Start)
            {
                started.TrySetResult();
            }

            if (fact is Fact.Closing or Fact.Closed)
            {
                lock (handled)
                    handled.Add(fact);
            }
        };
        Task starting = open.StartAsync(CancellationToken.None);
        await world.Broker.WhenStepCountAsync(FakeBroker.ConnectStep, 1).OrHang("the connect under way");
        // the actor's loop runs, so it handles the closing facts instead of skipping them at its end
        await started.Task.OrHang("the actor handled the start");

        var closeHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var joined = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        open.BeforeActorToldOfClosing = () =>
        {
            closeHeld.TrySetResult();
            release.Wait(TestContext.Current.CancellationToken);
        };
        open.AfterJoiningClose = () => joined.TrySetResult();
        Task<bool> closing = Task.Run(() => open.CloseAsync(), TestContext.Current.CancellationToken);
        try
        {
            await closeHeld.Task.OrHang("the close held before the actor is told");
            // the alives end, so a failed start that closes on its own would go on to close the actor
            open.Alives!.Stop();
            await open.Alives.Ended.OrHang("the alives ended");

            // the open fails while the close is held: the failed start waits for the same close
            world.Broker.Release(FakeBroker.ConnectStep);
            await world.Broker.WhenCompletedCountAsync(FakeBroker.ConnectStep, 1).OrHang("the failed connect");
            await Task.WhenAny(starting, joined.Task).OrHang("the failed start joining the close or finishing");
            Assert.False(starting.IsCompleted, "the failed start finished while the close was held");
        }
        finally
        {
            release.Set();
        }

        CommunicationException thrown = await Assert.ThrowsAsync<CommunicationException>(
            () => starting.OrHang("the start"));
        Assert.Equal("Failed to open the feed: the feed was closed as it opened", thrown.Message);
        Assert.True(await closing.OrHang("the close"));

        Fact closingPosted;
        lock (posted)
        {
            closingPosted = Assert.Single(posted);
        }

        List<Fact> seen;
        lock (handled)
        {
            seen = [.. handled];
        }

        int closingAt = seen.FindIndex(fact => ReferenceEquals(fact, closingPosted));
        Assert.True(closingAt >= 0, "the actor was told the feed is closing");
        Assert.Equal(1, seen.Count(fact => ReferenceEquals(fact, closingPosted)));
        Assert.Equal(2, seen.Count(fact => fact is Fact.Closed));
        foreach (int session in new[] { 1, 2 })
        {
            int at = seen.FindIndex(fact => fact is Fact.Closed closed && closed.Session == session);
            Assert.True(at > closingAt, $"session {session} closed before the closing was handled");
            Assert.Equal(1, seen.Count(fact => fact is Fact.Closed closed && closed.Session == session));
        }

        CompositionWorld.AssertNothingRuns(world, open);
    }

    [Fact]
    public async Task ALaterCloseFromAHandlerReturnsAtOnceWhileACloseIsUnderWay()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed();
        RecoveryActor actor = open.Actor!;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Listener.OnOdds = _ =>
        {
            entered.TrySetResult();
#pragma warning disable VSTHRD002 // The handler waits for another thread to start the close, then closes from its own thread.
            proceed.Task.GetAwaiter().GetResult();
            second.TrySetResult(open.CloseAsync().GetAwaiter().GetResult());
#pragma warning restore VSTHRD002
        };
        try
        {
            await open.StartAsync(CancellationToken.None).OrHang("the start");
            world.Deliver(world.SessionChannel(), world.StampedOddsChange());
            await entered.Task.OrHang("the handler running");
            long before = world.Clock.MonoMillis();

            Task<bool> closing = open.CloseAsync();
            proceed.TrySetResult();

            Assert.False(await second.Task.OrHang("the later close from the handler"));
            Assert.True(await closing.OrHang("the close"));
            Assert.Equal(before, world.Clock.MonoMillis());
            Assert.False(actor.Running());
            Assert.Equal(0, world.Broker.OpenConnections);
            await open.Sessions[0].Ended.OrHang("the session dispatcher ended");
        }
        finally
        {
            proceed.TrySetResult();
        }
    }

    [Fact]
    public async Task TheConnectionGetsWhatIsLeftOfTheDeadlineAfterASessionWaits()
    {
        await using var world = new CompositionWorld(shutdownTimeoutSeconds: 3);
        OpenFeed open = world.BuildFeed(recovery: false);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        world.Listener.OnOdds = _ =>
        {
            entered.TrySetResult();
            release.Wait(TestContext.Current.CancellationToken);
        };
        try
        {
            await open.StartAsync(CancellationToken.None).OrHang("the start");
            world.Deliver(world.SessionChannel(), world.StampedOddsChange());
            await entered.Task.OrHang("the handler entered");
            world.Broker.Script(FakeBroker.CloseConnectionStep, StepScript.Never());

            Task<bool> closing = open.CloseAsync();
            await world.Time.WhenTimerDueAsync(TimeSpan.FromSeconds(3)).OrHang("the timer of the session's wait");
            world.Time.Advance(TimeSpan.FromSeconds(1));
            release.Set();

            await world.Broker.WhenStepCountAsync(FakeBroker.CloseConnectionStep, 1).OrHang("the held connection close");
            await world.Time.WhenTimerDueAsync(TimeSpan.FromSeconds(2)).OrHang("the timer of the connection's close");
            Assert.False(closing.IsCompleted);

            world.Time.Advance(TimeSpan.FromSeconds(2));

            Assert.False(await closing.OrHang("the close at the deadline"));
            Assert.Contains(world.Broker.Steps, step => step.Name == FakeBroker.CutStep);
            Assert.Equal(0, world.Broker.OpenConnections);
            world.Broker.Release(FakeBroker.CloseConnectionStep);
            await open.Transport.LoopTask!.OrHang("the loop");
        }
        finally
        {
            release.Set();
        }
    }

    [Theory]
    [InlineData(FakeBroker.ConnectStep)]
    [InlineData(FakeBroker.OpenChannelStep)]
    [InlineData(FakeBroker.DeclareStep)]
    [InlineData(FakeBroker.BindStep)]
    [InlineData(FakeBroker.QosStep)]
    [InlineData(FakeBroker.ConsumeStep)]
    public async Task ACloseWhileAStepOfTheOpenHangsFailsTheStartAndLeavesNothing(string step)
    {
        await using var world = new CompositionWorld();
        world.Broker.Script(step, StepScript.Hold());
        OpenFeed open = world.BuildFeed();
        Task starting = open.StartAsync(CancellationToken.None);
        await world.Broker.WhenStepCountAsync(step, 1).OrHang("the step under way");

        Task<bool> first = open.CloseAsync();
        Task<bool> second = open.CloseAsync();

        await Assert.ThrowsAsync<CommunicationException>(
            () => starting.OrHang("the start"));
        Assert.Same(first, second);
        Assert.True(await first.OrHang("the close"));
        CompositionWorld.AssertNothingRuns(world, open);
    }

    [Fact]
    public async Task ACloseJustBeforeTheTransportOpensFailsTheStartAndConnectsNowhere()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed();
        Task<bool>? closing = null;
        open.BeforeTransportOpens = () => closing = open.CloseAsync();

        await Assert.ThrowsAsync<CommunicationException>(
            () => open.StartAsync(CancellationToken.None).OrHang("the start"));
        Assert.True(await closing!.OrHang("the close"));
        CompositionWorld.AssertNothingRuns(world, open);
    }

    [Fact]
    public async Task ACloseFromAHandlerWhileTheNextSessionsThreadFailsReturns()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed(
            world.Plan(MessageInterest.LiveMessagesOnly, MessageInterest.PrematchMessagesOnly));
        var calling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Listener.OnRaw = () =>
        {
            calling.TrySetResult();
#pragma warning disable VSTHRD002 // The handler closes the feed from its own thread, which must not wait for itself.
            returned.TrySetResult(open.CloseAsync().GetAwaiter().GetResult());
#pragma warning restore VSTHRD002
        };
        open.AfterTransportOpens = () => world.Deliver(world.SessionChannel(), world.StampedOddsChange());
        open.StartDispatcher = dispatcher =>
        {
            if (dispatcher.Id == 2)
            {
#pragma warning disable VSTHRD002 // The start waits for the handler to enter; the handler's thread sets it, not this one.
                calling.Task.OrHang("the handler entered", TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
                throw new InvalidOperationException("no thread for the session");
            }

            dispatcher.Start();
        };

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => open.StartAsync(CancellationToken.None).OrHang("the start"));
        await returned.Task.OrHang("the close from the handler");
        await open.Sessions[0].Ended.OrHang("the dispatcher ended");
        Assert.Equal(0, world.Broker.OpenConnections);
    }

    [Fact]
    public async Task A401HoldsUntilTheBackoffEndsEvenWhenACallSucceededBeforeIt()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed();
        RecoveryActor actor = open.Actor!;
        int sends = 0;
        long secondSentAt = 0;
        var secondSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Requests.OnSend = (_, _) =>
        {
            if (Interlocked.Increment(ref sends) == 1)
            {
                long refusedAt = world.Clock.MonoMillis();
                return Task.FromResult<RequestOutcome>(
                    new RequestOutcome.CredentialsRejected(401, "refused", refusedAt));
            }

            Volatile.Write(ref secondSentAt, world.Clock.MonoMillis());
            secondSent.TrySetResult();
            return Task.FromResult<RequestOutcome>(new RequestOutcome.Accepted(null));
        };
        var handled = new List<(Fact Fact, long Requested)>();
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long refused = 0;
        actor.BeforeHandle = fact =>
        {
            lock (handled)
            {
                handled.Add((fact, actor.Counters().Requested()));
            }

            if (fact is Fact.Answered { Outcome: RequestOutcome.CredentialsRejected rejected })
            {
                Volatile.Write(ref refused, rejected.AtMono);
                answered.TrySetResult();
            }
        };
        await open.StartAsync(CancellationToken.None).OrHang("the start");
        world.DeliverAlives(1, world.Now(), producer: 1);
        await world.Requests.NextForAsync(1).OrHang("the first request");
        await answered.Task.OrHang("the refusal handled");
        await actor.Barrier().OrHang("the refusal handled");
        long refusedAt = Volatile.Read(ref refused);
        Assert.True(refusedAt > 0, "the refusal was handled");
        Assert.True(world.Producers.IsProducerDown(1));

        // the success comes before the backoff has passed
        world.Time.Advance(TimeSpan.FromMilliseconds(1_000));
        world.LastSuccess.Record(world.Clock.MonoMillis());
        long successAt = world.LastSuccess.AtMono;
        long backoffEnd = refusedAt + (long)RecoverySettings.Defaults.FirstReissueBackoff.TotalMilliseconds;
        Assert.True(successAt < backoffEnd, $"the success at {successAt} came before the backoff end {backoffEnd}");

        // a tick at the success, then one every second until the backoff's end: none asks for anything
        for (int i = 0; i < 4; i++)
        {
            actor.Wake();
            await actor.Barrier().OrHang("a tick before the backoff ends");
            Assert.Equal(1, world.Requests.Count);
            world.Time.Advance(TimeSpan.FromMilliseconds(1_000));
        }

        actor.Wake();
        await world.Requests.NextForAsync(1).OrHang("the request at the backoff's end");
        await actor.Barrier().OrHang("the tick at the backoff's end handled");
        Assert.Equal(2, world.Requests.Count);

        List<(Fact Fact, long Requested)> snapshot;
        lock (handled)
        {
            snapshot = [.. handled];
        }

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
        Assert.All(ticks.Where(tick => tick.At < backoffEnd), tick => Assert.Equal(0, tick.Issued));
        (long firstAt, long firstIssued) = ticks.First(tick => tick.At >= backoffEnd);
        Assert.Equal(backoffEnd, firstAt);
        Assert.Equal(1, firstIssued);
        Assert.Equal(1, ticks.Count(tick => tick.Issued > 0));
        await secondSent.Task.OrHang("the second request sent");
        Assert.Equal(backoffEnd, Volatile.Read(ref secondSentAt));
        Assert.True(await open.CloseAsync().OrHang("the close"));
    }

    [Fact]
    public async Task ACloseReturnsFalseWhenTheActorDoesNotEnd()
    {
        await using var world = new CompositionWorld(shutdownTimeoutSeconds: 2);
        OpenFeed open = world.BuildFeed();
        RecoveryActor actor = open.Actor!;
        await open.StartAsync(CancellationToken.None).OrHang("the start");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closedOn = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        actor.BeforeMachineClose = () =>
        {
            closedOn.TrySetResult(Thread.CurrentThread.Name);
            entered.TrySetResult();
            release.Wait(TestContext.Current.CancellationToken);
        };
        try
        {
            // stop first and let the other threads end, so the actor's wait is the close's only one
            Assert.True(open.Stop());
            await open.Alives!.Ended.OrHang("the alives ended");
            foreach (SessionDispatcher dispatcher in open.Sessions)
            {
                await dispatcher.Ended.OrHang("the session dispatcher ended");
            }

            Task<bool> closing = open.CloseAsync();
            await entered.Task.OrHang("the actor held at its machine's close");
            await world.Time.WhenTimerDueAsync(TimeSpan.FromSeconds(2)).OrHang("the timer of the actor's wait");
            world.Time.Advance(TimeSpan.FromSeconds(2));
            Assert.False(await closing.OrHang("the close at the deadline"));
            Assert.Equal("oddsfeed-recovery", await closedOn.Task.OrHang("the thread that closed the machine"));
            // everything else ended, so only the held actor thread can be the cause
            Assert.True(open.Alives.Ended.IsCompleted);
            Assert.All(open.Sessions, dispatcher => Assert.True(dispatcher.Ended.IsCompleted));
            Assert.Equal(0, world.Broker.OpenConnections);
        }
        finally
        {
            release.Set();
        }

        Assert.True(await actor.Close().OrHang("the actor's end"));
    }

    [Fact]
    public async Task ACloseReturnsFalseWhenTheAliveThreadDoesNotEnd()
    {
        await using var world = new CompositionWorld(shutdownTimeoutSeconds: 2);
        OpenFeed open = world.BuildFeed();
        RecoveryActor actor = open.Actor!;
        await open.StartAsync(CancellationToken.None).OrHang("the start");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim(false);
        Thread aliveThread = open.Alives!.Thread;
        actor.BeforeEssentialOffer = () =>
        {
            if (ReferenceEquals(Thread.CurrentThread, aliveThread))
            {
                entered.TrySetResult();
                release.Wait(TestContext.Current.CancellationToken);
            }
        };
        try
        {
            world.DeliverAlives(1, world.Now(), producer: 1);
            await entered.Task.OrHang("the alive thread held");

            Task<bool> closing = open.CloseAsync();
            await world.Time.WhenTimerDueAsync(TimeSpan.FromSeconds(2)).OrHang("the timer of the alive thread's wait");
            foreach (SessionDispatcher dispatcher in open.Sessions)
            {
                await dispatcher.Ended.OrHang("the session dispatcher ended");
            }

            world.Time.Advance(TimeSpan.FromSeconds(2));
            Assert.False(await closing.OrHang("the close at the deadline"));
            // everything else ended, so only the held alive thread can be the cause
            Assert.False(actor.Running());
            Assert.All(open.Sessions, dispatcher => Assert.True(dispatcher.Ended.IsCompleted));
            Assert.Equal(0, world.Broker.OpenConnections);
        }
        finally
        {
            release.Set();
        }

        await open.Alives.Ended.OrHang("the alive dispatcher ended");
    }

    [Fact]
    public async Task ACloseWhileTheSessionsStartSucceedsAndThenCloses()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed(
            world.Plan(MessageInterest.LiveMessagesOnly, MessageInterest.PrematchMessagesOnly));
        var closed = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        open.StartDispatcher = dispatcher =>
        {
            if (dispatcher.Id == 2)
            {
                var closer = new Thread(() =>
                {
                    try
                    {
                        closed.TrySetResult(open.CloseAsync());
                    }
                    catch (Exception failure)
                    {
                        closed.TrySetException(failure);
                    }
                })
                {
                    IsBackground = true,
                };
                closer.Start();
#pragma warning disable RS0030 // The limit only ends a test that would hang; the assertion after it reports it.
                SpinWait.SpinUntil(
                    () => (closer.ThreadState & (ThreadState.WaitSleepJoin | ThreadState.Stopped)) != 0,
                    TimeSpan.FromSeconds(10));
#pragma warning restore RS0030
                Assert.True(
                    (closer.ThreadState & ThreadState.WaitSleepJoin) != 0,
                    "the close waits for the feed's lock while the sessions start");
            }

            dispatcher.Start();
        };

        await open.StartAsync(CancellationToken.None).OrHang("the start");

        Task<bool> closing = await closed.Task.OrHang("the close started");
        Assert.True(await closing.OrHang("the close"));
        Assert.All(open.Sessions, dispatcher =>
        {
            Assert.True(dispatcher.Started);
            Assert.True(dispatcher.Ended.IsCompleted);
        });
        CompositionWorld.AssertNothingRuns(world, open);
    }

    [Fact]
    public async Task AWorldDisposesAStartedFeedTheTestDidNotClose()
    {
        OpenFeed open;
        FakeBroker broker;
        await using (var world = new CompositionWorld())
        {
            broker = world.Broker;
            open = world.BuildFeed();
            await open.StartAsync(CancellationToken.None).OrHang("the start");
        }

        Assert.False(open.Actor!.Running());
        Assert.True(open.Alives!.Ended.IsCompleted);
        Assert.All(open.Sessions, dispatcher => Assert.True(dispatcher.Ended.IsCompleted));
        Assert.True(open.Transport.LoopTask!.IsCompleted);
        Assert.Equal(0, broker.OpenConnections);
        Assert.Equal(0, broker.OpenChannels);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AFailedTestsExceptionComesOutWhenTheBrokerNeverAnswersTheClose(bool held)
    {
        var failure = new InvalidOperationException("the test's own failure");
        OpenFeed open = null!;
        FakeBroker broker = null!;
        Exception? recorded = await Record.ExceptionAsync(async () =>
        {
            await using var world = new CompositionWorld();
            broker = world.Broker;
            open = world.BuildFeed();
            await open.StartAsync(CancellationToken.None).OrHang("the start");
            world.Broker.Script(FakeBroker.CloseConnectionStep, StepScript.Never());
            // held: the close is already under way when the test fails; otherwise the dispose starts it
            if (held)
            {
                _ = open.CloseAsync();
                await world.Broker.WhenStepCountAsync(FakeBroker.CloseConnectionStep, 1).OrHang("the held connection close");
            }

            Assert.Equal(held ? 1 : 0, world.Broker.StepCount(FakeBroker.CloseConnectionStep));
            throw failure;
        });

        Assert.Same(failure, recorded);
        Assert.Equal(1, broker.StepCount(FakeBroker.CloseConnectionStep));
        Assert.True(open.Transport.LoopTask!.IsCompleted);
        Assert.Equal(0, broker.OpenConnections);
        Assert.Equal(0, broker.OpenChannels);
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

    private sealed class SingleConnectionConnector : IBrokerConnector
    {
        private readonly CompositionWorld _world;
        private readonly FakeConnection _fake;

        internal SingleConnectionConnector(CompositionWorld world, FakeConnection fake)
        {
            _world = world;
            _fake = fake;
        }

        public Task<IBrokerConnection> ConnectAsync(
            string virtualHost,
            IConnectionListener listener,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var mask = new TokenMask(CompositionWorld.Token);
            var connection = new RabbitBrokerConnection(
                _fake.Instance,
                new SocketTracker(),
                _world.Amqp,
                mask,
                _world.Time,
                listener,
                new BrokerCallbackHandler(NullLogger.Instance, mask));
            return Task.FromResult<IBrokerConnection>(connection);
        }
    }
}
