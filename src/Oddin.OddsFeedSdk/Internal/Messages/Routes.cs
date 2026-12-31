using System.Text.RegularExpressions;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Internal.Messages;

/// <summary>
/// Reads the ids out of a routing key: <c>priority.prematch.live.type.sport.eventType.event[.node]</c>,
/// a dash where there is none. A key with neither a sport nor an event, or one of another shape, is a system key.
/// </summary>
internal static partial class Routes
{
    private const string SportPrefix = "od:sport:";
    private const string None = "-";

    private const string RoutePattern =
        @"\A([^.]+)\.([^.]+)\.([^.]+)\.([^.]+)"
        + @"\.(?<sportId>(([0-9]+)|(-)))\.(?<eventType>((([a-z]+):([a-zA-Z_2]+))|(-)))\.(?<eventId>(([0-9]+)|(-)))"
        + @"(\.(?<nodeId>((-?[0-9]+)|(-))))?(\z)";

    [GeneratedRegex(RoutePattern, RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Route();

    internal static RoutingKeyInfo Parse(string route)
    {
        var matcher = Route().Match(route);
        if (!matcher.Success)
            return new RoutingKeyInfo(route, null, null, true);
        var sport = matcher.Groups["sportId"].Value;
        var @event = matcher.Groups["eventId"].Value;
        if (None == sport && None == @event)
            return new RoutingKeyInfo(route, null, null, true);
        var sportId = Urn(SportPrefix + sport);
        var type = matcher.Groups["eventType"].Value;
        var eventId = Urn(type + ":" + @event);
        return new RoutingKeyInfo(route, sportId, eventId, false);
    }

    private static URN? Urn(string id)
        => URN.TryParseUrn(id, out var prefix, out var type, out var value)
            ? new URN(prefix, type, value)
            : null;
}
