using System.Xml;
using System.Xml.Serialization;

namespace Oddin.OddsFeedSdk.Internal.Xml;

/// <summary>
/// Turns the body of an XML response or feed message into its generated class: no DTD, no external
/// entity, unknown content skipped. Safe for concurrent use.
/// </summary>
internal static class XmlDecoder
{
    private static readonly XmlReaderSettings Settings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
    };

    /// <summary>
    /// Decodes <paramref name="body"/> into the class its root names. <paramref name="choose"/> picks
    /// the serializer for the root and refuses a root it does not take.
    /// </summary>
    internal static object Decode(
        byte[] body,
        string noun,
        string what,
        Func<XmlReader, string, XmlSerializer> choose)
    {
        ArgumentNullException.ThrowIfNull(body);
        try
        {
            using var stream = new MemoryStream(body, writable: false);
            using var reader = XmlReader.Create(stream, Settings);
            reader.MoveToContent();
            var root = reader.LocalName;
            var serializer = choose(reader, root);
            var decoded = serializer.Deserialize(reader);
            // The serializer stops at the root's end; whatever follows must be well-formed too.
            while (reader.Read())
            {
            }

            if (decoded is null)
                throw new DecodeException($"nil root element {root}");
            return decoded;
        }
        catch (DecodeException)
        {
            throw;
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new DecodeException($"{noun} is not a well-formed {what}: " + Describe(exception), exception);
        }
    }

    internal static string Describe(Exception exception)
    {
        var cause = exception;
        while (cause.InnerException is not null)
            cause = cause.InnerException;
        var message = cause.Message;
        return string.IsNullOrEmpty(message) ? cause.GetType().FullName ?? cause.GetType().Name : message;
    }
}
