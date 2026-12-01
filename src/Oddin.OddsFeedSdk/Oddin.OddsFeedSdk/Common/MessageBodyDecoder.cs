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
    ///     The most bytes (8 MiB) a gzip-encoded body may decode to. A larger body is rejected, not inflated.
    /// </summary>
    internal const int MaxDecodedBytes = 8 * 1024 * 1024;

    private const string GzipEncoding = "gzip";
    private const int TrailerLength = 8;

    // The deflate data is read one byte at a time from this many bytes before the trailer onwards (see
    // TailAwareReadStream). Any value above zero keeps the end-of-member check exact; the value only sets how
    // much of the body goes through the inflater byte by byte, so it stays at a few bytes.
    internal const int TailWindow = 8;

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    /// <summary>
    ///     Returns the body ready to be read as text. An empty or unknown content encoding leaves the body as it is.
    ///     Returns false when the body is declared gzip but cannot be decoded within the size limit.
    /// </summary>
    internal static bool TryDecode(byte[] body, string contentEncoding, out byte[] decoded) =>
        TryDecode(body, contentEncoding, MaxDecodedBytes, out decoded);

    internal static bool TryDecode(byte[] body, string contentEncoding, int maxDecodedBytes, out byte[] decoded) =>
        TryDecode(body, contentEncoding, maxDecodedBytes, out decoded, out _);

    /// <summary>
    ///     As above; when it returns false, <paramref name="failure" /> is a short fixed text that says why. It never
    ///     contains bytes of the body.
    /// </summary>
    internal static bool TryDecode(byte[] body, string contentEncoding, out byte[] decoded, out string failure) =>
        TryDecode(body, contentEncoding, MaxDecodedBytes, out decoded, out failure);

    internal static bool TryDecode(byte[] body, string contentEncoding, int maxDecodedBytes, out byte[] decoded,
        out string failure)
    {
        failure = null;
        if (body is null || !IsGzip(contentEncoding))
        {
            decoded = body;
            return true;
        }

        using var compressed = new MemoryStream(body, false);
        if (!TryDecodeGzip(compressed, maxDecodedBytes, out decoded, out failure))
            return false;

        if (HasIntactTrailer(body, decoded))
            return true;

        decoded = null;
        failure = TrailerMismatch;
        return false;
    }

    /// <summary>
    ///     Inflates a body that has to be exactly one gzip member: a header, the deflate data and an 8-byte trailer,
    ///     with nothing before or after. GZipStream ignores trailing bytes and treats a cut body as complete, so the
    ///     deflate data is read through a stream that tells where it ended (see <see cref="TailAwareReadStream" />).
    ///     The trailer is checked separately.
    /// </summary>
    internal static bool TryDecodeGzip(Stream source, int maxDecodedBytes, out byte[] decoded) =>
        TryDecodeGzip(source, maxDecodedBytes, out decoded, out _);

    internal static bool TryDecodeGzip(Stream source, int maxDecodedBytes, out byte[] decoded, out string failure)
    {
        decoded = null;
        failure = null;
        try
        {
            if (!SkipHeader(source, out failure))
                return false;

            using var inflater = new DeflateStream(new TailAwareReadStream(source), CompressionMode.Decompress, true);
            using var output = new MemoryStream();
            var buffer = new byte[8192];

            int read;
            while ((read = inflater.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (output.Length + read > maxDecodedBytes)
                {
                    failure = OverTheCap;
                    return false;
                }

                output.Write(buffer, 0, read);
            }

            var expectedEnd = source.Length - TrailerLength;
            if (source.Position != expectedEnd)
            {
                failure = source.Position > expectedEnd ? CutBody : BytesAfterTheMember;
                return false;
            }

            decoded = output.ToArray();
            return true;
        }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException or IOException)
        {
            failure = CorruptData;
            return false;
        }
    }

    // The reasons a body is refused: fixed texts for the log, never parts of the body.
    internal const string BadHeader = "the gzip header is invalid or cut";
    internal const string CorruptData = "the deflate data is corrupt";
    internal const string CutBody = "the body ends before the member is complete";
    internal const string BytesAfterTheMember = "bytes follow the member (more than one member or trailing data)";
    internal const string OverTheCap = "the decoded data is over the size limit";
    internal const string TrailerMismatch = "the trailer does not match the decoded data";

    private static bool SkipHeader(Stream source, out string failure)
    {
        failure = BadHeader;
        var start = source.Position;
        var header = new byte[10];
        if (source.Read(header, 0, header.Length) != header.Length)
            return false;

        const int fhcrc = 2, fextra = 4, fname = 8, fcomment = 16, reserved = 0xE0;
        var flags = header[3];
        if (header[0] != 0x1F || header[1] != 0x8B || header[2] != 8 || (flags & reserved) != 0)
            return false;

        if ((flags & fextra) != 0)
        {
            var low = source.ReadByte();
            var high = source.ReadByte();
            if (low < 0 || high < 0)
                return false;

            var length = low | (high << 8);
            if (source.Position + length > source.Length)
                return false;

            source.Position += length;
        }

        if ((flags & fname) != 0 && !SkipZeroTerminated(source))
            return false;

        if ((flags & fcomment) != 0 && !SkipZeroTerminated(source))
            return false;

        if ((flags & fhcrc) != 0 && !HasRightHeaderCrc(source, start))
            return false;

        failure = null;
        return true;
    }

    // The two bytes after the header fields are the low 16 bits of the CRC-32 of all the header bytes before them.
    private static bool HasRightHeaderCrc(Stream source, long start)
    {
        var end = source.Position;
        if (end + 2 > source.Length)
            return false;

        var covered = new byte[end - start];
        source.Position = start;
        if (source.Read(covered, 0, covered.Length) != covered.Length)
            return false;

        var stored = source.ReadByte() | (source.ReadByte() << 8);
        return stored == (Crc32(covered) & 0xFFFF);
    }

    private static bool SkipZeroTerminated(Stream source)
    {
        int b;
        while ((b = source.ReadByte()) > 0)
        {
        }

        return b == 0;
    }

    /// <summary>
    ///     Hands the compressed body to the deflate reader in large pieces, except for the last
    ///     <see cref="TailWindow" /> bytes before the trailer, which go one at a time. The reader never holds input it
    ///     has not used when it asks for the next byte, so once it has finished inside the tail, the source position
    ///     is exactly where the deflate data ended. If it finished while the large pieces were still being handed
    ///     out, the position is short of the trailer, which also tells that something follows the data. Only the
    ///     window itself is read byte by byte, so the cost stays small: the inflater runs once per byte there, which
    ///     is why the window is a few bytes and not a size that most bodies would fit into.
    /// </summary>
    private sealed class TailAwareReadStream : Stream
    {
        private readonly long _bulkEnd;
        private readonly Stream _inner;

        internal TailAwareReadStream(Stream inner)
        {
            _inner = inner;
            _bulkEnd = inner.Length - TrailerLength - TailWindow;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var bulk = _bulkEnd - _inner.Position;
            var take = bulk > 0 ? (int)Math.Min(count, bulk) : Math.Min(count, 1);
            return _inner.Read(buffer, offset, take);
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }


    // The trailer is the CRC-32 and the size of the decoded data, little-endian.
    internal static bool HasIntactTrailer(byte[] body, byte[] decoded)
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

    internal static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);

        return ~crc;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint n = 0; n < table.Length; n++)
        {
            var c = n;
            for (var bit = 0; bit < 8; bit++)
                c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : c >> 1;

            table[n] = c;
        }

        return table;
    }

    private static bool IsGzip(string contentEncoding) =>
        string.Equals(contentEncoding?.Trim(), GzipEncoding, StringComparison.OrdinalIgnoreCase);
}
