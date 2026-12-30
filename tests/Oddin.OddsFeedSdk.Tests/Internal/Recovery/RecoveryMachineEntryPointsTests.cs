using System.Reflection;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public class RecoveryMachineEntryPointsTests
{
    private static readonly (string Name, Type[] Parameters)[] All =
    {
        ("SessionOpened", new[] { typeof(SessionInfo) }),
        ("SessionClosed", new[] { typeof(int) }),
        ("Start", new[] { typeof(Stamp) }),
        ("Start", Type.EmptyTypes),
        ("Closing", Type.EmptyTypes),
        ("ClosingBegun", Type.EmptyTypes),
        ("QuietLanesAtClose", Type.EmptyTypes),
        ("SampleAtClose", new[] { typeof(int), typeof(long), typeof(long), typeof(Stamp), typeof(long), typeof(long) }),
        ("QuietStartsWithAlive", new[] { typeof(long), typeof(long), typeof(IDictionary<long, long>) }),
        ("LostAtClose", new[] { typeof(int), typeof(IDictionary<long, long>) }),
        ("ConnectionLostAtClose", new[] { typeof(IDictionary<long, long>) }),
        ("UnhandledAtClose", new[] { typeof(IDictionary<long, long>) }),
        ("Close", Type.EmptyTypes),
        ("ConnectionDown", Type.EmptyTypes),
        ("ConnectionUp", Type.EmptyTypes),
        ("ChannelLost", new[] { typeof(int), typeof(long) }),
        ("ChannelLost", new[] { typeof(int) }),
        ("ChannelReopened", new[] { typeof(int), typeof(long) }),
        ("ChannelReopened", new[] { typeof(int) }),
        ("ResetDone", new[] { typeof(int), typeof(long), typeof(bool), typeof(long), typeof(long) }),
        ("ResetDone", new[] { typeof(int), typeof(long), typeof(bool) }),
        ("Alive", new[] { typeof(long), typeof(long), typeof(long), typeof(Stamp), typeof(bool), typeof(long) }),
        ("Alive", new[] { typeof(long), typeof(long), typeof(long), typeof(Stamp), typeof(bool) }),
        ("OffsetSeen", new[] { typeof(long), typeof(long), typeof(Stamp) }),
        ("Alive", new[] { typeof(long), typeof(long), typeof(Stamp), typeof(bool) }),
        ("ClockSeen", new[] { typeof(long), typeof(long), typeof(long), typeof(Stamp), typeof(long) }),
        ("Processed", new[] { typeof(int), typeof(long), typeof(long), typeof(long), typeof(Stamp), typeof(long), typeof(long), typeof(long) }),
        ("Processed", new[] { typeof(int), typeof(long), typeof(long), typeof(long), typeof(Stamp), typeof(long), typeof(long) }),
        ("Processed", new[] { typeof(int), typeof(long), typeof(long), typeof(long), typeof(Stamp), typeof(long) }),
        ("Processed", new[] { typeof(int), typeof(long), typeof(long), typeof(Stamp), typeof(long) }),
        ("SessionAlive", new[] { typeof(int), typeof(long), typeof(long), typeof(long), typeof(Stamp), typeof(long), typeof(bool) }),
        ("SessionAlive", new[] { typeof(int), typeof(long), typeof(long), typeof(long), typeof(Stamp), typeof(bool) }),
        ("SessionAlive", new[] { typeof(int), typeof(long), typeof(long), typeof(Stamp), typeof(bool) }),
        ("SnapshotComplete", new[] { typeof(int), typeof(long), typeof(long), typeof(long) }),
        ("SnapshotComplete", new[] { typeof(int), typeof(long), typeof(long) }),
        ("RecoveryDiscarded", new[] { typeof(int), typeof(long), typeof(long), typeof(bool) }),
        ("RecoveryDiscarded", new[] { typeof(int), typeof(long), typeof(long) }),
        ("DiscardedAtClose", new[] { typeof(long), typeof(long) }),
        ("ProducerDisabled", new[] { typeof(long), typeof(long), typeof(Stamp) }),
        ("ProducerEnabled", new[] { typeof(long), typeof(long), typeof(Stamp) }),
        ("StateEpoch", new[] { typeof(long) }),
        ("ProducerDisabled", new[] { typeof(long) }),
        ("ProducerEnabled", new[] { typeof(long) }),
        ("Answered", new[] { typeof(long), typeof(RequestOutcome) }),
        ("RecoverEvent", new[] { typeof(long), typeof(URN), typeof(bool), typeof(TaskCompletionSource<long?>) }),
        ("PendingCompletions", Type.EmptyTypes),
        ("Tick", Type.EmptyTypes),
        ("Edge", new[] { typeof(long) }),
        ("PublishResumePoints", Type.EmptyTypes),
        ("InFlight", new[] { typeof(long) }),
        ("Lagging", new[] { typeof(int) }),
        ("ResetBackoffLeft", new[] { typeof(int) }),
        ("InFlightRecovery", new[] { typeof(long) }),
        ("Checkpoint", new[] { typeof(int), typeof(long) }),
        ("Refused", new[] { typeof(long) }),
        ("OffsetsKept", new[] { typeof(long) }),
        ("GapFrom", new[] { typeof(int), typeof(long) }),
        ("GapRepeat", new[] { typeof(int), typeof(long) }),
        ("GapDropped", new[] { typeof(int), typeof(long) }),
        ("LateFrom", new[] { typeof(int), typeof(long) }),
        ("LateRepeat", new[] { typeof(int), typeof(long) }),
        ("GenuinelyLate", new[] { typeof(int), typeof(long) }),
        ("DelayGapOnly", new[] { typeof(int), typeof(long) }),
        ("DelayGap", new[] { typeof(int), typeof(long) }),
        ("Delayed", new[] { typeof(long) }),
        ("DelayNotBefore", new[] { typeof(long) }),
        ("ReplayEpisodes", new[] { typeof(int) })
    };

    private static readonly (string Name, Type[] Parameters)[] NotYet =
    {
        ("Closing", Type.EmptyTypes),
        ("ClosingBegun", Type.EmptyTypes),
        ("QuietLanesAtClose", Type.EmptyTypes),
        ("SampleAtClose", new[] { typeof(int), typeof(long), typeof(long), typeof(Stamp), typeof(long), typeof(long) }),
        ("QuietStartsWithAlive", new[] { typeof(long), typeof(long), typeof(IDictionary<long, long>) }),
        ("LostAtClose", new[] { typeof(int), typeof(IDictionary<long, long>) }),
        ("ConnectionLostAtClose", new[] { typeof(IDictionary<long, long>) }),
        ("UnhandledAtClose", new[] { typeof(IDictionary<long, long>) }),
        ("Close", Type.EmptyTypes),
        ("ConnectionDown", Type.EmptyTypes),
        ("ChannelLost", new[] { typeof(int), typeof(long) }),
        ("ChannelLost", new[] { typeof(int) }),
        ("ChannelReopened", new[] { typeof(int), typeof(long) }),
        ("ChannelReopened", new[] { typeof(int) }),
        ("ResetDone", new[] { typeof(int), typeof(long), typeof(bool), typeof(long), typeof(long) }),
        ("ResetDone", new[] { typeof(int), typeof(long), typeof(bool) }),
        ("ClockSeen", new[] { typeof(long), typeof(long), typeof(long), typeof(Stamp), typeof(long) }),
        ("RecoveryDiscarded", new[] { typeof(int), typeof(long), typeof(long), typeof(bool) }),
        ("RecoveryDiscarded", new[] { typeof(int), typeof(long), typeof(long) }),
        ("DiscardedAtClose", new[] { typeof(long), typeof(long) }),
        ("ProducerDisabled", new[] { typeof(long), typeof(long), typeof(Stamp) }),
        ("ProducerEnabled", new[] { typeof(long), typeof(long), typeof(Stamp) }),
        ("StateEpoch", new[] { typeof(long) }),
        ("ProducerDisabled", new[] { typeof(long) }),
        ("ProducerEnabled", new[] { typeof(long) }),
        ("RecoverEvent", new[] { typeof(long), typeof(URN), typeof(bool), typeof(TaskCompletionSource<long?>) }),
        ("PendingCompletions", Type.EmptyTypes),
        ("Edge", new[] { typeof(long) }),
        ("Lagging", new[] { typeof(int) }),
        ("ResetBackoffLeft", new[] { typeof(int) }),
        ("Refused", new[] { typeof(long) }),
        ("GapRepeat", new[] { typeof(int), typeof(long) }),
        ("GapDropped", new[] { typeof(int), typeof(long) }),
        ("LateFrom", new[] { typeof(int), typeof(long) }),
        ("LateRepeat", new[] { typeof(int), typeof(long) }),
        ("GenuinelyLate", new[] { typeof(int), typeof(long) }),
        ("DelayGapOnly", new[] { typeof(int), typeof(long) }),
        ("DelayGap", new[] { typeof(int), typeof(long) }),
        ("Delayed", new[] { typeof(long) }),
        ("DelayNotBefore", new[] { typeof(long) }),
        ("ReplayEpisodes", new[] { typeof(int) })
    };

    [Fact]
    public void DeclaredNonPrivateMethodsEqualTheListInBothDirections()
    {
        var actual = DeclaredNonPrivateMethods();

        Assert.Equal(All.Length, actual.Length);
        foreach (var expected in All)
        {
            Assert.Single(actual, method => Matches(expected, method));
        }

        foreach (var method in actual)
        {
            Assert.Contains(All, expected => Matches(expected, method));
        }
    }

    [Fact]
    public void EveryMethodNotWrittenYetThrowsNotImplemented()
    {
        var machine = new Harness().Machine;
        var actual = DeclaredNonPrivateMethods();

        foreach (var expected in NotYet)
        {
            var method = Assert.Single(actual, candidate => Matches(expected, candidate));
            var arguments = method.GetParameters()
                .Select(parameter => parameter.ParameterType.IsValueType
                    ? Activator.CreateInstance(parameter.ParameterType)
                    : null)
                .ToArray();
            var target = method.IsStatic ? null : machine;

            var thrown = Assert.Throws<TargetInvocationException>(() => method.Invoke(target, arguments));
            Assert.IsType<NotImplementedException>(thrown.InnerException);
        }
    }

    [Fact]
    public void PropertiesNotWrittenYetThrowNotImplemented()
    {
        var machine = new Harness().Machine;

        Assert.Throws<NotImplementedException>(() => _ = machine.CompletionCapacity);
        Assert.Throws<NotImplementedException>(() => machine.CompletionCapacity = 1);
    }

    [Fact]
    public void EnabledViewReadsTheProducersStateUntilASetOneReplacesIt()
    {
        var machine = new Harness().Machine;

        Assert.True(machine.EnabledView(1));
        machine.EnabledView = _ => false;
        Assert.False(machine.EnabledView(1));
        machine.EnabledView = _ => true;
        Assert.True(machine.EnabledView(1));
    }

    [Fact]
    public void StartsKeepTheirValuesAscendingAndDeduplicated()
    {
        var none = RecoveryMachine.Starts.None;

        Assert.False(none.FullSnapshot());
        Assert.Equal(long.MaxValue, none.EarliestFrom(1));
        var starts = none.With(5).With(1).With(5).With(3);
        Assert.Equal(1, starts.EarliestFrom(0));
        Assert.Equal(3, starts.EarliestFrom(2));
        Assert.Equal(5, starts.EarliestFrom(4));
        Assert.Equal(long.MaxValue, starts.EarliestFrom(6));
        Assert.False(starts.FullSnapshot());
        Assert.True(starts.With(0).FullSnapshot());
        Assert.Equal(1, starts.With(RecoveryMachine.Starts.Of(2)).EarliestFrom(0));
    }

    [Fact]
    public void StartsKeepTheLatestEightButNeverForgetAFullSnapshot()
    {
        var starts = RecoveryMachine.Starts.None;
        for (long value = 1; value <= 10; value++)
        {
            starts = starts.With(value);
        }

        Assert.Equal(3, starts.EarliestFrom(0));
        Assert.Equal(long.MaxValue, starts.EarliestFrom(11));

        var withFull = RecoveryMachine.Starts.None.With(0);
        for (long value = 1; value <= 10; value++)
        {
            withFull = withFull.With(value);
        }

        Assert.True(withFull.FullSnapshot());
        Assert.Equal(0, withFull.EarliestFrom(0));
        Assert.Equal(4, withFull.EarliestFrom(1));
    }

    [Fact]
    public void ConstantsHaveTheirValues()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), RecoveryMachine.WindowEdgeMargin);
        Assert.Equal(64, RecoveryMachine.MaxOffsetsKept);
        Assert.Equal(1024, RecoveryMachine.MaxPendingCompletions);
        Assert.Equal(long.MaxValue, RecoveryMachine.NewestQueue);
        Assert.Equal(3, RecoveryMachine.DelayRecoveryEvery);
        Assert.Equal(8, RecoveryMachine.MaxJumps);
        Assert.NotNull(RecoveryMachine.Starts.None);
    }

    private static MethodInfo[] DeclaredNonPrivateMethods()
        => typeof(RecoveryMachine)
            .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static |
                        BindingFlags.DeclaredOnly)
            .Where(method => !method.IsPrivate && !method.IsSpecialName)
            .ToArray();

    private static bool Matches((string Name, Type[] Parameters) expected, MethodInfo method)
    {
        if (expected.Name != method.Name)
        {
            return false;
        }

        var parameters = method.GetParameters();
        if (expected.Parameters.Length != parameters.Length)
        {
            return false;
        }

        for (var i = 0; i < parameters.Length; i++)
        {
            if (expected.Parameters[i] != parameters[i].ParameterType)
            {
                return false;
            }
        }

        return true;
    }
}
