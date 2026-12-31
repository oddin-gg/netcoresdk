using System.Reflection;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public class RecoveryActorTests
{
    [Fact]
    public async Task EveryFactTypeHasACaseInTheSwitch()
    {
        var types = FactTypes(typeof(Fact).Assembly);
        Assert.Equal(17, types.Length);

        await using var harness = new ActorHarness();
        CheckEveryFactHandled(types, harness.Actor.Handle);
    }

    [Fact]
    public async Task TheCheckSeesAMissingCase()
    {
        var types = FactTypes(typeof(Fact).Assembly);
        await using var harness = new ActorHarness();

        var thrown = Assert.Throws<InvalidOperationException>(() => CheckEveryFactHandled(types, fact =>
        {
            if (fact is Fact.Tick)
            {
                throw new UnhandledFactException(fact);
            }

            harness.Actor.Handle(fact);
        }));

        Assert.Contains(nameof(Fact.Tick), thrown.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A fact of a later part goes to its method of the machine, which throws until its part is
    /// written; the actor counts the failure and goes on.
    /// </summary>
    [Theory]
    [InlineData(typeof(Fact.ResetDone), "ResetDone")]
    [InlineData(typeof(Fact.Closing), "Closing")]
    public async Task AFactOfALaterPartGoesToItsMethodOfTheMachineAndIsCounted(Type factType, string method)
    {
        await using var harness = new ActorHarness();

        harness.Actor.Handle(Create(factType));

        Assert.Equal(1, harness.Actor.Counters().FactsFailed());
        Exception exception = Assert.Single(harness.Log.Exceptions.OfType<Exception>());
        Assert.IsType<NotImplementedException>(exception);
        Assert.Equal(typeof(RecoveryMachine), exception.TargetSite?.DeclaringType);
        Assert.Equal(method, exception.TargetSite?.Name);
    }

    [Fact]
    public async Task HandleLetsAnUnhandledFactExceptionThrough()
    {
        await using var harness = new ActorHarness();
        harness.Actor.BeforeHandle = fact => throw new UnhandledFactException(fact);

        Assert.Throws<UnhandledFactException>(() => harness.Actor.Handle(new Fact.Tick(0)));

        Assert.Equal(0, harness.Actor.Counters().FactsFailed());
        Assert.DoesNotContain(
            harness.Log.Lines,
            line => line.StartsWith("ERROR The recovery actor failed on", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ResetDoneGoesToTheOverloadWithAllFiveArguments()
    {
        await using var harness = new ActorHarness();

        harness.Actor.Handle(new Fact.ResetDone(1, 2, true, 3, 4));

        Assert.Equal(1, harness.Actor.Counters().FactsFailed());
        Exception exception = Assert.Single(harness.Log.Exceptions.OfType<Exception>());
        Assert.IsType<NotImplementedException>(exception);
        Assert.Equal(typeof(RecoveryMachine), exception.TargetSite?.DeclaringType);
        Assert.Equal(nameof(RecoveryMachine.ResetDone), exception.TargetSite?.Name);
        Assert.Equal(5, exception.TargetSite?.GetParameters().Length);
    }

    [Fact]
    public async Task ARecoverEventGoesToTheMachineAndIsAnsweredNullWhileItIsNotWritten()
    {
        await using var harness = new ActorHarness();
        var reply = new TaskCompletionSource<long?>();

        harness.Actor.Handle(new Fact.RecoverEvent(Harness.Pre, Harness.Match, false, reply));

        Assert.Equal(1, harness.Actor.Counters().FactsFailed());
        Assert.Null(await reply.Task.OrHang("the reply"));
        Exception exception = Assert.Single(harness.Log.Exceptions.OfType<Exception>());
        Assert.IsType<NotImplementedException>(exception);
        Assert.Equal(typeof(RecoveryMachine), exception.TargetSite?.DeclaringType);
        Assert.Equal(nameof(RecoveryMachine.RecoverEvent), exception.TargetSite?.Name);
    }

    [Fact]
    public async Task ADisableAndAnEnableReachTheMachineSoTheProducerIsRecovered()
    {
        await using var harness = new ActorHarness();
        harness.Open(1, MessageInterest.AllMessages);
        harness.Actor.Start();
        harness.Actor.Up();

        // the machine asks for nothing until it has heard both changes
        harness.Producers.SetProducerState(Harness.Pre, false);
        harness.Producers.SetProducerState(Harness.Pre, true);
        await harness.Actor.Barrier().OrHang("the changes handled");
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);

        RecordedRequest request = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the recovery");
        Assert.Equal("pre", request.Producer);
        Assert.Equal(0, harness.Actor.Counters().FactsFailed());
        Assert.Empty(harness.Log.Exceptions.OfType<Exception>());
    }

    [Fact]
    public async Task AChangeOfAProducerStateIsPostedAsAStateChangedFact()
    {
        await using var harness = new ActorHarness();
        Fact.StateChanged? seen = null;
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.StateChanged changed)
            {
                seen = changed;
            }
        };
        harness.Actor.Start();

        harness.Producers.SetProducerState(Harness.Pre, false);
        await harness.Actor.Barrier().OrHang("the change handled");

        Assert.NotNull(seen);
        Assert.Equal(Harness.Pre, seen!.ProducerId);
        Assert.False(seen.Enabled);
        Assert.Equal(1, seen.EnableEpoch);
        Assert.Equal(0, harness.Actor.Counters().FactsFailed());
    }

    [Fact]
    public async Task AStartFactStartsTheMachine()
    {
        await using var harness = new ActorHarness();
        harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);

        RecordedRequest request = await harness.Requests.NextAsync().OrHang("a request");

        Assert.Equal("pre", request.Producer);
    }

    [Fact]
    public async Task AProcessedFactMovesTheCheckpoint()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.BothUpAsync(session);
        clock.Advance(TimeSpan.FromSeconds(5));
        Stamp taken = harness.FeedClock.Stamp();

        session.Processed(
            Harness.Pre,
            taken.Wall - 1_000,
            taken.Wall - 2_000,
            taken,
            RecoveryMachine.NewestQueue,
            0,
            taken.Mono + 500);
        await harness.Actor.Barrier().OrHang("the fact handled");

        ProducerView producer = harness.Producers.GetProducer(Harness.Pre)!;
        Assert.Equal(taken.Wall - 1_000, producer.GetLastProcessedMessageGenTimestamp());
        Assert.Equal(taken.Wall, producer.GetLastMessageTimestamp());
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(taken.Wall - 2_000),
            producer.GetTimestampForRecovery());
    }

    [Fact]
    public async Task AProcessedFactOfARecoverysMessageSaysTheSessionStillHoldsIt()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(clock: clock);
        ISessionFacts high = harness.Open(1, MessageInterest.HighPriorityMessages, true);
        ISessionFacts low = harness.Open(2, MessageInterest.LowPriorityMessages, false);
        harness.StartUp();
        await harness.BothUpAsync(high);

        long now = harness.Now();
        harness.Actor.Alive(Harness.Live, now, Stamp.Of(now), false);
        RecordedRequest recovery = await harness.Requests.NextForAsync(Harness.Live).OrHang("the recovery of live");
        high.SnapshotComplete(Harness.Live, recovery.RequestId);
        await harness.Actor.Barrier().OrHang("the recovery handled");

        // both sessions take a live message past what the first full snapshots owed, so the resume point
        // moves past the recovery's start; fresh alives keep the producers from going silent meanwhile
        await harness.PostedTogetherAsync(() =>
        {
            clock.Advance(TimeSpan.FromSeconds(400));
            long later = harness.Now();
            harness.Actor.Alive(Harness.Pre, later, Stamp.Of(later), true);
            harness.Actor.Alive(Harness.Live, later, Stamp.Of(later), true);
            high.Processed(Harness.Live, later, Stamp.Of(later), 0);
            low.Processed(Harness.Live, later, Stamp.Of(later), 0);
        });
        ProducerView held = harness.Producers.GetProducer(Harness.Live)!;
        Assert.NotEqual(recovery.After, held.GetTimestampForRecovery());

        // a snapshot message of the completed recovery, handled for the low priority session, says it still
        // holds what the recovery sent
        Stamp taken = harness.FeedClock.Stamp();
        low.Processed(
            Harness.Live,
            taken.Wall - 1_000,
            taken.Wall - 2_000,
            taken,
            RecoveryMachine.NewestQueue,
            recovery.RequestId,
            taken.Mono + 500);
        await harness.Actor.Barrier().OrHang("the snapshot message handled");

        Assert.Equal(recovery.After, held.GetTimestampForRecovery());
    }

    [Fact]
    public async Task ASessionAliveFactMovesTheCheckpoint()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.BothUpAsync(session);
        clock.Advance(TimeSpan.FromSeconds(5));
        Stamp taken = harness.FeedClock.Stamp();

        session.Alive(Harness.Pre, taken.Wall - 1_000, taken.Wall - 2_000, taken, true);
        await harness.Actor.Barrier().OrHang("the fact handled");

        ProducerView producer = harness.Producers.GetProducer(Harness.Pre)!;
        Assert.Equal(taken.Wall - 1_000, producer.GetLastProcessedMessageGenTimestamp());
        Assert.Equal(
            DateTimeOffset.FromUnixTimeMilliseconds(taken.Wall - 2_000),
            producer.GetTimestampForRecovery());
    }

    [Fact]
    public async Task AnAnsweredFactAcceptsTheRecovery()
    {
        await using var harness = new ActorHarness();
        harness.Open(1, MessageInterest.AllMessages);
        var held = new TaskCompletionSource<RequestOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Requests.OnSend = (_, _) => held.Task;
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Actor.BeforeHandle = fact =>
        {
            if (fact is Fact.Answered)
            {
                answered.TrySetResult();
            }
        };
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        await harness.Requests.NextAsync().OrHang("a request");

        held.SetResult(new RequestOutcome.Accepted(null));
        await answered.Task.OrHang("the answer handled");
        await harness.Actor.Barrier().OrHang("the answer handled");

        Assert.True(harness.Producers.GetProducer(Harness.Pre)!.GetRecoveryInfo()!.Successful);
    }

    [Fact]
    public async Task AConnectionThatIsUpGoesToConnectionUp()
    {
        await using var harness = new ActorHarness();
        harness.Open(1, MessageInterest.AllMessages);
        harness.Actor.Start();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        await harness.Actor.Barrier().OrHang("the alive handled");
        Assert.Equal(0, harness.Requests.Count);

        harness.Actor.Up();
        RecordedRequest request = await harness.Requests.NextAsync().OrHang("a request");

        Assert.Equal("pre", request.Producer);
    }

    [Fact]
    public async Task AConnectionThatIsDownGivesUpTheRecoveryInFlight()
    {
        await using var harness = new ActorHarness();
        harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        await harness.Requests.NextAsync().OrHang("a request");

        harness.Actor.Down("lost");
        ProducerStatusChange down = await harness.Told.WaitForCauseAsync(Harness.Pre, true).OrHang("producer pre down");

        Assert.Equal(StatusCause.ConnectionLost, down.Cause);
        Assert.Equal(1, harness.Actor.Counters().Abandoned());
    }

    [Fact]
    public async Task AClosedFactEndsTheWaitForTheSessionsCompletion()
    {
        await using var harness = new ActorHarness();
        ISessionFacts first = harness.Open(1, MessageInterest.AllMessages);
        ISessionFacts second = harness.Open(2, MessageInterest.AllMessages);
        harness.StartUp();
        long now = harness.Now();
        harness.Actor.Alive(Harness.Pre, now, Stamp.Of(now), true);
        RecordedRequest request = await harness.Requests.NextAsync().OrHang("a request");
        first.SnapshotComplete(Harness.Pre, request.RequestId);
        await harness.Actor.Barrier().OrHang("the first session's completion handled");
        Assert.DoesNotContain(harness.Told.Causes, change => !change.Down);

        second.Closed();

        await harness.Told.WaitForCauseAsync(Harness.Pre, false).OrHang("producer pre up");
    }

    [Fact]
    public async Task AChannelLostFactLosesTheQueueAndItsReopenAsksAgain()
    {
        await using var harness = new ActorHarness();
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.BothUpAsync(session);

        session.ChannelLost();
        ProducerStatusChange down = await harness.Told.WaitForCauseAsync(Harness.Pre, true).OrHang("producer pre down");
        Assert.Equal(StatusCause.ChannelLost, down.Cause);
        await harness.Actor.Barrier().OrHang("the loss handled");
        Assert.Equal(2, harness.Requests.Count);

        session.ChannelReopened();
        RecordedRequest again = await harness.Requests.NextForAsync(Harness.Pre).OrHang("the reopened recovery");
        Assert.Equal("recovery", again.Path);
        Assert.Equal("pre", again.Producer);
    }

    [Fact]
    public async Task ATickFactReportsASilentProducerDown()
    {
        var clock = new HarnessClock(false);
        await using var harness = new ActorHarness(clock: clock);
        ISessionFacts session = harness.Open(1, MessageInterest.AllMessages);
        harness.StartUp();
        await harness.BothUpAsync(session);

        clock.Advance(TimeSpan.FromSeconds(21));
        harness.Actor.Wake();
        ProducerStatusChange down = await harness.Told.WaitForCauseAsync(Harness.Pre, true).OrHang("producer pre down");

        Assert.Equal(StatusCause.AliveIntervalViolation, down.Cause);
    }

    internal static Type[] FactTypes(Assembly assembly)
        => assembly.GetTypes()
            .Where(type => typeof(Fact).IsAssignableFrom(type) && !type.IsAbstract)
            .ToArray();

    internal static void CheckEveryFactHandled(IReadOnlyList<Type> types, Action<Fact> handle)
    {
        foreach (var type in types)
        {
            try
            {
                handle(Create(type));
            }
            catch (UnhandledFactException e)
            {
                throw new InvalidOperationException($"The handler does not handle {type.Name}", e);
            }
            catch (NotImplementedException)
            {
                // The machine and the cases not written yet throw until their part is written.
            }
        }
    }

    private static Fact Create(Type type)
    {
        var constructor = type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Single(candidate =>
            {
                var parameters = candidate.GetParameters();
                return !(parameters.Length == 1 && parameters[0].ParameterType == type);
            });
        var arguments = constructor.GetParameters()
            .Select(parameter => Argument(parameter.ParameterType))
            .ToArray();
        return (Fact)constructor.Invoke(arguments);
    }

    private static object? Argument(Type type)
    {
        if (type.IsValueType)
        {
            return Activator.CreateInstance(type);
        }

        if (type == typeof(SessionInfo))
        {
            return new SessionInfo(1, MessageInterest.AllMessages, true);
        }

        if (type == typeof(ISessionTransport))
        {
            return new FakeTransport();
        }

        if (type == typeof(TaskCompletionSource<long?>))
        {
            return new TaskCompletionSource<long?>();
        }

        if (type == typeof(URN))
        {
            return new URN("od:match:1");
        }

        if (type == typeof(RequestOutcome))
        {
            return new RequestOutcome.Accepted(null);
        }

        return null;
    }
}
