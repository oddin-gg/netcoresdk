using System.Xml.Serialization;
using Oddin.OddsFeedSdk.AMQP.Messages;

namespace Oddin.OddsFeedSdk.Internal.Xml;

/// <summary>
/// Turns the body of a feed message into its XML class: no DTD, no external entity, unknown content
/// skipped. Safe for concurrent use.
/// </summary>
internal static class FeedDecoder
{
    private static readonly Lazy<Dictionary<string, XmlSerializer>> Serializers = new(() =>
        new Dictionary<string, XmlSerializer>(StringComparer.Ordinal)
        {
            ["alive"] = new(typeof(alive)),
            ["bet_cancel"] = new(typeof(bet_cancel)),
            ["bet_settlement"] = new(typeof(bet_settlement)),
            ["bet_stop"] = new(typeof(bet_stop)),
            ["fixture_change"] = new(typeof(fixture_change)),
            ["odds_change"] = new(typeof(odds_change)),
            ["rollback_bet_cancel"] = WithoutText(typeof(rollback_bet_cancel), typeof(rollback_bet_cancelmarket)),
            ["rollback_bet_settlement"] = WithoutText(typeof(rollback_bet_settlement), typeof(rollback_bet_settlementmarket)),
            ["snapshot_complete"] = new(typeof(snapshot_complete)),
        });

    /// <summary>The longest reason of a refusal; it may quote a name or a value of the message.</summary>
    internal const int MaxReasonLength = 512;

    /// <summary>
    /// The feed message as its generated class, chosen by the root element's name. A root of another
    /// name, or one in a namespace, fails, as a malformed body does.
    /// </summary>
    internal static object Decode(byte[] body)
    {
        try
        {
            return XmlDecoder.Decode(body, "message", "feed message", (reader, root) =>
            {
                if (reader.NamespaceURI.Length != 0)
                    throw new DecodeException($"root element {root} is in namespace {reader.NamespaceURI}");
                return SerializerFor(root);
            });
        }
        catch (DecodeException refused) when (refused.Message.Length > MaxReasonLength)
        {
            // without the cause, which quotes the same in full
            throw new DecodeException(Cut(refused.Message));
        }
    }

    private static string Cut(string reason)
    {
        var length = MaxReasonLength - 1;
        if (char.IsHighSurrogate(reason[length - 1]))
            length--;
        return string.Concat(reason.AsSpan(0, length), "…");
    }

    /// <summary>
    /// Creates the nine serializers, so that the first message does not wait for them. May be called
    /// any number of times and from several threads; each serializer is created once per process.
    /// </summary>
    internal static void Prepare() => _ = Serializers.Value;

    /// <summary>
    /// A serializer that skips the text of a rollback's market. The schema allows one, the feed sends
    /// none and nothing reads it, and the runtime joins it piece by piece: 1 MiB of small CDATA
    /// sections would cost seconds and gigabytes.
    /// </summary>
    private static XmlSerializer WithoutText(Type message, Type market)
    {
        var overrides = new XmlAttributeOverrides();
        overrides.Add(market, nameof(rollback_bet_cancelmarket.Value), new XmlAttributes { XmlIgnore = true });
        return new XmlSerializer(message, overrides);
    }

    /// <summary>The serializer of the generated class the root names.</summary>
    internal static XmlSerializer SerializerFor(string root)
        => Serializers.Value.TryGetValue(root, out var serializer)
            ? serializer
            : throw new DecodeException($"root element {root} is not a feed message");
}
