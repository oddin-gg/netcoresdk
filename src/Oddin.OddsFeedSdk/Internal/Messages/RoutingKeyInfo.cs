using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Internal.Messages;

/// <summary>The routing key a feed message arrived with, and the ids read from it.</summary>
internal sealed record RoutingKeyInfo(
    string FullRoutingKey,
    URN? SportId,
    URN? EventId,
    bool IsSystemRoutingKey)
{
    /// <summary>True when the routing key carried both a sport id and an event id.</summary>
    internal bool HasValidURN => SportId is not null && EventId is not null;
}
