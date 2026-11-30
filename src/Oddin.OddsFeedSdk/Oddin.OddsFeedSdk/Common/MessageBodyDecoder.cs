using System;
using System.IO;
using System.IO.Compression;

namespace Oddin.OddsFeedSdk.Common;

/// <summary>
///     Decodes a message body according to its AMQP content encoding.
/// </summary>
internal static class MessageBodyDecoder
{
    /// <summary>
    ///     The most bytes a gzip-encoded body may decode to. A larger body is rejected, not inflated.
    /// </summary>
    internal const int MaxDecodedBytes = 16 * 1024 * 1024;

    private const string GzipEncoding = "gzip";

    /// <summary>
    ///     Returns the body ready to be read as text. An empty or unknown content encoding leaves the body as it is.
    ///     Returns false when the body is declared gzip but cannot be decoded within the size limit.
    /// </summary>
    internal static bool TryDecode(byte[] body, string contentEncoding, out byte[] decoded) =>
        TryDecode(body, contentEncoding, MaxDecodedBytes, out decoded);

    internal static bool TryDecode(byte[] body, string contentEncoding, int maxDecodedBytes, out byte[] decoded)
    {
        if (body is null || !IsGzip(contentEncoding))
        {
            decoded = body;
            return true;
        }

        using var compressed = new MemoryStream(body, false);
        if (TryDecodeGzip(compressed, maxDecodedBytes, out decoded) && HasIntactTrailer(body, decoded))
            return true;

        decoded = null;
        return false;
    }

    internal static bool TryDecodeGzip(Stream compressed, int maxDecodedBytes, out byte[] decoded)
    {
        try
        {
            using var gzip = new GZipStream(compressed, CompressionMode.Decompress, true);
            using var output = new MemoryStream();
            var buffer = new byte[8192];

            int read;
            while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (output.Length + read > maxDecodedBytes)
                {
                    decoded = null;
                    return false;
                }

                output.Write(buffer, 0, read);
            }

            decoded = output.ToArray();
            return true;
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or IOException)
        {
            decoded = null;
            return false;
        }
    }

    // GZipStream reports a body cut inside the 8-byte trailer as a normal end of data, so the
    // trailer (CRC-32 and size of the decoded data, little-endian) is checked here. A body of
    // several concatenated gzip members has more than one trailer and is not accepted.
    private static bool HasIntactTrailer(byte[] body, byte[] decoded)
    {
        if (body.Length < 18)
            return false;

        var crc = BitConverter.ToUInt32(body, body.Length - 8);
        var size = BitConverter.ToUInt32(body, body.Length - 4);
        if (!BitConverter.IsLittleEndian)
        {
            crc = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(crc);
            size = System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(size);
        }

        return size == (uint)decoded.Length && crc == Crc32(decoded);
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }

        return ~crc;
    }

    private static bool IsGzip(string contentEncoding) =>
        string.Equals(contentEncoding?.Trim(), GzipEncoding, StringComparison.OrdinalIgnoreCase);
}
