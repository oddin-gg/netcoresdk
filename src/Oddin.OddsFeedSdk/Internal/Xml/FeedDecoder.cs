using System.Xml.Serialization;

namespace Oddin.OddsFeedSdk.Internal.Xml;

/// <summary>
/// Turns the body of a feed message into its XML class: no DTD, no external entity, unknown content
/// skipped. Safe for concurrent use.
/// </summary>
internal static class FeedDecoder
{
    private static readonly FeedSerializers Shared = new(FeedSerializers.CreateAll);

    /// <summary>The longest reason of a refusal; it may quote a name or a value of the message.</summary>
    internal const int MaxReasonLength = 512;

    /// <summary>
    /// The feed message as its generated class, chosen by the root element's name. A root of another
    /// name, or one in a namespace, fails, as a malformed body does.
    /// </summary>
    internal static object Decode(byte[] body) => Decode(body, Shared);

    /// <summary>The same with serializers of the caller's own.</summary>
    internal static object Decode(byte[] body, FeedSerializers serializers)
    {
        try
        {
            return XmlDecoder.Decode(body, "message", "feed message", (reader, root) =>
            {
                if (reader.NamespaceURI.Length != 0)
                    throw new DecodeException($"root element {root} is in namespace {reader.NamespaceURI}");
                return serializers.For(root);
            });
        }
        catch (DecodeException refused) when (refused.Message.Length > MaxReasonLength)
        {
            // without the cause, which quotes the same in full
            throw new DecodeException(Quoted.Short(refused.Message, MaxReasonLength));
        }
        catch (OutOfMemoryException failed)
        {
            // this one message is refused, as MessageBody refuses one it has no memory to inflate
            throw new DecodeException($"message could not be decoded: {failed.GetType().FullName}");
        }
    }

    /// <summary>
    /// Creates the nine serializers, so that the first message does not wait for them. May be called
    /// any number of times and from several threads; each serializer is created once per process.
    /// </summary>
    internal static void Prepare() => Shared.Prepare();

    /// <summary>The serializer of the generated class the root names.</summary>
    internal static XmlSerializer SerializerFor(string root) => Shared.For(root);
}
