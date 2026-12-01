using System;
using System.Linq;
using System.Text;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Tests.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Common;

// The gzip header is parsed by hand: members are built here by putting header fields in front of
// the deflate data and the trailer the framework produced.
public class GzipMemberTests
{
    private const byte FText = 1, FHCrc = 2, FExtra = 4, FName = 8, FComment = 16;

    private static readonly byte[] Text = Encoding.UTF8.GetBytes("<alive product=\"7\" timestamp=\"1\"/>");
    private static readonly byte[] Member = TestGzip.Compress(Text);

    private static byte[] Extra(params byte[] data) => new[] { (byte)data.Length, (byte)(data.Length >> 8) }.Concat(data).ToArray();

    private static byte[] Zero(string text) => Encoding.ASCII.GetBytes(text).Append((byte)0).ToArray();

    // The header CRC is the low 16 bits of the CRC-32 of every header byte before it, little-endian.
    private static byte[] WithHeaderCrc(byte flags, byte[] fields)
    {
        var covered = Member[..10].Concat(fields).ToArray();
        covered[3] = flags;
        var crc = MessageBodyDecoder.Crc32(covered);
        return fields.Append((byte)crc).Append((byte)(crc >> 8)).ToArray();
    }

    private static byte[] MemberWithHeaderCrc(byte flags, byte[] fields) =>
        TestGzip.Splice(Member, flags, WithHeaderCrc(flags, fields));

    public static TheoryData<string, byte[]> ValidMembers => new()
    {
        { "text flag", TestGzip.Splice(Member, FText) },
        { "extra field", TestGzip.Splice(Member, FExtra, Extra(1, 2, 3, 0, 0, 5)) },
        { "extra field of 255 bytes", TestGzip.Splice(Member, FExtra, Extra(new byte[255])) },
        { "extra field of 256 bytes", TestGzip.Splice(Member, FExtra, Extra(new byte[256])) },
        { "extra field of 300 bytes", TestGzip.Splice(Member, FExtra, Extra(new byte[300])) },
        { "extra field of 65535 bytes", TestGzip.Splice(Member, FExtra, Extra(new byte[65535])) },
        { "empty extra field", TestGzip.Splice(Member, FExtra, Extra()) },
        { "name", TestGzip.Splice(Member, FName, Zero("file.xml")) },
        { "comment", TestGzip.Splice(Member, FComment, Zero("a comment")) },
        { "header crc", MemberWithHeaderCrc(FHCrc, Array.Empty<byte>()) },
        {
            "all four",
            MemberWithHeaderCrc(FExtra | FName | FComment | FHCrc,
                Extra(9, 9).Concat(Zero("file.xml")).Concat(Zero("a comment")).ToArray())
        }
    };

    [Theory]
    [MemberData(nameof(ValidMembers))]
    public void MemberWithOptionalHeaderFieldsDecodesToTheOriginalBytes(string name, byte[] body)
    {
        Assert.True(MessageBodyDecoder.TryDecode(body, "gzip", out var decoded), name);
        Assert.Equal(Text, decoded);
    }

    // The extra field's length is two bytes, low byte first: a length of 256 or more has a non-zero high byte.
    [Fact]
    public void ExtraFieldWhoseHighLengthByteIsMissingIsRejected()
    {
        var body = TestGzip.Splice(Member, FExtra, 0x00)[..11];

        Assert.False(MessageBodyDecoder.TryDecode(body, "gzip", out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void HeaderCrcThatDoesNotMatchIsRejectedWhicheverByteDiffers(int index)
    {
        var fields = WithHeaderCrc(FHCrc, Array.Empty<byte>());
        fields[index] ^= 0x01;

        Assert.False(MessageBodyDecoder.TryDecode(TestGzip.Splice(Member, FHCrc, fields), "gzip", out _));
    }

    [Fact]
    public void HeaderCrcOfOtherHeaderBytesIsRejected()
    {
        // a right CRC for the header as it was before the name was put in: the name makes it wrong
        var crcOfPlainHeader = WithHeaderCrc(FHCrc, Array.Empty<byte>());
        var body = TestGzip.Splice(Member, FHCrc | FName, Zero("file.xml").Concat(crcOfPlainHeader).ToArray());

        Assert.False(MessageBodyDecoder.TryDecode(body, "gzip", out _));
    }

    [Fact]
    public void HeaderCrcThatIsTheHighHalfOfTheCrc32IsRejected()
    {
        var covered = Member[..10];
        covered[3] = FHCrc;
        var crc = MessageBodyDecoder.Crc32(covered);
        Assert.NotEqual(crc & 0xFFFF, crc >> 16);
        var body = TestGzip.Splice(Member, FHCrc, (byte)(crc >> 16), (byte)(crc >> 24));

        Assert.False(MessageBodyDecoder.TryDecode(body, "gzip", out _));
    }

    [Fact]
    public void ExtraFieldLongerThanTheBodyIsRejected()
    {
        Assert.False(MessageBodyDecoder.TryDecode(TestGzip.Splice(Member, FExtra, 0xFF, 0xFF, 1, 2), "gzip", out _));
    }

    [Fact]
    public void ExtraFieldWhoseLengthBytesAreMissingIsRejected()
    {
        var body = TestGzip.Splice(Member, FExtra)[..10];

        Assert.False(MessageBodyDecoder.TryDecode(body, "gzip", out _));
    }

    [Fact]
    public void ExtraFieldWithNoDeflateDataAfterItIsRejected()
    {
        var body = TestGzip.Splice(Member, FExtra, Extra()).Concat(Array.Empty<byte>()).ToArray()[..12];

        Assert.False(MessageBodyDecoder.TryDecode(body, "gzip", out _));
    }

    [Fact]
    public void NameWithoutATerminatorIsRejected()
    {
        // header, then non-zero bytes to the end of the body: no deflate data can follow
        var body = TestGzip.Splice(Member, FName)[..10].Concat(new byte[] { 0x41, 0x42, 0x43 }).ToArray();

        Assert.False(MessageBodyDecoder.TryDecode(body, "gzip", out _));
    }

    [Fact]
    public void CommentWithoutATerminatorIsRejected()
    {
        var body = TestGzip.Splice(Member, FComment)[..10].Concat(new byte[] { 0x41, 0x42, 0x43 }).ToArray();

        Assert.False(MessageBodyDecoder.TryDecode(body, "gzip", out _));
    }

    [Fact]
    public void HeaderCrcCutShortIsRejected()
    {
        var body = TestGzip.Splice(Member, FHCrc)[..10].Concat(new byte[] { 0x12 }).ToArray();

        Assert.False(MessageBodyDecoder.TryDecode(body, "gzip", out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(9)]
    public void CompressionMethodOtherThanDeflateIsRejected(byte method)
    {
        var body = (byte[])Member.Clone();
        body[2] = method;

        Assert.False(MessageBodyDecoder.TryDecode(body, "gzip", out _));
    }

    [Theory]
    [InlineData(0x20)]
    [InlineData(0x40)]
    [InlineData(0x80)]
    public void ReservedFlagBitIsRejected(byte flag)
    {
        Assert.False(MessageBodyDecoder.TryDecode(TestGzip.Splice(Member, flag), "gzip", out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void WrongMagicByteIsRejected(int index)
    {
        var body = (byte[])Member.Clone();
        body[index] ^= 0xFF;

        Assert.False(MessageBodyDecoder.TryDecode(body, "gzip", out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(9)]
    public void BodyShorterThanTheHeaderIsRejected(int length)
    {
        Assert.False(MessageBodyDecoder.TryDecode(Member[..length], "gzip", out _));
    }

    [Fact]
    public void FlippedBytesInTheDeflateDataAreRejectedWithoutAnException()
    {
        var content = Encoding.UTF8.GetBytes(
            string.Concat(Enumerable.Range(0, 400).Select(i => $"<odds id=\"{i * 7919 % 1000}\" v=\"{i * i % 97}\"/>")));
        var member = TestGzip.Compress(content);
        Assert.True(MessageBodyDecoder.TryDecode(member, "gzip", out _));

        var deflateLength = member.Length - 18;
        for (var i = 1; i <= 40; i++)
        {
            var body = (byte[])member.Clone();
            body[10 + deflateLength * i / 41] ^= 0xA5;

            Assert.False(MessageBodyDecoder.TryDecode(body, "gzip", out _), $"flip {i}");
        }
    }

    [Fact]
    public void DeflateDataThatIsStructurallyInvalidIsRejectedWithoutAnException()
    {
        var body = (byte[])Member.Clone();
        body[10] = 0x07; // final block of the reserved type 3: the inflater throws InvalidDataException

        Assert.False(MessageBodyDecoder.TryDecode(body, "gzip", out var decoded));
        Assert.Null(decoded);
    }

    // Seeded pseudo-random bytes hardly compress, so the member is far longer than the window
    // that is read byte by byte at the end.
    private static (byte[] Payload, byte[] Member) LargeMember()
    {
        var payload = new byte[100_000];
        new Random(20240607).NextBytes(payload);
        var member = TestGzip.Compress(payload);
        Assert.True(member.Length > 3 * MessageBodyDecoder.TailWindow,
            $"{member.Length} compressed bytes are not several windows of {MessageBodyDecoder.TailWindow}");
        return (payload, member);
    }

    [Fact]
    public void MemberLongerThanSeveralWindowsDecodesToTheOriginalBytes()
    {
        var (payload, member) = LargeMember();

        Assert.True(MessageBodyDecoder.TryDecode(member, "gzip", out var decoded));
        Assert.Equal(payload, decoded);
    }

    // The deflate data ends 8 bytes before the trailer; the bulk reads stop one window before the end of
    // the body. A suffix of window length puts the end of the data exactly where the bulk reads stop; one
    // byte less or more puts it on either side. A suffix of 8 bytes or more ends in a copy of the member's
    // own trailer; a shorter one is only junk bytes.
    [Theory]
    [InlineData(-MessageBodyDecoder.TailWindow + 1)]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(MessageBodyDecoder.TailWindow)]
    [InlineData(2 * MessageBodyDecoder.TailWindow)]
    public void MemberFollowedBySuffixesAroundTheWindowIsRejected(int offsetFromWindow)
    {
        var (_, member) = LargeMember();
        var trailer = member.Skip(member.Length - 8).ToArray();
        var suffixLength = MessageBodyDecoder.TailWindow + offsetFromWindow;
        var junkLength = suffixLength >= 8 ? suffixLength - 8 : suffixLength;
        var junk = Enumerable.Range(1, junkLength).Select(i => (byte)(i * 13 + 5));
        var suffix = suffixLength >= 8 ? junk.Concat(trailer) : junk;

        Assert.True(suffixLength > 0);
        Assert.False(MessageBodyDecoder.TryDecode(member.Concat(suffix).ToArray(), "gzip", out _),
            $"suffix of {suffixLength} bytes");
    }

    [Fact]
    public void MemberFollowedBySuffixLongerThanTheWindowThatEndsInItsTrailerIsRejected()
    {
        var (_, member) = LargeMember();
        var trailer = member.Skip(member.Length - 8).ToArray();
        var junk = Enumerable.Range(1, 3 * MessageBodyDecoder.TailWindow).Select(i => (byte)(i * 13 + 5));

        Assert.False(MessageBodyDecoder.TryDecode(member.Concat(junk).Concat(trailer).ToArray(), "gzip", out _));
    }
}
