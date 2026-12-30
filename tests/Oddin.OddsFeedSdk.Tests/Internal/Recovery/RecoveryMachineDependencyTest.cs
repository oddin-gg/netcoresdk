using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Xunit;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public class RecoveryMachineDependencyTest
{
    private static readonly IReadOnlyDictionary<Type, string> Stopped = new Dictionary<Type, string>
    {
        [typeof(ProducersType)] = "the producer list keeps its own state and reads its clock",
        [typeof(EventRecoveryStatuses)] = "the statuses store keeps its own clock and map",
        [typeof(FeedClock)] = "the clock wraps the time provider",
        [typeof(RecoveryLog)] = "it only writes; the logger it is given neither blocks nor throws"
    };

    [Fact]
    public void TheStateMachineCallsNothingThatBlocks()
    {
        var result = DependencyWalker.Walk(typeof(RecoveryMachine), Stopped);

        Assert.Contains(typeof(RecoveryMachine), result.WalkedTypes);
        Assert.Contains(typeof(RecoveryMachine.Starts), result.WalkedTypes);
        AssertNoViolation(result);
    }

    [Fact]
    public void TheStateMachineReadsNoClockButTheFeedClocksTwoSides()
    {
        var result = DependencyWalker.Walk(typeof(RecoveryMachine), Stopped);

        Assert.Contains(typeof(FeedClock), result.ReachedStopped);
        AssertNoViolation(result);
    }

    /// <summary>Names every violation: a collection assertion cuts the texts short.</summary>
    private static void AssertNoViolation(DependencyWalkResult result)
        => Assert.True(result.Violations.Count == 0, string.Join(" | ", result.Violations.Distinct()));

    [Theory]
    [InlineData(typeof(OffendingLock), "System.Threading.Monitor.Enter")]
    [InlineData(typeof(OffendingLambda), "b__")]
    [InlineData(typeof(OffendingLambda), "System.Console.WriteLine")]
    [InlineData(typeof(OffendingCapturingLambda), "b__")]
    [InlineData(typeof(OffendingCapturingLambda), "System.Console.WriteLine")]
    [InlineData(typeof(OffendingLocalFunction), "g__Local")]
    [InlineData(typeof(OffendingLocalFunction), "System.Console.WriteLine")]
    [InlineData(typeof(OffendingAsync), "AsyncStateMachine")]
    [InlineData(typeof(OffendingGenericMethod), "System.Threading.Tasks.Task.Run")]
    [InlineData(typeof(OffendingResult), ".Result")]
    [InlineData(typeof(OffendingWait), "System.Threading.Tasks.Task.Wait")]
    [InlineData(typeof(OffendingNow), "System.DateTimeOffset.Now")]
    [InlineData(typeof(OffendingNow), "System.DateTimeOffset.UtcNow")]
    [InlineData(typeof(OffendingField), "has field of forbidden type System.IO.Stream")]
    [InlineData(typeof(OffendingProperty), "has property of forbidden type System.IO.Stream")]
    [InlineData(typeof(OffendingReturn), "returns forbidden type System.IO.Stream")]
    [InlineData(typeof(OffendingParameter), "takes forbidden type System.IO.Stream")]
    [InlineData(typeof(OffendingConstraint<>), "constrains to forbidden type System.IO.Stream")]
    [InlineData(typeof(OffendingMethodConstraint), "constrains to forbidden type System.IO.Stream")]
    [InlineData(typeof(OffendingMemberInfo), "System.Reflection.MemberInfo.DeclaringType")]
    [InlineData(typeof(OffendingStaticConstructor), "OffendingStaticConstructor..cctor")]
    [InlineData(typeof(OffendingStaticConstructor), "System.Console.WriteLine")]
    [InlineData(typeof(OffendingMethodGroup), "System.Threading.Monitor.Enter")]
    [InlineData(typeof(OffendingSecondClassRoot), "OffendingSecondClass.Help")]
    [InlineData(typeof(OffendingSecondClassRoot), "System.Console.WriteLine")]
    [InlineData(typeof(OffendingSynchronized), "MethodImplOptions.Synchronized")]
    [InlineData(typeof(OffendingInterface), "implements forbidden type System.Threading.IThreadPoolWorkItem")]
    [InlineData(typeof(OffendingBase), "inherits forbidden type System.IO.MemoryStream")]
    [InlineData(typeof(OffendingCast), "uses forbidden type System.IO.Stream")]
    [InlineData(typeof(OffendingToken), "uses forbidden type System.IO.Stream")]
    [InlineData(typeof(OffendingElementType), "has field of forbidden type System.TimeProvider")]
    [InlineData(typeof(OffendingGenericArgument), "uses forbidden type System.IO.Stream")]
    [InlineData(typeof(OffendingTypeSpec), "uses forbidden type System.IO.Stream")]
    [InlineData(typeof(OffendingLocal), "has local of forbidden type System.IO.Stream")]
    [InlineData(typeof(OffendingCatch), "catches forbidden type System.IO.IOException")]
    [InlineData(typeof(OffendingExternalField), "System.Net.IPAddress")]
    [InlineData(typeof(OffendingVirtualMethodGroup), "ReadLine")]
    [InlineData(typeof(OffendingDateTimeNow), "System.DateTime.Now")]
    [InlineData(typeof(OffendingDateTimeNow), "System.DateTime.UtcNow")]
    [InlineData(typeof(OffendingDateTimeNow), "System.DateTime.Today")]
    [InlineData(typeof(OffendingEnvironment), "System.Environment.TickCount")]
    [InlineData(typeof(OffendingEnvironment), "System.Environment.TickCount64")]
    [InlineData(typeof(OffendingEnvironment), "System.Environment.MachineName")]
    [InlineData(typeof(OffendingRandomShared), "System.Random.Shared")]
    [InlineData(typeof(OffendingGuidNewGuid), "System.Guid.NewGuid")]
    [InlineData(typeof(OffendingGuidNewGuid), "System.Guid.CreateVersion7")]
    [InlineData(typeof(OffendingSynchronizedList), "System.Collections.ArrayList.Synchronized")]
    [InlineData(typeof(OffendingAwaiter), "System.Runtime.CompilerServices.YieldAwaitable.YieldAwaiter.OnCompleted")]
    [InlineData(typeof(OffendingRest), "takes forbidden type Oddin.OddsFeedSdk.Tests.Internal.Rest.IRestFixture")]
    [InlineData(typeof(OffendingTransport), "takes forbidden type Oddin.OddsFeedSdk.Tests.Internal.Amqp.ITransportFixture")]
    [InlineData(typeof(OffendingParallelLinq), "System.Linq.ParallelEnumerable.Range")]
    [InlineData(typeof(OffendingDefaultMethod), "IOffendingDefaultMethod.Call calls System.Console.WriteLine")]
    [InlineData(typeof(OffendingStaticInterfaceMethod), "IOffendingStaticMethod.Call calls System.Console.WriteLine")]
    [InlineData(typeof(OffendingBlockingCollection), "System.Collections.Concurrent.BlockingCollection")]
    [InlineData(typeof(OffendingConcurrentDictionary), "System.Collections.Concurrent.ConcurrentDictionary")]
    [InlineData(typeof(OffendingLazy), "System.Lazy")]
    [InlineData(typeof(OffendingProgress), "System.Progress")]
    [InlineData(typeof(OffendingAppDomain), "System.AppDomain")]
    [InlineData(typeof(OffendingActivator), "System.Activator")]
    [InlineData(typeof(OffendingNative), "P/Invoke")]
    [InlineData(typeof(OffendingConsole), "System.Console.WriteLine")]
    [InlineData(typeof(OffendingTimeProvider), "System.TimeProvider")]
    [InlineData(typeof(OffendingThread), "System.Threading.Thread")]
    [InlineData(typeof(OffendingTaskMembers), "System.Threading.Tasks.Task.Delay")]
    [InlineData(typeof(OffendingTaskMembers), "System.Threading.Tasks.Task.GetAwaiter")]
    [InlineData(typeof(OffendingTcsSet), ".SetResult")]
    public void EachOffendingClassIsFound(Type root, string expected)
    {
        var result = DependencyWalker.Walk(root);

        Assert.Contains(
            result.Violations,
            violation => violation.Contains(expected, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(typeof(CleanDependency))]
    [InlineData(typeof(CleanCompilerForms))]
    [InlineData(typeof(CleanMeasured))]
    public void ACleanClassGivesNoViolation(Type root)
    {
        var result = DependencyWalker.Walk(root);

        AssertNoViolation(result);
    }

    [Fact]
    public void WhatImplementsAnInterfaceIsNotWalked()
    {
        var result = DependencyWalker.Walk(typeof(InterfaceUser));

        Assert.Contains(typeof(IOutput), result.WalkedTypes);
        Assert.DoesNotContain(typeof(ConsoleOutput), result.WalkedTypes);

        Assert.Empty(result.Violations);
    }

    [Fact]
    public void AStoppedTypeIsNotWalkedAndCountsAsReached()
    {
        var stopped = new Dictionary<Type, string> { [typeof(StoppedType)] = "fixture" };

        var result = DependencyWalker.Walk(typeof(StopListUser), stopped);

        Assert.Empty(result.Violations);
        Assert.Contains(typeof(StoppedType), result.ReachedStopped);
    }

    [Fact]
    public void AStoppedTypeWithoutTheStopListIsWalked()
    {
        var result = DependencyWalker.Walk(typeof(StopListUser));

        Assert.Contains(
            result.Violations,
            violation => violation.Contains("StoppedType.Help", StringComparison.Ordinal));
    }

    [Fact]
    public void AStopListEntryNeverReachedIsAnError()
    {
        var stopped = new Dictionary<Type, string> { [typeof(StoppedType)] = "fixture" };

        var result = DependencyWalker.Walk(typeof(CleanDependency), stopped);

        Assert.Contains(
            result.Violations,
            violation => violation.Contains(
                "stop-list entry StoppedType was never reached",
                StringComparison.Ordinal));
    }
}
