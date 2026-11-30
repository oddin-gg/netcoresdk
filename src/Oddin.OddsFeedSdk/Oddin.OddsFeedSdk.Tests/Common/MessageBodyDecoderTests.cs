using System;
using System.IO;
using System.Text;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Tests.Sessions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Common;

public class MessageBodyDecoderTests
{
    private static readonly byte[] Text = Encoding.UTF8.GetBytes("<alive product=\"7\"/>");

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
    public void OtherEncodingsLeaveTheBodyUntouched(string contentEncoding)
    {
        Assert.True(MessageBodyDecoder.TryDecode(Text, contentEncoding, out var decoded));
        Assert.Same(Text, decoded);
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

    [Fact]
    public void BodyWithACorruptedTrailerIsRejected()
    {
        var gzip = TestGzip.Compress(Text);
        gzip[^6] ^= 0xFF;

        Assert.False(MessageBodyDecoder.TryDecode(gzip, "gzip", out _));
    }

    [Fact]
    public void BodyThatIsNotGzipIsRejected()
    {
        Assert.False(MessageBodyDecoder.TryDecode(Text, "gzip", out _));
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
            set => throw new NotSupportedException();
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
