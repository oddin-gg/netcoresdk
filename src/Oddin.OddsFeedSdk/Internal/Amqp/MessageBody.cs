namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>What a delivery's body came to: the bytes to read, or none, and why when a gzip body gave none.</summary>
internal readonly record struct MessageBody(byte[]? Body, int Size, string? Refusal)
{
    /// <summary>
    /// The body as the rest of the SDK reads it. One over the maximum message size is refused before
    /// anything is decoded, a gzip one is decoded to at most that size, and any other, an unknown
    /// content encoding included, is the plain body.
    /// </summary>
    /// <remarks>
    /// Whatever else the decode throws is a refusal too, an <see cref="OutOfMemoryException"/> on a
    /// body that decodes to near a large maximum included: it leaves nothing behind but the arrays of
    /// this one decode, which are free once it is unwound.
    /// </remarks>
    internal static MessageBody Read(byte[] body, string? contentEncoding, int maxMessageSize)
        => Read(body, contentEncoding, maxMessageSize, GzipBodies.Decode);

    internal static MessageBody Read(
        byte[] body,
        string? contentEncoding,
        int maxMessageSize,
        Func<byte[], int, byte[]> gzipDecoder)
    {
        if (body.Length > maxMessageSize)
            return new MessageBody(null, body.Length, null);
        if (!GzipBodies.IsGzip(contentEncoding))
            return new MessageBody(body, body.Length, null);
        try
        {
            var decoded = gzipDecoder(body, maxMessageSize);
            return new MessageBody(decoded, decoded.Length, null);
        }
        catch (GzipBodies.Refused refused)
        {
            return new MessageBody(null, body.Length, refused.Message);
        }
        catch (Exception failed)
        {
            return new MessageBody(null, body.Length, GzipBodies.Failed(failed).Message);
        }
    }
}
