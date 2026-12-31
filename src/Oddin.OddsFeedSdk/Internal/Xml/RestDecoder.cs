using System.Xml;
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
        try
        {
            using var stream = new MemoryStream(body, writable: false);
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
            };
            using var reader = XmlReader.Create(stream, settings);
            reader.MoveToContent();
            if (reader.NodeType != XmlNodeType.Element)
                throw new DecodeException("response is not a well-formed API response: no root element");
            var root = reader.LocalName;
            if (!serializer.CanDeserialize(reader))
                throw new DecodeException($"response is not {typeof(T).Name} but {root}");
            var decoded = serializer.Deserialize(reader);
            // The serializer stops at the root's end; whatever follows must be well-formed too.
            while (reader.Read())
            {
            }

            if (decoded is null)
                throw new DecodeException($"nil root element {root}");
            return (T)decoded;
        }
        catch (DecodeException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new DecodeException("response is not a well-formed API response: " + Describe(exception), exception);
        }
    }

    private static string Describe(Exception exception)
    {
        var cause = exception;
        while (cause.InnerException is not null)
            cause = cause.InnerException;
        var message = cause.Message;
        return string.IsNullOrEmpty(message) ? cause.GetType().FullName ?? cause.GetType().Name : message;
    }

    /// <summary>One serializer per type, created once for the process.</summary>
    private static class Serializer<T>
        where T : class
    {
        internal static readonly XmlSerializer Instance = new(typeof(T));
    }
}
