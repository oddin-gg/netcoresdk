using System.Buffers.Binary;
using System.IO.Compression;

namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>
/// The gzip content encoding of a delivery: a body the broker marked gzip is exactly one gzip
/// member, decoded to at most the maximum message size, never beyond, so a small body cannot grow
/// without a bound. A second member, or anything after the first, is refused: the runtime's gzip
/// stream would read on through concatenated members, and through many empty ones, which fit a body
/// of any size, it recurses until the stack is gone. So the header is read here, the deflate data
/// is inflated in bounded steps, and the trailer is checked.
/// </summary>
internal static class GzipBodies
{
    /// <summary>The AMQP content encoding the feed marks a compressed body with.</summary>
    private const string Gzip = "gzip";

    private const int Header = 10;
    private const int Trailer = 8;
    private const int Fhcrc = 0x02;
    private const int Fextra = 0x04;
    private const int Fname = 0x08;
    private const int Fcomment = 0x10;
    private const int Reserved = 0xE0;
    private const int Step = 8192;
    private const int TailWindow = 8;

    /// <summary>The longest array that can be made: a runtime keeps a few words of an array's header out of it.</summary>
    internal static readonly int Largest = Array.MaxLength;

    /// <summary>A gzip body that cannot be decoded, and why; the reason never holds the body.</summary>
    internal sealed class Refused : Exception
    {
        internal Refused(string reason)
            : base(reason)
        {
        }
    }

    /// <summary>Whether the content encoding names gzip; anything else, an absent one included, is a plain body.</summary>
    internal static bool IsGzip(string? contentEncoding)
        => contentEncoding is not null
           && string.Equals(contentEncoding.Trim(), Gzip, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Decodes <paramref name="body"/> to at most <paramref name="max"/> bytes.
    /// </summary>
    /// <param name="body">The gzip member to decode.</param>
    /// <param name="max">The longest decoded body that is taken.</param>
    /// <exception cref="Refused">When the body is not one whole gzip member, or decodes to more than <paramref name="max"/> bytes.</exception>
    internal static byte[] Decode(byte[] body, int max) => Decode(body, max, Largest, null);

    /// <summary>
    /// As <see cref="Decode(byte[], int)"/>; <paramref name="inflated"/> sees how many bytes were made,
    /// how much of the body was read, and the stream that did it, before the stream is disposed.
    /// </summary>
    internal static byte[] Decode(byte[] body, int max, Action<int, int, Stream>? inflated)
        => Decode(body, max, Largest, inflated);

    /// <summary>
    /// As <see cref="Decode(byte[], int)"/>; <paramref name="largest"/> is the longest array the
    /// decoded body may be held in.
    /// </summary>
    internal static byte[] Decode(byte[] body, int max, int largest, Action<int, int, Stream>? inflated)
    {
        var start = HeaderEnd(body);
        var capacity = Capacity(max, largest);
        var decoded = new byte[Grown(0, capacity)];
        // At the capacity, one byte is made into this: that is more than the limit, or more than fits.
        var probe = new byte[1];
        var length = 0;
        var written = 0;
        var source = new TailAwareReadStream(body, start);
        var deflate = new DeflateStream(source, CompressionMode.Decompress, leaveOpen: true);
        try
        {
            while (true)
            {
                if (length == decoded.Length && length < capacity)
                    Array.Resize(ref decoded, Grown(length, capacity));
                int made;
                try
                {
                    made = length < capacity
                        ? deflate.Read(decoded, length, decoded.Length - length)
                        : deflate.Read(probe, 0, 1);
                }
                catch (InvalidDataException)
                {
                    throw Broken(source.Position == body.Length ? "it ends early" : "its deflate data is invalid");
                }

                written += made;
                if (made > 0 && length >= capacity)
                {
                    throw capacity == max
                        ? new Refused(
                            "a gzip body that decodes to more than the maximum message size of " + max + " bytes")
                        : new Refused("a gzip body that decodes to more than fits in one array of this runtime");
                }

                length += made;
                if (made == 0)
                    break;
            }

            if (length != decoded.Length)
                Array.Resize(ref decoded, length);
            CheckTrailer(body, body.Length - source.Position, decoded);
            return decoded;
        }
        finally
        {
            try
            {
                inflated?.Invoke(written, (int)(source.Position - start), deflate);
            }
            finally
            {
                deflate.Dispose();
            }
        }
    }

    /// <summary>The most the buffer holds: the maximum message size, or the largest array when that is more.</summary>
    internal static int Capacity(int max, int largest) => Math.Min(max, largest);

    /// <summary>
    /// The size the buffer grows to from <paramref name="size"/>, which is full: doubled, from at least
    /// a step, and never beyond the capacity. The sum is a long, which an int would overflow.
    /// </summary>
    internal static int Grown(int size, int capacity)
        => (int)Math.Min(capacity, Math.Max(Step, size * 2L));

    /// <summary>Where the deflate data starts: the header's fixed part and the optional fields it names.</summary>
    private static int HeaderEnd(byte[] body)
    {
        if (body.Length < Header)
            throw Broken(body.Length >= 2 && !Magic(body) ? "it is not gzip" : "it ends early");
        if (!Magic(body))
            throw Broken("it is not gzip");
        if (body[2] != 8)
            throw Broken("its compression method is not deflate");
        var flags = body[3] & 0xFF;
        if ((flags & Reserved) != 0)
            throw Broken("its header sets reserved flags");
        var at = Header;
        if ((flags & Fextra) != 0)
        {
            if (body.Length - at < 2)
                throw Broken("it ends early");
            var extra = LittleEndianShort(body, at);
            at += 2;
            if (body.Length - at < extra)
                throw Broken("it ends early");
            at += extra;
        }

        if ((flags & Fname) != 0)
            at = AfterZero(body, at);
        if ((flags & Fcomment) != 0)
            at = AfterZero(body, at);
        if ((flags & Fhcrc) != 0)
        {
            if (body.Length - at < 2)
                throw Broken("it ends early");
            var crc = Crc32(body.AsSpan(0, at));
            if (LittleEndianShort(body, at) != (int)(crc & 0xFFFF))
                throw Broken("its header checksum does not match");
            at += 2;
        }

        return at;
    }

    private static bool Magic(byte[] body) => body[0] == 0x1f && body[1] == 0x8b;

    private static int AfterZero(byte[] body, int from)
    {
        for (var at = from; at < body.Length; at++)
        {
            if (body[at] == 0)
                return at + 1;
        }

        throw Broken("it ends early");
    }

    /// <summary>The checksum and the length of what was decoded, and nothing after them.</summary>
    private static void CheckTrailer(byte[] body, long remaining, byte[] decoded)
    {
        if (remaining < Trailer)
            throw Broken("it ends early");
        if (remaining > Trailer)
            throw Broken("it has more than one member, or bytes after the first");
        var at = body.Length - Trailer;
        if (LittleEndian(body, at) != Crc32(decoded))
            throw Broken("its checksum does not match");
        if (LittleEndian(body, at + 4) != (uint)decoded.Length)
            throw Broken("its length does not match");
    }

    private static int LittleEndianShort(byte[] body, int at)
        => BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(at, 2));

    private static uint LittleEndian(byte[] body, int at)
        => BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(at, 4));

    /// <summary>The refusal for a decode that failed in a way of its own, an error of the runtime included; names only its class.</summary>
    internal static Refused Failed(Exception failure)
        => Broken("its decoding failed with " + (failure.GetType().FullName ?? failure.GetType().Name));

    private static Refused Broken(string why) => new("a gzip body that cannot be decoded: " + why);

    /// <summary>The CRC-32 of <paramref name="data"/>, as the gzip trailer holds it.</summary>
    internal static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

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

    /// <summary>
    /// Hands the compressed body to the deflate reader in large pieces, except for the last
    /// <see cref="TailWindow"/> bytes before the trailer, which go one at a time. The reader never
    /// holds input it has not used when it asks for the next byte, so once it has finished inside
    /// the tail, the source position is exactly where the deflate data ended. If it finished while
    /// the large pieces were still being handed out, the position is short of the trailer, which
    /// also tells that something follows the data. Only the window itself is read byte by byte, so
    /// the cost stays small: the inflater runs once per byte there, which is why the window is a
    /// few bytes and not a size that most bodies would fit into.
    /// </summary>
    private sealed class TailAwareReadStream : Stream
    {
        private readonly byte[] _body;
        private readonly int _bulkEnd;
        private int _position;

        internal TailAwareReadStream(byte[] body, int start)
        {
            _body = body;
            _position = start;
            _bulkEnd = body.Length - Trailer - TailWindow;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.Length == 0)
                return 0;
            var remaining = _body.Length - _position;
            if (remaining <= 0)
                return 0;
            var take = _position < _bulkEnd ? Math.Min(buffer.Length, _bulkEnd - _position) : 1;
            _body.AsSpan(_position, take).CopyTo(buffer);
            _position += take;
            return take;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
