using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Composition;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Amqp;
using Xunit;
using SessionRules = Oddin.OddsFeedSdk.Internal.Session.Sessions;

namespace Oddin.OddsFeedSdk.Tests.Internal.Composition;

/// <summary>What the open adds to the feed, closed before it starts: it then starts nothing.</summary>
public class OpenFeedTest
{
    [Fact]
    public async Task ClosedBeforeItStartsItStartsNoThreadAndConnectsNowhere()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed();

        Assert.True(open.Stop(), "the first close");
        Assert.False(open.Stop(), "a second");
        CommunicationException thrown = await Assert.ThrowsAsync<CommunicationException>(
            () => open.StartAsync(CancellationToken.None).OrHang("the start"));
        Assert.Equal("Failed to open the feed: the feed was closed as it opened", thrown.Message);
        Assert.True(await open.AwaitStopAsync(Deadline.After(world.Clock, TimeSpan.Zero), Thread.CurrentThread)
            .OrHang("the close"));
        Assert.False(open.Actor!.ThreadStarted());
        Assert.False(open.Alives!.Thread.IsAlive);
        Assert.All(open.Sessions, dispatcher => Assert.False(dispatcher.Started));
        Assert.Empty(world.Broker.Steps);
        Assert.Equal(0, world.Broker.OpenConnections);
        Assert.Equal(0, world.Requests.Count);
    }

    [Fact]
    public async Task TheRecoveryActorHearsOfTheConnectionBeforeTheClientAndAReplayFeedRunsNone()
    {
        await using var world = new CompositionWorld();
        SessionRules.PlanResult plan = world.Plan(MessageInterest.AllMessages);
        OpenFeed live = world.BuildFeed(plan, recovery: true);

        Assert.Equal(2, live.ToldOfTheConnection.Count);
        Assert.Same(live.Actor, Assert.IsType<ActorConnectionEvents>(live.ToldOfTheConnection[0]).Actor);
        Assert.Same(world.EventsDispatcher, live.ToldOfTheConnection[1]);
        Assert.Single(live.ToldOfTheRecovery);
        Assert.Same(world.EventsDispatcher, live.ToldOfTheRecovery[0]);
        Assert.True(await live.CloseAsync().OrHang("the live close"));

        OpenFeed withoutRecovery = world.BuildFeed(plan, recovery: false);
        Assert.Null(withoutRecovery.Actor);
        Assert.Null(withoutRecovery.Alives);
        Assert.Single(withoutRecovery.ToldOfTheConnection);
        Assert.Same(world.EventsDispatcher, withoutRecovery.ToldOfTheConnection[0]);
        Assert.Empty(withoutRecovery.ToldOfTheRecovery);
        Assert.True(await withoutRecovery.CloseAsync().OrHang("the close without recovery"));
    }

    [Fact]
    public async Task TheRecoveryActorRunsBeforeTheTransportOpens()
    {
        await using var world = new CompositionWorld();
        world.Broker.Script(FakeBroker.ConnectStep, StepScript.Fail());
        OpenFeed open = world.BuildFeed();
        RecoveryActor actor = open.Actor!;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Start)
            {
                started.TrySetResult();
            }
        };
        bool turned = false;
        open.BeforeTransportOpens = () =>
        {
#pragma warning disable RS0030 // The limit only ends a test that would hang; no assertion depends on it.
#pragma warning disable VSTHRD002 // The start waits for the actor's first fact; the actor's thread sets it, not this one.
            started.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
#pragma warning restore RS0030
            turned = true;
        };

        // the broker refuses the connection: the transport cannot open, and the start closes what it started
        await Assert.ThrowsAsync<CommunicationException>(
            () => open.StartAsync(CancellationToken.None).OrHang("the start"));
        Assert.True(turned, "the actor running as the transport opens");
        Assert.False(actor.Running());
    }

    [Fact]
    public async Task ACloseThatComesAsTheTransportOpensFailsTheStart()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed();
        Task<bool> closer = Task.FromResult(false);
        // the feed's close as the transport finishes opening: its first half, then its second
        open.AfterTransportOpens = () =>
        {
            Assert.NotEmpty(world.Broker.Connections);
            Assert.True(world.Broker.OpenConnections > 0, "connected");
            open.Stop();
            closer = Task.Run(() => open.AwaitStopAsync(
                Deadline.After(world.Clock, TimeSpan.FromSeconds(5)),
                Thread.CurrentThread));
        };

        CommunicationException thrown = await Assert.ThrowsAsync<CommunicationException>(
            () => open.StartAsync(CancellationToken.None).OrHang("the start"));
        Assert.Equal("Failed to open the feed: the feed was closed as it opened", thrown.Message);
        Assert.True(await closer.OrHang("the close's wait"), "the close's wait");
        Assert.Equal(0, world.Broker.OpenConnections);
    }

    /// <summary>
    /// A session's dispatcher may still be inside a callback, about to post what the delivery came to,
    /// when the feed is told to stop; the actor reads that sample before the session's lanes go only if
    /// the session is closed to it after the dispatcher's last post. Stopping the feed closes no
    /// session; waiting for it does, once each dispatcher has ended.
    /// </summary>
    [Fact]
    public async Task ASessionIsClosedToTheActorOnlyOnceItsDispatcherHasEnded()
    {
        await using var world = new CompositionWorld();
        OpenFeed open = world.BuildFeed();
        RecoveryActor actor = open.Actor!;
        SessionDispatcher dispatcher = open.Sessions[0];
        int closures = 0;
        int closings = 0;
        bool dispatcherRanAtClosure = false;
        var marker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Closed)
            {
                Interlocked.Increment(ref closures);
                Volatile.Write(ref dispatcherRanAtClosure, !dispatcher.Ended.IsCompleted);
            }
            else if (fact is Fact.Closing)
            {
                Interlocked.Increment(ref closings);
            }
            else if (fact is Fact.Connection)
            {
                marker.TrySetResult();
            }
        };
        actor.Start();
        foreach (SessionDispatcher each in open.Sessions)
        {
            each.Start();
        }

        open.Stop();
        // an essential fact posted after the stop is handled after every one the stop posted
        actor.Up();
        await marker.Task.OrHang("the actor took the fact posted after the stop");
        Assert.Equal(1, Volatile.Read(ref closings));
        Assert.Equal(0, Volatile.Read(ref closures));

        // what the stop of a started feed does, which this one, built and not opened, does not
        foreach (SessionDispatcher each in open.Sessions)
        {
            each.Stop();
        }

        Assert.True(await open.AwaitStopAsync(
            Deadline.After(world.Clock, TimeSpan.FromSeconds(10)),
            Thread.CurrentThread).OrHang("the close"));
        Assert.Equal(1, Volatile.Read(ref closures));
        Assert.False(Volatile.Read(ref dispatcherRanAtClosure), "the dispatcher still ran as its session was closed");
    }
}
