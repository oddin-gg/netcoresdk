using System.IO.Compression;
using System.Text;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

public class MessageBodyTests
{
    private const string Broken = "a gzip body that cannot be decoded: ";

    [Fact]
    public void APlainBodyAtTheLimitIsTheSameArrayAndOneByteOverIsRefused()
    {
        var body = Encoding.UTF8.GetBytes("<alive product=\"1\"/>");

        var atLimit = MessageBody.Read(body, null, body.Length);
        Assert.Same(body, atLimit.Body);
        Assert.Equal(body.Length, atLimit.Size);
        Assert.Null(atLimit.Refusal);

        var over = MessageBody.Read(body, null, body.Length - 1);
        Assert.Null(over.Body);
        Assert.Equal(body.Length, over.Size);
        Assert.Null(over.Refusal);
    }

    [Fact]
    public void AGzipBodyAtTheLimitDecodesAndOneByteOverIsRefused()
    {
        var plain = new byte[100_000];
        var gzipped = Gzip(plain);

        var atLimit = MessageBody.Read(gzipped, "gzip", plain.Length);
        Assert.Equal(plain, atLimit.Body);
        Assert.Equal(plain.Length, atLimit.Size);
        Assert.Null(atLimit.Refusal);

        var overBody = Gzip(new byte[plain.Length + 1]);
        var over = MessageBody.Read(overBody, "gzip", plain.Length);
        Assert.Null(over.Body);
        Assert.Equal(overBody.Length, over.Size);
        Assert.Equal(
            "a gzip body that decodes to more than the maximum message size of " + plain.Length + " bytes",
            over.Refusal);
    }

    [Fact]
    public void AGzipBodySmallAsItCameAndTooLargeInflatedIsRefused()
    {
        var plain = new byte[100_000];
        var gzipped = Gzip(plain);
        Assert.True(gzipped.Length < plain.Length);

        var refused = MessageBody.Read(gzipped, "gzip", plain.Length - 1);
        Assert.Null(refused.Body);
        Assert.Equal(gzipped.Length, refused.Size);
        Assert.Equal(
            "a gzip body that decodes to more than the maximum message size of " + (plain.Length - 1) + " bytes",
            refused.Refusal);
    }

    [Fact]
    public void AGzipBodyTooLargeAsItCameIsNotInflated()
    {
        var plain = new byte[1000];
        new Random(1).NextBytes(plain);
        var gzipped = Gzip(plain);
        var max = gzipped.Length - 1;
        Assert.True(plain.Length <= max, "inflated it would fit");

        var inflated = 0;
        byte[] Decode(byte[] body, int limit)
        {
            inflated++;
            return plain;
        }

        var refused = MessageBody.Read(gzipped, "gzip", max, Decode);
        Assert.Null(refused.Body);
        Assert.Equal(gzipped.Length, refused.Size);
        Assert.Null(refused.Refusal);
        Assert.Equal(0, inflated);

        Assert.Same(plain, MessageBody.Read(gzipped, "gzip", gzipped.Length, Decode).Body);
        Assert.Equal(1, inflated);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("identity")]
    [InlineData("deflate")]
    [InlineData("br")]
    [InlineData("gzip, br")]
    [InlineData("x-gzip")]
    [InlineData("gz")]
    public void UnknownEncodingsArePlain(string? contentEncoding)
    {
        var body = Encoding.UTF8.GetBytes("<alive product=\"1\"/>");

        var read = MessageBody.Read(body, contentEncoding, body.Length);
        Assert.Same(body, read.Body);
        Assert.Equal(body.Length, read.Size);
        Assert.Null(read.Refusal);
    }

    [Fact]
    public void EveryRefusalCarriesNoBody()
    {
        var plain = Encoding.UTF8.GetBytes("<alive product=\"1\"/>");
        var gzipped = Gzip(new byte[1000]);
        var notGzip = Encoding.UTF8.GetBytes("not gzip");

        var refusals = new[]
        {
            MessageBody.Read(plain, null, plain.Length - 1),
            MessageBody.Read(gzipped, "gzip", gzipped.Length - 1),
            MessageBody.Read(gzipped, "gzip", 100),
            MessageBody.Read(notGzip, "gzip", 1 << 20),
        };

        Assert.All(refusals, refusal => Assert.Null(refusal.Body));
    }

    [Fact]
    public void ADecodeThatThrowsIsARefusalToo()
    {
        var body = Gzip(Encoding.UTF8.GetBytes("<alive product=\"1\"/>"));

#pragma warning disable CA2201
        var outOfMemory = MessageBody.Read(
            body, "gzip", 1 << 20, (_, _) => throw new OutOfMemoryException());
#pragma warning restore CA2201
        Assert.Null(outOfMemory.Body);
        Assert.Equal(body.Length, outOfMemory.Size);
        Assert.Equal(
            Broken + "its decoding failed with System.OutOfMemoryException",
            outOfMemory.Refusal);

        var other = MessageBody.Read(
            body, "gzip", 1 << 20, (_, _) => throw new InvalidOperationException());
        Assert.Null(other.Body);
        Assert.Equal(body.Length, other.Size);
        Assert.Equal(
            Broken + "its decoding failed with System.InvalidOperationException",
            other.Refusal);
    }

    [Fact]
    public void AnInvalidGzipBodyIsRefusedWithItsReason()
    {
        var body = Encoding.UTF8.GetBytes("not gzip");

        var refused = MessageBody.Read(body, "gzip", 1 << 20);
        Assert.Null(refused.Body);
        Assert.Equal(body.Length, refused.Size);
        Assert.Equal(Broken + "it is not gzip", refused.Refusal);
    }

    private static byte[] Gzip(byte[] plain)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(plain, 0, plain.Length);
        return output.ToArray();
    }
}
