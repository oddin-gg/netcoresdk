using System.Xml.Serialization;
using Oddin.OddsFeedSdk.AMQP.Messages;

namespace Oddin.OddsFeedSdk.Internal.Xml;

/// <summary>
/// The serializers of the feed messages by the name of their root, created together on the first use
/// and once. A creation that fails is not remembered: the next use tries again. Safe for concurrent use.
/// </summary>
internal sealed class FeedSerializers
{
    private readonly Func<IReadOnlyDictionary<string, XmlSerializer>> _create;
    private readonly Lock _gate = new();
    private volatile IReadOnlyDictionary<string, XmlSerializer>? _created;

    internal FeedSerializers(Func<IReadOnlyDictionary<string, XmlSerializer>> create) => _create = create;

    internal void Prepare() => _ = Created();

    internal XmlSerializer For(string root)
        => Created().TryGetValue(root, out var serializer)
            ? serializer
            : throw new DecodeException($"root element {root} is not a feed message");

    internal static IReadOnlyDictionary<string, XmlSerializer> CreateAll()
        => new Dictionary<string, XmlSerializer>(StringComparer.Ordinal)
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
        };

    private IReadOnlyDictionary<string, XmlSerializer> Created()
    {
        if (_created is { } created)
            return created;
        lock (_gate)
            return _created ??= _create();
    }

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
}
