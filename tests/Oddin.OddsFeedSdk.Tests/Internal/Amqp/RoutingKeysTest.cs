using System.Globalization;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>The keys a session binds.</summary>
public class RoutingKeysTest
{
    private static readonly string[] LiveKeys =
        ["*.*.live.*.*.*.*.#", "-.-.-.snapshot_complete.-.-.-.-", "-.-.-.alive.#"];

    private static readonly string[] PrematchNode7Keys =
    [
        "*.pre.*.*.*.*.*.7.#",
        "*.pre.*.*.*.*.*.-.#",
        "-.-.-.snapshot_complete.-.-.-.7",
        "-.-.-.alive.#"
    ];

    private static readonly string[] PrematchNode0Keys =
    [
        "*.pre.*.*.*.*.*.0.#",
        "*.pre.*.*.*.*.*.-.#",
        "-.-.-.snapshot_complete.-.-.-.-",
        "-.-.-.alive.#"
    ];

    private static readonly string[] PrematchNegativeKeys =
    [
        "*.pre.*.*.*.*.*.-3.#",
        "*.pre.*.*.*.*.*.-.#",
        "-.-.-.snapshot_complete.-.-.-.-",
        "-.-.-.alive.#"
    ];

    private static readonly string[] SpecificKeys =
    [
        "#.od:match.1.#",
        "#.od:match.2.#",
        "-.-.-.snapshot_complete.-.-.-.-",
        "-.-.-.alive.#"
    ];

    private static readonly string[] AliveOnlyKeys =
        ["-.-.-.alive.#.#", "-.-.-.snapshot_complete.-.-.-.-"];

    [Fact]
    public void AnInterestBindsItsKeysTheSnapshotCompletionsAndTheAlives()
    {
        Assert.Equal(LiveKeys, RoutingKeys.ForSession(MessageInterest.LiveMessagesOnly, null));
    }

    [Fact]
    public void WithANodeIdItBindsTheNodesOwnMessagesAndThoseForEveryNode()
    {
        Assert.Equal(PrematchNode7Keys, RoutingKeys.ForSession(MessageInterest.PrematchMessagesOnly, 7));
    }

    /// <summary>The feed publishes the snapshot complete of node id 0 with "-", as it does one of no node id (see the negative case below).</summary>
    [Fact]
    public void NodeIdZeroBindsTheSnapshotCompletesOfNoNodeButTheMessagesOfItsOwn()
    {
        Assert.Equal(PrematchNode0Keys, RoutingKeys.ForSession(MessageInterest.PrematchMessagesOnly, 0));
    }

    /// <summary>The feed writes the node segment as digits only for a node id above 0, so "-" is what it sends for a negative one.</summary>
    [Fact]
    public void ANegativeNodeIdBindsTheSnapshotCompletesOfNoNodeToo()
    {
        Assert.Equal(PrematchNegativeKeys, RoutingKeys.ForSession(MessageInterest.PrematchMessagesOnly, -3));
    }

    [Fact]
    public void SpecifiedMatchesBindOneKeyPerEvent()
    {
        var interest = MessageInterest.SpecificEventsOnly(new[]
        {
            new URN("od:match:1"),
            new URN("od:match:2")
        });

        Assert.Equal(SpecificKeys, RoutingKeys.ForSession(interest, null));
    }

    [Fact]
    public void SpecifiedMatchesWithANodeIdBindBothBindingsOfEachEvent()
    {
        var interest = MessageInterest.SpecificEventsOnly(new[]
        {
            new URN("od:match:1"),
            new URN("od:match:2")
        });

        Assert.Equal(
        [
            "#.od:match.1.7.#",
            "#.od:match.1.-.#",
            "#.od:match.2.7.#",
            "#.od:match.2.-.#",
            "-.-.-.snapshot_complete.-.-.-.7",
            "-.-.-.alive.#"
        ], RoutingKeys.ForSession(interest, 7));
    }

    [Fact]
    public void AnAliveSessionDoesNotBindTheAlivesTwice()
    {
        Assert.Equal(AliveOnlyKeys, RoutingKeys.ForSession(MessageInterest.SystemAliveOnlyMessages, null));
    }

    [Fact]
    public void ASnapshotCompleteIsToldByItsRoutingKey()
    {
        Assert.True(RoutingKeys.IsSnapshotComplete("-.-.-.snapshot_complete.-.-.-.-"));
        Assert.True(RoutingKeys.IsSnapshotComplete("-.-.-.snapshot_complete.-.-.-.7"));
        Assert.False(RoutingKeys.IsSnapshotComplete("-.-.-.alive.-.-.-.-"));
        Assert.False(RoutingKeys.IsSnapshotComplete("lo.pre.-.odds_change.-.od.match.1.-"));
    }

    [Fact]
    public void ASnapshotCompleteIsTheStartOfTheKeyAndComparedOrdinally()
    {
        Assert.False(RoutingKeys.IsSnapshotComplete("-.-.-.SNAPSHOT_COMPLETE.-.-.-.-"));
        Assert.False(RoutingKeys.IsSnapshotComplete("x-.-.-.snapshot_complete.-.-.-.-"));
        Assert.False(RoutingKeys.IsSnapshotComplete("-.-.-.snapshot_complete"));
    }

    [Fact]
    public void TheKeysAreReadOnly()
    {
        var keys = RoutingKeys.ForSession(MessageInterest.LiveMessagesOnly, null);

        Assert.True(Assert.IsAssignableFrom<IList<string>>(keys).IsReadOnly);
    }

    [Fact]
    public void ANegativeNodeIdIsWrittenWithTheInvariantCulture()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
            culture.NumberFormat.NegativeSign = "\u2212";
            CultureInfo.CurrentCulture = culture;

            Assert.Equal(PrematchNegativeKeys, RoutingKeys.ForSession(MessageInterest.PrematchMessagesOnly, -3));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }
}
