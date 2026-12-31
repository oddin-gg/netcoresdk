using System.Globalization;
using Oddin.OddsFeedSdk.Sessions;

namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>
/// The routing keys a session's queue is bound with: its interest's keys, or one per event for specified
/// matches; with the node id, both the node's own messages and those for every node; the snapshot
/// completions of its node, the low priority session beside a high priority one included (1.1.x left them out
/// there), so that each queue holds its own copy right behind the replay that queue took; and the alives.
/// </summary>
internal static class RoutingKeys
{
    /// <summary>The alives: what the SDK's own alive consumer binds.</summary>
    internal const string Alive = "-.-.-.alive.#";

    private const string SnapshotCompletePrefix = "-.-.-.snapshot_complete.";

    /// <summary>The keys of one session.</summary>
    /// <param name="interest">The session's interest; a specified-matches one already holds one key per event.</param>
    /// <param name="nodeId">The configured node id, if any.</param>
    internal static IReadOnlyList<string> ForSession(MessageInterest interest, int? nodeId)
    {
        var node = nodeId?.ToString(CultureInfo.InvariantCulture);
        var keys = new List<string>();
        foreach (var key in interest.RoutingKeys)
        {
            if (node is null)
            {
                keys.Add(key + ".#");
            }
            else
            {
                keys.Add(key + "." + node + ".#");
                keys.Add(key + ".-.#");
            }
        }

        // the feed writes the node segment as digits only for a node id above 0, else as "-": so for
        // 0 and for a negative id alike
        keys.Add(SnapshotCompletePrefix + "-.-.-." + (nodeId is null || nodeId <= 0 ? "-" : node));
        if (interest != MessageInterest.SystemAliveOnlyMessages)
        {
            keys.Add(Alive);
        }

        return keys.AsReadOnly();
    }

    /// <summary>Whether a delivery with this routing key is a snapshot complete: what ends a recovery's replay on a queue.</summary>
    internal static bool IsSnapshotComplete(string routingKey)
        => routingKey.StartsWith(SnapshotCompletePrefix, StringComparison.Ordinal);
}
