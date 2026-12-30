using System.Reflection;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public class RecoveryActorTests
{
    [Fact]
    public void EveryFactTypeHasACaseInTheSwitch()
    {
        var types = FactTypes(typeof(Fact).Assembly);
        Assert.Equal(17, types.Length);

        var machine = new Harness().Machine;
        var actor = new RecoveryActor(machine);
        CheckEveryFactHandled(types, actor.Handle);
    }

    [Fact]
    public void TheCheckSeesAMissingCase()
    {
        var types = FactTypes(typeof(Fact).Assembly);
        var machine = new Harness().Machine;
        var actor = new RecoveryActor(machine);

        var thrown = Assert.Throws<InvalidOperationException>(() => CheckEveryFactHandled(types, fact =>
        {
            if (fact is Fact.Tick)
            {
                throw new UnhandledFactException(fact);
            }

            actor.Handle(fact);
        }));

        Assert.Contains(nameof(Fact.Tick), thrown.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A fact goes to its method of the machine, or throws in the actor (null) while the actor's own work is not
    /// written. The part that writes one replaces its row by a test of what it does.
    /// </summary>
    [Theory]
    [InlineData(typeof(Fact.Opened), null)]
    [InlineData(typeof(Fact.Closed), null)]
    [InlineData(typeof(Fact.Alives), null)]
    [InlineData(typeof(Fact.SnapshotComplete), null)]
    [InlineData(typeof(Fact.RecoveryDiscarded), null)]
    [InlineData(typeof(Fact.ResetDone), "ResetDone")]
    [InlineData(typeof(Fact.RecoverEvent), "RecoverEvent")]
    [InlineData(typeof(Fact.StateChanged), null)]
    [InlineData(typeof(Fact.Closing), "Closing")]
    public void AFactGoesToItsMethodOfTheMachine(Type fact, string? method)
        => CheckRoute(Create(fact), method);

    [Fact]
    public void AStartFactStartsTheMachine()
    {
        var harness = new Harness();
        harness.Open(1, MessageInterest.AllMessages);
        var actor = new RecoveryActor(harness.Machine);

        actor.Handle(new Fact.Start(harness.FeedClock.Stamp()));
        harness.Machine.ConnectionUp();
        harness.Alive(Harness.Pre);

        Assert.Single(harness.Snapshots(Harness.Pre));
    }

    [Fact]
    public void AProcessedFactMovesTheCheckpoint()
    {
        var harness = new Harness();
        harness.Open(1, MessageInterest.AllMessages);
        harness.Start();
        var actor = new RecoveryActor(harness.Machine);
        var taken = harness.FeedClock.Stamp();

        actor.Handle(new Fact.Processed(
            1,
            Harness.Pre,
            taken.Wall - 1_000,
            taken.Wall - 2_000,
            taken,
            RecoveryMachine.NewestQueue,
            0,
            taken.Mono + 500));

        Assert.Equal(taken.Wall - 2_000, harness.Machine.Checkpoint(1, Harness.Pre));
        var producer = harness.Producers.GetProducer(Harness.Pre)!;
        Assert.Equal(taken.Wall - 1_000, producer.GetLastProcessedMessageGenTimestamp());
        Assert.Equal(taken.Wall, producer.GetLastMessageTimestamp());
    }

    [Fact]
    public void AProcessedFactOfARecoverysMessageSaysTheSessionStillHoldsIt()
    {
        var split = RecoveryMachineTest.SplitFeedRecoveringLivesOwnGap();
        var recovery = split.LastSnapshot(Harness.Live);
        split.Machine.SnapshotComplete(1, Harness.Live, recovery.RequestId);
        split.RunWithAlives(TimeSpan.FromSeconds(40));
        Assert.NotEqual(recovery.After, split.TimestampForRecovery(Harness.Live));
        var taken = split.FeedClock.Stamp();

        new RecoveryActor(split.Machine).Handle(new Fact.Processed(
            2,
            Harness.Live,
            taken.Wall - 1_000,
            taken.Wall - 2_000,
            taken,
            RecoveryMachine.NewestQueue,
            recovery.RequestId,
            taken.Mono + 500));

        Assert.Equal(recovery.After, split.TimestampForRecovery(Harness.Live));
    }

    [Fact]
    public void ASessionAliveFactMovesTheCheckpoint()
    {
        var harness = new Harness();
        harness.Open(1, MessageInterest.AllMessages);
        harness.Start();
        var actor = new RecoveryActor(harness.Machine);
        var taken = harness.FeedClock.Stamp();

        actor.Handle(new Fact.SessionAlive(
            1, Harness.Pre, taken.Wall - 1_000, taken.Wall - 2_000, taken, RecoveryMachine.NewestQueue, true));

        Assert.Equal(taken.Wall - 2_000, harness.Machine.Checkpoint(1, Harness.Pre));
        Assert.Equal(
            taken.Wall - 1_000,
            harness.Producers.GetProducer(Harness.Pre)!.GetLastProcessedMessageGenTimestamp());
    }

    [Fact]
    public void AnAnsweredFactAcceptsTheRecovery()
    {
        var harness = new Harness();
        harness.Open(1, MessageInterest.AllMessages);
        harness.Start();
        harness.Alive(Harness.Pre);
        var call = harness.LastSnapshot(Harness.Pre);
        var actor = new RecoveryActor(harness.Machine);

        actor.Handle(new Fact.Answered(call.RequestId, new RequestOutcome.Accepted(null)));

        Assert.True(harness.Producers.GetProducer(Harness.Pre)!.GetRecoveryInfo()!.Successful);
    }

    [Fact]
    public void AConnectionThatIsUpGoesToConnectionUp()
    {
        var harness = new Harness();
        harness.Open(1, MessageInterest.AllMessages);
        harness.Machine.Start();
        harness.Alive(Harness.Pre);
        var actor = new RecoveryActor(harness.Machine);

        actor.Handle(new Fact.Connection(true));

        Assert.Single(harness.Snapshots(Harness.Pre));
    }

    [Fact]
    public void AConnectionThatIsDownGivesUpTheRecoveryInFlight()
    {
        var harness = new Harness();
        harness.Open(1, MessageInterest.AllMessages);
        harness.Start();
        harness.Alive(Harness.Pre);
        harness.Accept(harness.LastSnapshot(Harness.Pre));
        var actor = new RecoveryActor(harness.Machine);

        actor.Handle(new Fact.Connection(false));

        Assert.Equal(0, harness.Machine.InFlightRecovery(Harness.Pre));
        Assert.Equal(1, harness.Counters.Abandoned());
        Assert.Equal(StatusCause.ConnectionLost, harness.LastStatus(Harness.Pre)!.Cause);
    }

    [Fact]
    public void AChannelLostFactLosesTheQueueAndItsReopenAsksAgain()
    {
        var harness = new Harness();
        harness.Open(1, MessageInterest.AllMessages);
        harness.Start();
        harness.BothUp(1);
        var actor = new RecoveryActor(harness.Machine);

        actor.Handle(new Fact.ChannelLost(1, 0));
        Assert.Equal(StatusCause.ChannelLost, harness.LastStatus(Harness.Pre)!.Cause);
        Assert.Single(harness.Snapshots(Harness.Pre));

        actor.Handle(new Fact.ChannelReopened(1, 1));
        Assert.Equal(2, harness.Snapshots(Harness.Pre).Count);
    }

    [Fact]
    public void ATickFactReportsASilentProducerDown()
    {
        var harness = new Harness();
        harness.Open(1, MessageInterest.AllMessages);
        harness.Start();
        harness.Alive(Harness.Pre);
        harness.Clock.Advance(TimeSpan.FromSeconds(21));
        var actor = new RecoveryActor(harness.Machine);

        actor.Handle(new Fact.Tick());

        Assert.Equal(StatusCause.AliveIntervalViolation, harness.LastStatus(Harness.Pre)!.Cause);
    }

    private static void CheckRoute(Fact fact, string? method)
    {
        var actor = new RecoveryActor(new Harness().Machine);

        var thrown = Assert.Throws<NotImplementedException>(() => actor.Handle(fact));

        Assert.Equal(method is null ? typeof(RecoveryActor) : typeof(RecoveryMachine), thrown.TargetSite?.DeclaringType);
        Assert.Equal(method ?? nameof(RecoveryActor.Handle), thrown.TargetSite?.Name);
        if (method is not null)
        {
            // a shorter overload would drop a part of the fact
            var longest = typeof(RecoveryMachine)
                .GetMethods(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .Where(candidate => candidate.Name == method)
                .Max(candidate => candidate.GetParameters().Length);
            Assert.Equal(longest, thrown.TargetSite?.GetParameters().Length);
        }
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
            .Select(parameter => parameter.ParameterType.IsValueType
                ? Activator.CreateInstance(parameter.ParameterType)
                : null)
            .ToArray();
        return (Fact)constructor.Invoke(arguments);
    }
}
