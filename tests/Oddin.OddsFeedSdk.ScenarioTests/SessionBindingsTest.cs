using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>
/// The routing keys each kind of session binds, and the messages each kind's queue takes from the broker.
/// </summary>
public class SessionBindingsTest : ScenarioTest
{
    private const string Chosen = "od:match:1";
    private const string Other = "od:match:2";

    private const string SnapshotNone = "-.-.-.snapshot_complete.-.-.-.-";
    private const string Snapshot7 = "-.-.-.snapshot_complete.-.-.-.7";
    private const string AliveKey = "-.-.-.alive.#";

    private static readonly string[] AllEventKinds =
    [
        "live hi chosen", "live lo chosen", "live hi other", "live lo other",
        "pre hi chosen", "pre lo chosen", "pre hi other", "pre lo other"
    ];

    private static readonly string[] LiveKinds =
        ["live hi chosen", "live lo chosen", "live hi other", "live lo other"];

    private static readonly string[] PrematchKinds =
        ["pre hi chosen", "pre lo chosen", "pre hi other", "pre lo other"];

    private static readonly string[] HighKinds =
        ["live hi chosen", "live hi other", "pre hi chosen", "pre hi other"];

    private static readonly string[] LowKinds =
        ["live lo chosen", "live lo other", "pre lo chosen", "pre lo other"];

    private static readonly string[] ChosenKinds =
        ["live hi chosen", "live lo chosen", "pre hi chosen", "pre lo chosen"];

    public SessionBindingsTest(FakeBroker broker)
        : base(broker)
    {
    }

    [Theory]
    [InlineData(null)]
    [InlineData(7)]
    public async Task EveryKindTakesExactlyTheMessagesItsKeysSelect(int? nodeId)
    {
        var kinds = Kinds();
        await using var connection = await BrokerClient.ConnectAsync(Broker).OrHang("the connection");
        var consumers = new List<(Kind Kind, QueueConsumer Consumer)>();
        try
        {
            foreach (var kind in kinds)
            {
                var keys = RoutingKeys.ForSession(kind.Interest, nodeId);
                Assert.Equal(kind.KeysFor(nodeId), keys.ToArray());
                var consumer = await BrokerClient.ConsumeAsync(connection, keys)
                    .OrHang($"the queue of {kind.Name}");
                consumers.Add((kind, consumer));
            }

            var published = PublishedMessages().ToList();
            var routingKeys = published.ToDictionary(
                message => message.Label,
                message => FeedMessages.RoutingKey(message.Body, message.Node, message.LowPriority));
            var expectedLabels = kinds.SelectMany(kind => kind.ExpectedFor(nodeId)).ToHashSet();
            foreach (var message in published)
            {
                var publish = expectedLabels.Contains(message.Label)
                    ? Broker.PublishAsync(message.Body, message.Node, message.LowPriority)
                    : Broker.PublishUnroutedAsync(message.Body, message.Node, message.LowPriority);
                await publish.OrHang($"publishing {message.Label}");
            }

            foreach (var (kind, consumer) in consumers)
            {
                var expected = kind.ExpectedFor(nodeId);
                // The last published message is the alive for "-", which every kind takes: once a queue
                // has it, no message it takes is still on its way, so a missing extra cannot hide.
                Assert.Equal("alive -", expected[^1]);
                var received = new List<string>();
                foreach (var label in expected)
                {
                    var message = await consumer.NextAsync($"the message {label} on {kind.Name}");
                    received.Add(message.RoutingKey);
                }

                Assert.Equal(expected.Select(label => routingKeys[label]), received);
            }
        }
        finally
        {
            foreach (var (_, consumer) in consumers)
                await consumer.DisposeAsync();
        }
    }

    /// <summary>
    /// The session kinds with their interests, their keys for both groups, and the messages each queue takes
    /// in publish order. A recovery's completion waits for every kind but the alive-only one: SessionAwaitTest
    /// in the unit tests holds that for the same kinds.
    /// </summary>
    /// <remarks>
    /// A session without a node id binds its event keys and the alives with "#" at the end, so it takes
    /// those of every node, node 7 and node 8 included; its snapshot complete key is the exact one of no
    /// node, so it takes only that one - except the all-messages key, which is broad enough to take the
    /// snapshot completes of node 7 and node 8 too. A session with node id 7 binds its event keys with
    /// both ".7.#" and ".-.#", so it takes those of node 7 and of no node, and the alives of every node
    /// through "-.-.-.alive.#"; its snapshot complete key is the exact one of node 7. The alive-only
    /// session's keys are built from "-.-.-.alive.#", which already ends with "#": its ".-.#" key
    /// matches every alive, as each alive key has a "-" after "alive" before its node, so it takes the
    /// alives of every node too; its snapshot complete key is the exact one of its node.
    /// </remarks>
    private static Kind[] Kinds() =>
    [
        new(
            "all",
            MessageInterest.AllMessages,
            KeysWithoutNode: ["*.*.*.*.*.*.*.#", SnapshotNone, AliveKey],
            KeysWithNode7: ["*.*.*.*.*.*.*.7.#", "*.*.*.*.*.*.*.-.#", Snapshot7, AliveKey],
            WithoutNode:
            [
                .. Block("8", AllEventKinds, snapshot: true, alive: true),
                .. Block("7", AllEventKinds, snapshot: true, alive: true),
                .. Block("-", AllEventKinds, snapshot: true, alive: true)
            ],
            WithNode7:
            [
                .. Block("8", [], snapshot: false, alive: true),
                .. Block("7", AllEventKinds, snapshot: true, alive: true),
                .. Block("-", AllEventKinds, snapshot: true, alive: true)
            ]),
        new(
            "live",
            MessageInterest.LiveMessagesOnly,
            KeysWithoutNode: ["*.*.live.*.*.*.*.#", SnapshotNone, AliveKey],
            KeysWithNode7: ["*.*.live.*.*.*.*.7.#", "*.*.live.*.*.*.*.-.#", Snapshot7, AliveKey],
            WithoutNode:
            [
                .. Block("8", LiveKinds, snapshot: false, alive: true),
                .. Block("7", LiveKinds, snapshot: false, alive: true),
                .. Block("-", LiveKinds, snapshot: true, alive: true)
            ],
            WithNode7:
            [
                .. Block("8", [], snapshot: false, alive: true),
                .. Block("7", LiveKinds, snapshot: true, alive: true),
                .. Block("-", LiveKinds, snapshot: false, alive: true)
            ]),
        new(
            "prematch",
            MessageInterest.PrematchMessagesOnly,
            KeysWithoutNode: ["*.pre.*.*.*.*.*.#", SnapshotNone, AliveKey],
            KeysWithNode7: ["*.pre.*.*.*.*.*.7.#", "*.pre.*.*.*.*.*.-.#", Snapshot7, AliveKey],
            WithoutNode:
            [
                .. Block("8", PrematchKinds, snapshot: false, alive: true),
                .. Block("7", PrematchKinds, snapshot: false, alive: true),
                .. Block("-", PrematchKinds, snapshot: true, alive: true)
            ],
            WithNode7:
            [
                .. Block("8", [], snapshot: false, alive: true),
                .. Block("7", PrematchKinds, snapshot: true, alive: true),
                .. Block("-", PrematchKinds, snapshot: false, alive: true)
            ]),
        new(
            "high priority",
            MessageInterest.HighPriorityMessages,
            KeysWithoutNode: ["hi.*.*.*.*.*.*.#", SnapshotNone, AliveKey],
            KeysWithNode7: ["hi.*.*.*.*.*.*.7.#", "hi.*.*.*.*.*.*.-.#", Snapshot7, AliveKey],
            WithoutNode:
            [
                .. Block("8", HighKinds, snapshot: false, alive: true),
                .. Block("7", HighKinds, snapshot: false, alive: true),
                .. Block("-", HighKinds, snapshot: true, alive: true)
            ],
            WithNode7:
            [
                .. Block("8", [], snapshot: false, alive: true),
                .. Block("7", HighKinds, snapshot: true, alive: true),
                .. Block("-", HighKinds, snapshot: false, alive: true)
            ]),
        // The low priority queue beside the high priority one binds the snapshot complete too, so it gets
        // its own copy right behind the replay its queue took (1.1.39 did not bind it).
        new(
            "low priority",
            MessageInterest.LowPriorityMessages,
            KeysWithoutNode: ["lo.*.*.*.*.*.*.#", SnapshotNone, AliveKey],
            KeysWithNode7: ["lo.*.*.*.*.*.*.7.#", "lo.*.*.*.*.*.*.-.#", Snapshot7, AliveKey],
            WithoutNode:
            [
                .. Block("8", LowKinds, snapshot: false, alive: true),
                .. Block("7", LowKinds, snapshot: false, alive: true),
                .. Block("-", LowKinds, snapshot: true, alive: true)
            ],
            WithNode7:
            [
                .. Block("8", [], snapshot: false, alive: true),
                .. Block("7", LowKinds, snapshot: true, alive: true),
                .. Block("-", LowKinds, snapshot: false, alive: true)
            ]),
        new(
            "specific events",
            MessageInterest.SpecificEventsOnly(new[] { new URN(Chosen) }),
            KeysWithoutNode: ["#.od:match.1.#", SnapshotNone, AliveKey],
            KeysWithNode7: ["#.od:match.1.7.#", "#.od:match.1.-.#", Snapshot7, AliveKey],
            WithoutNode:
            [
                .. Block("8", ChosenKinds, snapshot: false, alive: true),
                .. Block("7", ChosenKinds, snapshot: false, alive: true),
                .. Block("-", ChosenKinds, snapshot: true, alive: true)
            ],
            WithNode7:
            [
                .. Block("8", [], snapshot: false, alive: true),
                .. Block("7", ChosenKinds, snapshot: true, alive: true),
                .. Block("-", ChosenKinds, snapshot: false, alive: true)
            ]),
        new(
            "alive only",
            MessageInterest.SystemAliveOnlyMessages,
            KeysWithoutNode: ["-.-.-.alive.#.#", SnapshotNone],
            KeysWithNode7: ["-.-.-.alive.#.7.#", "-.-.-.alive.#.-.#", Snapshot7],
            WithoutNode:
            [
                .. Block("8", [], snapshot: false, alive: true),
                .. Block("7", [], snapshot: false, alive: true),
                .. Block("-", [], snapshot: true, alive: true)
            ],
            WithNode7:
            [
                .. Block("8", [], snapshot: false, alive: true),
                .. Block("7", [], snapshot: true, alive: true),
                .. Block("-", [], snapshot: false, alive: true)
            ])
    ];

    private static string[] Block(string node, string[] kinds, bool snapshot, bool alive)
    {
        var labels = kinds.Select(kind => $"{kind} {node}").ToList();
        if (snapshot)
            labels.Add($"snapshot complete {node}");
        if (alive)
            labels.Add($"alive {node}");
        return [.. labels];
    }

    private static IEnumerable<PublishedMessage> PublishedMessages()
    {
        // The node 8 block comes first and the no-node block last, so the last published message is the
        // alive for "-", which every kind takes: no queue waits for a message it will never get.
        foreach (var node in new[] { "8", "7", "-" })
        {
            yield return new($"live hi chosen {node}", LiveMessage(Chosen), node, LowPriority: false);
            yield return new($"live lo chosen {node}", LiveMessage(Chosen), node, LowPriority: true);
            yield return new($"live hi other {node}", LiveMessage(Other), node, LowPriority: false);
            yield return new($"live lo other {node}", LiveMessage(Other), node, LowPriority: true);
            yield return new($"pre hi chosen {node}", PrematchMessage(Chosen), node, LowPriority: false);
            yield return new($"pre lo chosen {node}", PrematchMessage(Chosen), node, LowPriority: true);
            yield return new($"pre hi other {node}", PrematchMessage(Other), node, LowPriority: false);
            yield return new($"pre lo other {node}", PrematchMessage(Other), node, LowPriority: true);
            yield return new($"snapshot complete {node}", SnapshotCompleteMessage(), node, LowPriority: false);
            yield return new($"alive {node}", AliveMessage(), node, LowPriority: false);
        }
    }

    private static string LiveMessage(string eventId) =>
        $"<odds_change product=\"2\" event_id=\"{eventId}\" timestamp=\"0\"/>";

    private static string PrematchMessage(string eventId) =>
        $"<odds_change product=\"1\" event_id=\"{eventId}\" timestamp=\"0\"/>";

    private static string SnapshotCompleteMessage() =>
        "<snapshot_complete product=\"1\" timestamp=\"0\"/>";

    private static string AliveMessage() =>
        "<alive product=\"1\" timestamp=\"0\"/>";

    private sealed record PublishedMessage(string Label, string Body, string Node, bool LowPriority);

    private sealed record Kind(
        string Name,
        MessageInterest Interest,
        string[] KeysWithoutNode,
        string[] KeysWithNode7,
        string[] WithoutNode,
        string[] WithNode7)
    {
        public string[] KeysFor(int? nodeId) => nodeId is null ? KeysWithoutNode : KeysWithNode7;

        public string[] ExpectedFor(int? nodeId) => nodeId is null ? WithoutNode : WithNode7;
    }
}
