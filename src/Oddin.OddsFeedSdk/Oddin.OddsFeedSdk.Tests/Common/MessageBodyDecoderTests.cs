using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Tests.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Common;

public class MessageBodyDecoderTests
{
    private static readonly byte[] Text = Encoding.UTF8.GetBytes("<alive product=\"7\"/>");

    // A complete member of an empty payload, written out so the tests do not depend on what the encoder
    // of the running framework writes for empty input: the 10-byte header, an empty final
    // fixed-Huffman block (03 00), then the CRC-32 and the size, both zero.
    internal static readonly byte[] EmptyMember =
    {
        0x1F, 0x8B, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF,
        0x03, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
    };

    [Fact]
    public void MemberOfAnEmptyPayloadDecodesToZeroBytes()
    {
        Assert.Equal(20, EmptyMember.Length);

        Assert.True(MessageBodyDecoder.TryDecode(EmptyMember, "gzip", out var decoded));
        Assert.NotNull(decoded);
        Assert.Empty(decoded);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    public void EmptyMemberFollowedByBytesIsRejected(int extra)
    {
        Assert.False(MessageBodyDecoder.TryDecode(EmptyMember.Concat(new byte[extra]).ToArray(), "gzip", out _));
    }

    [Fact]
    public void GzipBodyDecodesToTheOriginalBytes()
    {
        Assert.True(MessageBodyDecoder.TryDecode(TestGzip.Compress(Text), "gzip", out var decoded));
        Assert.Equal(Text, decoded);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("identity")]
    [InlineData("deflate")]
    [InlineData("gzip, identity")]
    [InlineData("gzip2")]
    [InlineData("gzipped")]
    [InlineData("identity, gzip")]
    [InlineData("gzip;q=1")]
    public void OtherEncodingsLeaveTheBodyUntouched(string contentEncoding)
    {
        Assert.True(MessageBodyDecoder.TryDecode(Text, contentEncoding, out var decoded));
        Assert.Same(Text, decoded);
    }

    // The cap is written out here, not read from MaxDecodedBytes, so changing the constant fails these.
    [Fact]
    public void DefaultCapAcceptsABodyOfExactly8MiB()
    {
        Assert.True(MessageBodyDecoder.TryDecode(TestGzip.Compress(new byte[8 * 1024 * 1024]), "gzip", out var decoded));
        Assert.Equal(8 * 1024 * 1024, decoded.Length);
    }

    [Fact]
    public void DefaultCapRejectsABodyOf8MiBPlusOneByte()
    {
        Assert.False(MessageBodyDecoder.TryDecode(TestGzip.Compress(new byte[8 * 1024 * 1024 + 1]), "gzip", out var decoded));
        Assert.Null(decoded);
    }

    [Fact]
    public void BodyOfExactlyTheCapDecodes()
    {
        Assert.True(MessageBodyDecoder.TryDecode(TestGzip.Compress(new byte[1000]), "gzip", 1000, out var decoded));
        Assert.Equal(1000, decoded.Length);
    }

    [Fact]
    public void BodyOneByteOverTheCapIsRejected()
    {
        Assert.False(MessageBodyDecoder.TryDecode(TestGzip.Compress(new byte[1001]), "gzip", 1000, out var decoded));
        Assert.Null(decoded);
    }

    [Fact]
    public void DecodingStopsAtTheCapInsteadOfInflatingTheWholeBody()
    {
        var compressed = TestGzip.Compress(new byte[64 * 1024 * 1024]);
        using var counting = new CountingStream(new MemoryStream(compressed));

        Assert.False(MessageBodyDecoder.TryDecodeGzip(counting, 1000, out _));

        Assert.True(counting.BytesRead < compressed.Length / 2,
            $"read {counting.BytesRead} of {compressed.Length} compressed bytes");
    }

    [Fact]
    public void TruncatedBodyIsRejected()
    {
        var gzip = TestGzip.Compress(Text);

        Assert.False(MessageBodyDecoder.TryDecode(gzip[..(gzip.Length - 3)], "gzip", out _));
    }

    [Fact]
    public void BodyCutInsideTheTrailerIsRejected()
    {
        var gzip = TestGzip.Compress(Text);

        for (var cut = 1; cut <= 8; cut++)
            Assert.False(MessageBodyDecoder.TryDecode(gzip[..(gzip.Length - cut)], "gzip", out _), $"cut {cut}");
    }

    // On .NET 6 GZipStream accepts a body cut at any point, so the trailer check is what rejects it.
    [Fact]
    public void GZipStreamAloneAcceptsEveryTruncationOfABody()
    {
        var gzip = TestGzip.Compress(Text);

        for (var cut = 1; cut < gzip.Length; cut++)
        {
            using var stream = new MemoryStream(gzip[..(gzip.Length - cut)]);
            using var framework = new GZipStream(stream, CompressionMode.Decompress);
            using var sink = new MemoryStream();
            framework.CopyTo(sink); // does not throw
        }
    }

    [Fact]
    public void EveryTruncationOfABodyIsRejected()
    {
        var gzip = TestGzip.Compress(Text);

        for (var cut = 1; cut < gzip.Length; cut++)
            Assert.False(MessageBodyDecoder.TryDecode(gzip[..(gzip.Length - cut)], "gzip", out _), $"cut {cut}");
    }

    [Fact]
    public void Crc32MatchesTheStandardCheckValue()
    {
        Assert.Equal(0xCBF43926u, MessageBodyDecoder.Crc32(Encoding.ASCII.GetBytes("123456789")));
    }

    [Fact]
    public void TrailerWithTheRightSizeAndAWrongCrcIsRejected()
    {
        var gzip = TestGzip.Compress(Text);

        Assert.True(MessageBodyDecoder.HasIntactTrailer(gzip, Text));

        var other = (byte[])Text.Clone();
        other[0] ^= 1; // same length, different content, so only the CRC field differs from the trailer

        Assert.False(MessageBodyDecoder.HasIntactTrailer(gzip, other));
    }

    [Fact]
    public void TrailerWithTheRightCrcAndAWrongSizeIsRejected()
    {
        var gzip = TestGzip.Compress(Text);
        gzip[^4] ^= 1; // the size field only; the CRC field still matches the decoded bytes

        Assert.False(MessageBodyDecoder.HasIntactTrailer(gzip, Text));
    }

    [Fact]
    public void BodyWithACorruptedTrailerIsRejected()
    {
        var gzip = TestGzip.Compress(Text);
        gzip[^6] ^= 0xFF;

        Assert.False(MessageBodyDecoder.TryDecode(gzip, "gzip", out _));
    }

    [Fact]
    public void TwoGzipMembersInOneBodyAreRejected()
    {
        var both = TestGzip.Compress(Text).Concat(TestGzip.Compress(Text)).ToArray();

        Assert.False(MessageBodyDecoder.TryDecode(both, "gzip", out _));
    }

    [Fact]
    public void AMemberFollowedByAnEmptyMemberIsRejected()
    {
        var both = TestGzip.Compress(Text).Concat(EmptyMember).ToArray();

        Assert.False(MessageBodyDecoder.TryDecode(both, "gzip", out _));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(8)]
    [InlineData(20)]
    [InlineData(40000)]
    public void AMemberFollowedByGarbageIsRejected(int garbageLength)
    {
        var garbage = Enumerable.Range(1, garbageLength).Select(i => (byte)(i * 7 + 3));

        Assert.False(MessageBodyDecoder.TryDecode(TestGzip.Compress(Text).Concat(garbage).ToArray(), "gzip", out _));
    }

    // Trailing bytes that repeat the member's own trailer would pass a check of the last 8 bytes alone.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMemberFollowedByACopyOfItsTrailerIsRejected(bool largeMember)
    {
        var payload = largeMember ? Enumerable.Range(0, 100_000).Select(i => (byte)(i * 31 % 251)).ToArray() : Text;
        var member = TestGzip.Compress(payload);
        var withCopy = member.Concat(member.Skip(member.Length - 8)).ToArray();

        Assert.True(MessageBodyDecoder.TryDecode(member, "gzip", out var decoded));
        Assert.Equal(payload, decoded);
        Assert.False(MessageBodyDecoder.TryDecode(withCopy, "gzip", out _));
    }

    [Fact]
    public void BodyThatIsNotGzipIsRejected()
    {
        Assert.False(MessageBodyDecoder.TryDecode(Text, "gzip", out _));
    }

    public static TheoryData<string, byte[], string> Refusals()
    {
        var gzip = TestGzip.Compress(Text);
        var large = TestGzip.Compress(Enumerable.Range(0, 400).Select(i => (byte)(i * i % 251)).ToArray());
        var corrupt = (byte[])large.Clone();
        corrupt[10] = 0x07; // final block of the reserved type 3
        var wrongTrailer = (byte[])gzip.Clone();
        wrongTrailer[^6] ^= 0xFF;

        return new TheoryData<string, byte[], string>
        {
            { "not gzip at all", Text, MessageBodyDecoder.BadHeader },
            { "header cut", gzip[..9], MessageBodyDecoder.BadHeader },
            { "cut in the trailer", gzip[..^3], MessageBodyDecoder.CutBody },
            { "cut in the deflate data", large[..(large.Length / 2)], MessageBodyDecoder.CutBody },
            { "corrupt deflate data", corrupt, MessageBodyDecoder.CorruptData },
            { "two members", gzip.Concat(gzip).ToArray(), MessageBodyDecoder.BytesAfterTheMember },
            { "trailing bytes", gzip.Concat(new byte[5]).ToArray(), MessageBodyDecoder.BytesAfterTheMember },
            { "wrong trailer", wrongTrailer, MessageBodyDecoder.TrailerMismatch }
        };
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public void RefusalNamesItsReason(string name, byte[] body, string reason)
    {
        Assert.False(MessageBodyDecoder.TryDecode(body, "gzip", out var decoded, out var failure), name);
        Assert.Null(decoded);
        Assert.Equal(reason, failure);
    }

    [Fact]
    public void BodyOverTheCapNamesTheCapAsItsReason()
    {
        Assert.False(MessageBodyDecoder.TryDecode(TestGzip.Compress(new byte[1001]), "gzip", 1000, out _, out var failure));
        Assert.Equal(MessageBodyDecoder.OverTheCap, failure);
    }

    [Fact]
    public void AcceptedBodyHasNoFailureReason()
    {
        Assert.True(MessageBodyDecoder.TryDecode(TestGzip.Compress(Text), "gzip", out _, out var failure));
        Assert.Null(failure);
    }

    [Fact]
    public void ReasonsAreOneLineAndFixed()
    {
        foreach (var reason in new[]
                 {
                     MessageBodyDecoder.BadHeader, MessageBodyDecoder.CorruptData, MessageBodyDecoder.CutBody,
                     MessageBodyDecoder.BytesAfterTheMember, MessageBodyDecoder.OverTheCap,
                     MessageBodyDecoder.TrailerMismatch
                 })
        {
            Assert.DoesNotContain('\n', reason);
            Assert.DoesNotContain('\r', reason);
            Assert.True(reason.Length < 100, reason);
        }
    }

    private sealed class CountingStream : Stream
    {
        private readonly Stream _inner;

        public CountingStream(Stream inner) => _inner = inner;

        public long BytesRead { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;

        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            BytesRead += read;
            return read;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
