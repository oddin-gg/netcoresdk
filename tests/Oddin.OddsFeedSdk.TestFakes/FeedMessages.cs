using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;

namespace Oddin.OddsFeedSdk.TestFakes;

/// <summary>The routing key and the stamp the feed would put on a message; pure functions.</summary>
public static class FeedMessages
{
    // Only what may stand before the root comes before it: a timestamp of a child is not the message's.
    private static readonly Regex RootTimestamp = new(
        "\\A((?>(?:\\s|<\\?.*?\\?>|<!--.*?-->)*)<[a-z_]+\\b[^>]*?\\stimestamp\\s*=\\s*[\"'])\\d+([\"'])",
        RegexOptions.CultureInvariant | RegexOptions.Singleline);

    public static string RoutingKey(string message) => RoutingKey(message, "-");

    public static string RoutingKey(string message, int nodeId) =>
        RoutingKey(message, nodeId.ToString(CultureInfo.InvariantCulture));

    public static string RoutingKey(string message, string node, bool lowPriority = false)
    {
        try
        {
            using var text = new StringReader(message);
            using var reader = XmlReader.Create(
                text,
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element)
                    break;
            }
            if (reader.NodeType != XmlNodeType.Element)
                throw new ArgumentException($"not a feed message: {message}");

            var type = reader.LocalName;
            if (type is "alive" or "snapshot_complete")
                return $"-.-.-.{type}.-.-.-.{node}";

            var scope = reader.GetAttribute("product") switch
            {
                "1" => "pre.-",
                "2" => "-.live",
                _ => "-.-",
            };
            var eventId = reader.GetAttribute("event_id");
            var split = eventId?.LastIndexOf(':') ?? -1;
            var eventPart = split < 0 ? "-.-" : eventId![..split] + "." + eventId[(split + 1)..];
            var priority = lowPriority ? "lo" : "hi";
            return $"{priority}.{scope}.{type}.-.{eventPart}.{node}";
        }
        catch (XmlException e)
        {
            throw new ArgumentException($"not a feed message: {message}", e);
        }
    }

    public static string Stamped(string message, long now, TimeSpan skew)
    {
        var match = RootTimestamp.Match(message);
        if (!match.Success)
            return message;
        var timestamp = now + (long)(skew.Ticks / TimeSpan.TicksPerMillisecond);
        return message[..match.Index]
            + match.Groups[1].Value
            + timestamp.ToString(CultureInfo.InvariantCulture)
            + match.Groups[2].Value
            + message[(match.Index + match.Length)..];
    }
}
