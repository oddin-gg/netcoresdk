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
