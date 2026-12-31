using Oddin.OddsFeedSdk.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

/// <summary>The starts a recovery that asks for others again asks from: the earliest go past the limit, a full snapshot never.</summary>
public class StartsTest
{
    private static RecoveryMachine.Starts Of(params long[] starts)
    {
        var all = RecoveryMachine.Starts.None;
        foreach (long start in starts)
        {
            all = all.With(start);
        }

        return all;
    }

    [Fact]
    public void AFullSnapshotIsNotForgottenWhenMoreStartsThanAreKeptAreAdded()
    {
        var starts = Of(0, 1, 2, 3, 4, 5, 6, 7, 8, 9);
        Assert.True(starts.FullSnapshot());
        Assert.Equal(0, starts.EarliestFrom(long.MinValue));
        // eight are kept: the full snapshot and the seven latest, the others went as they leave the window first
        Assert.Equal(3, starts.EarliestFrom(1));
        Assert.Equal(9, starts.EarliestFrom(9));
        Assert.Equal(long.MaxValue, starts.EarliestFrom(10));
    }

    [Fact]
    public void AFullSnapshotAddedToStartsAtTheLimitIsKept()
    {
        var starts = Of(1, 2, 3, 4, 5, 6, 7, 8).With(0);
        Assert.True(starts.FullSnapshot());
        Assert.Equal(2, starts.EarliestFrom(1));
    }

    [Fact]
    public void TheEarliestStartGoesPastTheLimitWhenNoneIsAFullSnapshot()
    {
        var starts = Of(1, 2, 3, 4, 5, 6, 7, 8, 9, 10);
        Assert.False(starts.FullSnapshot());
        Assert.Equal(3, starts.EarliestFrom(long.MinValue));
        Assert.Equal(10, starts.EarliestFrom(10));
    }
}
