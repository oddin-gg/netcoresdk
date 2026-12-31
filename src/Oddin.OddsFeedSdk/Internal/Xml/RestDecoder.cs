using System.Xml.Serialization;

namespace Oddin.OddsFeedSdk.Internal.Xml;

/// <summary>
/// Turns the body of an API response into its XML class: no DTD, no external entity, unknown content
/// skipped. Safe for concurrent use.
/// </summary>
internal static class RestDecoder
{
    /// <summary>The response as <typeparamref name="T"/>; a response of another type fails, as a malformed one does.</summary>
    internal static T Decode<T>(byte[] body)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(body);
        var serializer = Serializer<T>.Instance;
        return (T)XmlDecoder.Decode(body, "response", "API response", (reader, root) =>
        {
            if (!serializer.CanDeserialize(reader))
                throw new DecodeException($"response is not {typeof(T).Name} but {root}");
            return serializer;
        });
    }

    /// <summary>One serializer per type, created once for the process.</summary>
    private static class Serializer<T>
        where T : class
    {
        internal static readonly XmlSerializer Instance = new(typeof(T));
    }
}
