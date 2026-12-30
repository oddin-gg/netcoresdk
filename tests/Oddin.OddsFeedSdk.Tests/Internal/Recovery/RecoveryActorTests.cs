using System.Reflection;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public class RecoveryActorTests
{
    [Fact]
    public void EveryFactTypeHasACaseInTheSwitch()
    {
        var types = FactTypes(typeof(Fact).Assembly);
        Assert.Equal(17, types.Length);

        var machine = new RecoveryMachine(null!, null!, null!, null!, null!, null!, null!, null!);
        var actor = new RecoveryActor(machine);
        CheckEveryFactHandled(types, actor.Handle);
    }

    [Fact]
    public void TheCheckSeesAMissingCase()
    {
        var types = FactTypes(typeof(Fact).Assembly);
        var machine = new RecoveryMachine(null!, null!, null!, null!, null!, null!, null!, null!);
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
    [InlineData(typeof(Fact.Start), "Start")]
    [InlineData(typeof(Fact.Alives), null)]
    [InlineData(typeof(Fact.Processed), "Processed")]
    [InlineData(typeof(Fact.SessionAlive), "SessionAlive")]
    [InlineData(typeof(Fact.SnapshotComplete), null)]
    [InlineData(typeof(Fact.RecoveryDiscarded), null)]
    [InlineData(typeof(Fact.ChannelLost), "ChannelLost")]
    [InlineData(typeof(Fact.ChannelReopened), "ChannelReopened")]
    [InlineData(typeof(Fact.Connection), "ConnectionDown")]
    [InlineData(typeof(Fact.Answered), "Answered")]
    [InlineData(typeof(Fact.ResetDone), "ResetDone")]
    [InlineData(typeof(Fact.RecoverEvent), "RecoverEvent")]
    [InlineData(typeof(Fact.StateChanged), null)]
    [InlineData(typeof(Fact.Tick), "Tick")]
    [InlineData(typeof(Fact.Closing), "Closing")]
    public void AFactGoesToItsMethodOfTheMachine(Type fact, string? method)
        => CheckRoute(Create(fact), method);

    [Fact]
    public void AConnectionThatIsUpGoesToConnectionUp() => CheckRoute(new Fact.Connection(true), "ConnectionUp");

    private static void CheckRoute(Fact fact, string? method)
    {
        var actor = new RecoveryActor(new RecoveryMachine(null!, null!, null!, null!, null!, null!, null!, null!));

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
