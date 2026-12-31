using System.Globalization;
using System.Text;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Internal.Rest;

/// <summary>Encoding for the paths of the API, as the Java SDK writes them.</summary>
internal static class ApiPath
{
    private const string SegmentAsItIs = "-._~!$&'()*+,;=:@";
    private const string QueryValueAsItIs = "-._~!$'()*,;:@";

    /// <summary>
    /// <paramref name="value"/> as one path segment: what a segment may hold as it is, the rest
    /// percent-encoded. An id such as <c>od:match:1</c> is unchanged.
    /// </summary>
    internal static string Segment(string value) => Encode(value, SegmentAsItIs);

    /// <summary>
    /// <paramref name="value"/> as a query parameter's value: as a segment, but without the query's
    /// separators.
    /// </summary>
    internal static string QueryValue(string value) => Encode(value, QueryValueAsItIs);

    /// <summary>A query string; a parameter without a value is left out.</summary>
    internal static string Query(params (string Name, string? Value)[] parameters)
    {
        var query = new StringBuilder();
        foreach (var (name, value) in parameters)
        {
            if (value is null)
                continue;
            query.Append(query.Length == 0 ? '?' : '&')
                .Append(name)
                .Append('=')
                .Append(QueryValue(value));
        }

        return query.ToString();
    }

    /// <summary>A number as a query value, in the invariant culture; null stays null.</summary>
    internal static string? Number(long? value) => value?.ToString(CultureInfo.InvariantCulture);

    /// <summary>A boolean as a query value, <c>true</c> or <c>false</c>; null stays null.</summary>
    internal static string? Boolean(bool? value) => value switch
    {
        null => null,
        true => "true",
        false => "false",
    };

    /// <summary>The path of a producer's snapshot recovery request.</summary>
    internal static string SnapshotRecoveryPath(string producer, long requestId, int? nodeId, long? after) =>
        "/" + Segment(producer) + "/recovery/initiate_request"
        + Query(
            ("request_id", Number(requestId)),
            ("node_id", Number(nodeId)),
            ("after", Number(after)));

    /// <summary>The path of a single event's recovery request, odds or stateful.</summary>
    internal static string EventRecoveryPath(
        string producer,
        URN eventId,
        long requestId,
        int? nodeId,
        bool stateful)
    {
        var kind = stateful ? "/stateful_messages/events/" : "/odds/events/";
        return "/" + Segment(producer) + kind + Segment(eventId.ToString()) + "/initiate_request"
            + Query(
                ("request_id", Number(requestId)),
                ("node_id", Number(nodeId)));
    }

    private static string Encode(string value, string asItIs)
    {
        var path = new StringBuilder(value.Length);
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            var c = (char)b;
            if (char.IsAsciiLetterOrDigit(c) || asItIs.Contains(c))
                path.Append(c);
            else
                path.Append(CultureInfo.InvariantCulture, $"%{b:X2}");
        }

        return path.ToString();
    }
}
