using System.IO.Compression;
using System.Text;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

public class GzipBodiesTest
{
    private static readonly byte[] Alive = Encoding.UTF8.GetBytes(
        string.Concat(Enumerable.Repeat("<alive product=\"1\"/>", 50)));

    private const string Broken = "a gzip body that cannot be decoded: ";

    [Theory]
    [InlineData("gzip")]
    [InlineData("GZIP")]
    [InlineData("Gzip")]
    [InlineData(" gzip ")]
    [InlineData("\tgzip\n")]
    public void GzipIsComparedWithoutCaseAndSpaces(string contentEncoding)
    {
        Assert.True(GzipBodies.IsGzip(contentEncoding));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("deflate")]
    [InlineData("br")]
    [InlineData("identity")]
    [InlineData("gzip, br")]
    [InlineData("x-gzip")]
    [InlineData("gz")]
    public void AnythingElseIsThePlainBody(string? contentEncoding)
    {
        Assert.False(GzipBodies.IsGzip(contentEncoding));
    }

    [Fact]
    public void ABodyAtTheLimitIsDecodedAndOneByteOverIsRefused()
    {
        var gzipped = Gzip(Alive);

        Assert.Equal(Alive, GzipBodies.Decode(gzipped, Alive.Length));
        Assert.Equal(Alive, GzipBodies.Decode(gzipped, Alive.Length + 1));
        var refused = Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(gzipped, Alive.Length - 1));
        Assert.Equal(
            "a gzip body that decodes to more than the maximum message size of " + (Alive.Length - 1) + " bytes",
            refused.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(8191)]
    [InlineData(8192)]
    [InlineData(8193)]
    [InlineData(16_384)]
    [InlineData(16_385)]
    [InlineData(32_769)]
    [InlineData(65_537)]
    [InlineData((1 << 20) + 1)]
    public void ABodyOfExactlyTheLimitIsDecodedAndOneByteOverIsRefusedAtEveryStepOfTheBuffer(int limit)
    {
        // the buffer is 8192 bytes, then doubled up to the limit: one above each of its sizes is a limit
        // that falls just past a step
        var plain = new byte[limit];
        new Random(limit).NextBytes(plain);
        var zeros = new byte[limit];

        Assert.Equal(plain, GzipBodies.Decode(Gzip(plain), limit));
        Assert.Equal(zeros, GzipBodies.Decode(Gzip(zeros), limit));
        var refused = Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(Gzip(new byte[limit + 1]), limit));
        Assert.Equal(
            "a gzip body that decodes to more than the maximum message size of " + limit + " bytes",
            refused.Message);
    }

    [Fact]
    public void ABodyOfNothingDecodesToNothing()
    {
        Assert.Empty(GzipBodies.Decode(Gzip(Array.Empty<byte>()), 0));
        Assert.Empty(GzipBodies.Decode(Gzip(Array.Empty<byte>()), 100));
        Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(Gzip(new byte[1]), 0));
    }

    [Fact]
    public void TheDecoderMakesNoMoreThanOneByteOverTheLimitAndReadsLittleOfABodyThatWouldFillTheHeap()
    {
        // 64 MiB of zeros compress to about 64 KiB: it decodes to a thousand times the limit
        var gzipped = Gzip(new byte[64 << 20]);
        var limit = 64 << 10;

        var written = -1;
        var readBytes = -1;
        Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(gzipped, limit, (made, read, _) =>
        {
            written = made;
            readBytes = read;
        }));
        Assert.Equal(limit + 1, written);
        // the inflater takes its input a buffer at a time, so it holds one buffer of the body and not the whole
        Assert.InRange(readBytes, 1, gzipped.Length / 4);
    }

    [Fact]
    public void ABodyAtTheLimitIsMadeInFullAndNotOneByteMore()
    {
        var written = -1;
        var plain = new byte[100_000];
        Assert.Equal(
            plain,
            GzipBodies.Decode(Gzip(plain), plain.Length, (made, _, _) => written = made));
        Assert.Equal(plain.Length, written);
    }

    [Fact]
    public void ABodyOfManyEmptyMembersIsRefusedAndDoesNotOverflowTheStack()
    {
        var member = Gzip(Array.Empty<byte>());
        // the runtime's gzip stream overflows the stack of a thread at a few thousand of these
        var body = new byte[member.Length * 100_000];
        for (var at = 0; at < body.Length; at += member.Length)
            Array.Copy(member, 0, body, at, member.Length);

        var refused = Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(body, 1 << 20));
        Assert.Equal(Broken + "it has more than one member, or bytes after the first", refused.Message);
    }

    [Fact]
    public void ASecondMemberIsRefused()
    {
        var body = Concat(Gzip(Alive), Gzip(Alive));

        var refused = Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(body, 1 << 20));
        Assert.Equal(Broken + "it has more than one member, or bytes after the first", refused.Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(100)]
    public void BytesAfterTheTrailerAreRefused(int extra)
    {
        var body = Concat(Gzip(Alive), new byte[extra]);

        var refused = Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(body, 1 << 20));
        Assert.Equal(Broken + "it has more than one member, or bytes after the first", refused.Message);
    }

    [Fact]
    public void AWrongChecksumIsRefused()
    {
        var body = Gzip(Alive);
        body[^8] ^= 0x01;

        var refused = Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(body, 1 << 20));
        Assert.Equal(Broken + "its checksum does not match", refused.Message);
    }

    [Fact]
    public void AWrongLengthIsRefused()
    {
        var body = Gzip(Alive);
        body[^4] ^= 0x01;

        var refused = Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(body, 1 << 20));
        Assert.Equal(Broken + "its length does not match", refused.Message);
    }

    [Fact]
    public void ABodyThatIsNoGzipIsRefusedWithAReasonThatHoldsNoneOfIt()
    {
        var notGzip = Encoding.UTF8.GetBytes("<alive product=\"1\"/>");
        var refused = Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(notGzip, 1 << 20));
        Assert.Equal(Broken + "it is not gzip", refused.Message);

        var wrongMethod = Gzip(Alive);
        wrongMethod[2] = 7;
        var method = Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(wrongMethod, 1 << 20));
        Assert.Equal(Broken + "its compression method is not deflate", method.Message);
    }

    [Theory]
    [InlineData(0x20)]
    [InlineData(0x40)]
    [InlineData(0x80)]
    [InlineData(0xE0)]
    public void ReservedFlagsAreRefused(int flag)
    {
        var body = WithHeader(0x00, 0, null, null, null);
        body[3] |= (byte)flag;

        var refused = Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(body, 1 << 20));
        Assert.Equal(Broken + "its header sets reserved flags", refused.Message);
    }

    [Theory]
    [InlineData(0x1f, 0x00)]
    [InlineData(0x00, 0x8b)]
    public void AMagicByteWithoutTheOtherIsNotGzip(byte first, byte second)
    {
        var body = new byte[10];
        body[0] = first;
        body[1] = second;

        var refused = Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(body, 1 << 20));
        Assert.Equal(Broken + "it is not gzip", refused.Message);
    }

    [Fact]
    public void ATextFlagIsNoReason()
    {
        Assert.Equal(Alive, GzipBodies.Decode(WithHeader(0x01, 0, null, null, null), 1 << 20));
    }

    [Fact]
    public void EveryOptionalFieldOfTheHeaderIsSkipped()
    {
        var extra = Encoding.UTF8.GetBytes("abc");
        var name = Encoding.UTF8.GetBytes("alive.xml\0");
        var comment = Encoding.UTF8.GetBytes("from the feed\0");

        Assert.Equal(Alive, GzipBodies.Decode(WithHeader(0x04, 0, extra, null, null), 1 << 20));
        Assert.Equal(Alive, GzipBodies.Decode(WithHeader(0x04, 0, Array.Empty<byte>(), null, null), 1 << 20));
        Assert.Equal(Alive, GzipBodies.Decode(WithHeader(0x04, 0, new byte[300], null, null), 1 << 20));
        Assert.Equal(Alive, GzipBodies.Decode(WithHeader(0x08, 0, null, name, null), 1 << 20));
        Assert.Equal(Alive, GzipBodies.Decode(WithHeader(0x10, 0, null, null, comment), 1 << 20));
        Assert.Equal(Alive, GzipBodies.Decode(WithHeader(0x02, 0, null, null, null), 1 << 20));
        Assert.Equal(Alive, GzipBodies.Decode(WithHeader(0x1E, 0, extra, name, comment), 1 << 20));
    }

    [Fact]
    public void AWrongHeaderChecksumIsRefused()
    {
        var body = WithHeader(0x02, 1, null, null, null);

        var refused = Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(body, 1 << 20));
        Assert.Equal(Broken + "its header checksum does not match", refused.Message);
    }

    [Fact]
    public void ABodyCutAtEveryLengthIsRefused()
    {
        var plain = new byte[3000];
        new Random(7).NextBytes(plain);
        var bodies = new[]
        {
            Gzip(Alive),
            Gzip(plain),
            Gzip(Array.Empty<byte>()),
            // the header's optional fields too: a cut inside each of them is one of these lengths
            WithHeader(
                0x1E,
                0,
                Encoding.UTF8.GetBytes("abc"),
                Encoding.UTF8.GetBytes("alive.xml\0"),
                Encoding.UTF8.GetBytes("from the feed\0"))
        };
        var wrong = new List<string>();
        foreach (var body in bodies)
        {
            for (var length = 0; length < body.Length; length++)
            {
                var what = "a body of " + body.Length + " bytes cut to " + length;
                try
                {
                    GzipBodies.Decode(body[..length], 1 << 20);
                    wrong.Add(what + " was decoded");
                }
                catch (GzipBodies.Refused refused)
                {
                    var reason = refused.Message;
                    if (!reason.StartsWith(Broken, StringComparison.Ordinal)
                        || reason.Contains("alive product", StringComparison.Ordinal))
                    {
                        wrong.Add(what + " was refused with " + reason);
                    }
                }
                catch (Exception exception)
                {
                    wrong.Add(what + " threw " + exception.GetType().Name + " " + exception.Message);
                }
            }
        }

        Assert.Empty(wrong);
    }

    [Fact]
    public void ACompleteHeaderWithoutDeflateDataIsRefusedAsEndedEarly()
    {
        var whole = Gzip(Alive);
        var headerOnly = whole[..10];
        var withFields = WithHeader(
            0x1E,
            0,
            new byte[3],
            Encoding.UTF8.GetBytes("a\0"),
            Encoding.UTF8.GetBytes("c\0"));
        withFields = withFields[..(withFields.Length - (whole.Length - 10))];

        Assert.Equal(Broken + "it ends early", RefusedWithin(headerOnly).Message);
        Assert.Equal(Broken + "it ends early", RefusedWithin(withFields).Message);
    }

    [Fact]
    public void DeflateDataCutInsideABlockIsRefusedAsEndedEarly()
    {
        var plain = new byte[3000];
        new Random(11).NextBytes(plain);
        var whole = Gzip(plain);

        // random bytes are stored or coded in one long block: every cut after the header is inside it
        foreach (var data in new[] { 1, 2, 100, 1500, whole.Length - 10 - 9 })
        {
            var cut = whole[..(10 + data)];
            Assert.Equal(Broken + "it ends early", RefusedWithin(cut).Message);
        }
    }

    [Fact]
    public void TheBufferHoldsAtMostTheMaximumOrTheLargestArray()
    {
        var largest = GzipBodies.Largest;
        Assert.Equal(Array.MaxLength, largest);

        Assert.Equal(largest, GzipBodies.Capacity(int.MaxValue, largest));
        Assert.Equal(largest, GzipBodies.Capacity(int.MaxValue - 1, largest));
        Assert.Equal(largest, GzipBodies.Capacity(largest, largest));
        Assert.Equal(largest - 1, GzipBodies.Capacity(largest - 1, largest));
        Assert.Equal(1 << 20, GzipBodies.Capacity(1 << 20, largest));
        Assert.Equal(1, GzipBodies.Capacity(1, largest));
        Assert.Equal(0, GzipBodies.Capacity(0, largest));
    }

    [Fact]
    public void TheBufferGrowsByDoublingFromAStepAndNeverBeyondItsCapacity()
    {
        var largest = GzipBodies.Largest;
        Assert.Equal(8192, GzipBodies.Grown(0, largest));
        Assert.Equal(100, GzipBodies.Grown(0, 100));
        Assert.Equal(1, GzipBodies.Grown(0, 1));
        Assert.Equal(0, GzipBodies.Grown(0, 0));
        Assert.Equal(8192, GzipBodies.Grown(100, 1 << 20));
        Assert.Equal(16_384, GzipBodies.Grown(8192, 1 << 20));
        Assert.Equal(6000, GzipBodies.Grown(5000, 6000));
        Assert.Equal(6000, GzipBodies.Grown(3000, 6000));
        Assert.Equal(1 << 30, GzipBodies.Grown(1 << 29, largest));
        Assert.Equal(largest, GzipBodies.Grown(1 << 30, largest));
        Assert.Equal(largest, GzipBodies.Grown(largest / 2 + 1, largest));
        Assert.Equal(largest, GzipBodies.Grown(largest - 1, largest));
        Assert.Equal(largest, GzipBodies.Grown(largest, largest));

        foreach (var capacity in new[] { 0, 1, 8191, 8192, 8193, 100_000, 1 << 30, largest - 1, largest })
        {
            var size = GzipBodies.Grown(0, capacity);
            var steps = 0;
            while (size < capacity)
            {
                var next = GzipBodies.Grown(size, capacity);
                Assert.True(next > size, $"from {size}, capacity {capacity}");
                size = next;
                steps++;
            }

            Assert.Equal(capacity, size);
            Assert.True(steps < 32, $"capacity {capacity}, after {steps} steps");
        }
    }

    [Fact]
    public void ABodyThatDecodesToMoreThanFitsInOneArrayIsRefusedAndOneThatFitsIsDecoded()
    {
        // the largest array shrunk to 100 bytes, with the maximum message size the largest there is
        var largest = 100;
        var written = -1;

        Assert.Equal(100, GzipBodies.Decode(Gzip(new byte[100]), int.MaxValue, largest, (_, _, _) => { }).Length);
        Assert.Equal(99, GzipBodies.Decode(Gzip(new byte[99]), int.MaxValue, largest, (_, _, _) => { }).Length);
        var over = Gzip(new byte[100_000]);
        var refused = Assert.Throws<GzipBodies.Refused>(
            () => GzipBodies.Decode(over, int.MaxValue, largest, (made, _, _) => written = made));
        Assert.Equal("a gzip body that decodes to more than fits in one array of this runtime", refused.Message);
        Assert.Equal(101, written);
    }

    [Fact]
    public void TheLargestMaximumMessageSizeDecodesABodyOfAnySizeThatFits()
    {
        var plain = new byte[300_000];
        new Random(3).NextBytes(plain);

        Assert.Equal(plain, GzipBodies.Decode(Gzip(plain), int.MaxValue));
        Assert.Equal(Alive, GzipBodies.Decode(Gzip(Alive), int.MaxValue));
        Assert.Empty(GzipBodies.Decode(Gzip(Array.Empty<byte>()), int.MaxValue));
    }

    [Fact]
    public void ATrailerCutShortIsRefusedAsEndedEarly()
    {
        var body = Gzip(Alive);
        for (var length = body.Length - 7; length < body.Length; length++)
        {
            var cut = body[..length];
            var refused = Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(cut, 1 << 20));
            Assert.Equal(Broken + "it ends early", refused.Message);
        }
    }

    [Fact]
    public void TheInflaterIsEndedWhateverTheOutcome()
    {
        Stream? seen = null;
        var plain = new byte[100_000];
        var valid = Gzip(plain);
        var wrongLength = Gzip(plain);
        wrongLength[^4] ^= 0x01;
        var invalid = new byte[32];
        invalid[0] = 0x1f;
        invalid[1] = 0x8b;
        invalid[2] = 8;
        invalid[10] = 0x07;

        GzipBodies.Decode(valid, plain.Length, (_, _, stream) => seen = stream);
        AssertEnded(seen, "decoded");
        seen = null;
        Assert.Throws<GzipBodies.Refused>(
            () => GzipBodies.Decode(valid, plain.Length - 1, (_, _, stream) => seen = stream));
        AssertEnded(seen, "over the limit");
        seen = null;
        Assert.Throws<GzipBodies.Refused>(
            () => GzipBodies.Decode(wrongLength, plain.Length, (_, _, stream) => seen = stream));
        AssertEnded(seen, "wrong length");
        seen = null;
        Assert.Throws<GzipBodies.Refused>(
            () => GzipBodies.Decode(invalid, plain.Length, (_, _, stream) => seen = stream));
        AssertEnded(seen, "invalid data");
    }

    [Fact]
    public void ANameWithoutItsEndIsRefused()
    {
        var body = new byte[] { 0x1f, 0x8b, 8, 0x08, 0, 0, 0, 0, 0, 0, (byte)'a', (byte)'b', (byte)'c' };

        var refused = Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(body, 1 << 20));
        Assert.Equal(Broken + "it ends early", refused.Message);
    }

    [Fact]
    public void AnExtraFieldLongerThanTheBodyIsRefused()
    {
        var body = new byte[] { 0x1f, 0x8b, 8, 0x04, 0, 0, 0, 0, 0, 0, 0xff, 0xff, 1, 2, 3 };

        var refused = Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(body, 1 << 20));
        Assert.Equal(Broken + "it ends early", refused.Message);
    }

    [Fact]
    public void InvalidDeflateDataIsRefused()
    {
        var body = new byte[32];
        body[0] = 0x1f;
        body[1] = 0x8b;
        body[2] = 8;
        // a block of the reserved type 3
        body[10] = 0x07;

        var refused = Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(body, 1 << 20));
        Assert.Equal(Broken + "its deflate data is invalid", refused.Message);
    }

    [Fact]
    public void WhatTheJdksGzipStreamDecodesIsWhatThisDecodesForSingleMemberBodies()
    {
        var random = new Random(20_260_130);
        for (var round = 0; round < 400; round++)
        {
            var plain = new byte[random.Next(round % 10 == 0 ? 300_000 : 5_000)];
            switch (round % 4)
            {
                case 0:
                    random.NextBytes(plain);
                    break;
                case 1:
                    break; // zeros
                case 2:
                    for (var i = 0; i < plain.Length; i++)
                        plain[i] = (byte)('a' + random.Next(4));
                    break;
                default:
                    for (var i = 0; i < plain.Length; i++)
                        plain[i] = (byte)(i % 251 < 200 ? 'x' : random.Next());
                    break;
            }

            var level = random.Next(11) - 1;
            var body = Gzip(plain, CompressionLevelFor(level));

            byte[] runtime;
            using (var input = new GZipStream(new MemoryStream(body, writable: false), CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                input.CopyTo(output);
                runtime = output.ToArray();
            }

            Assert.Equal(plain, runtime);
            Assert.Equal(runtime, GzipBodies.Decode(body, plain.Length));
        }
    }

    [Fact]
    public void Crc32MatchesTheStandardCheckValue()
    {
        Assert.Equal(0xCBF43926u, GzipBodies.Crc32(Encoding.ASCII.GetBytes("123456789")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AMemberFollowedByACopyOfItsTrailerIsRejected(bool largeMember)
    {
        var payload = largeMember
            ? Enumerable.Range(0, 100_000).Select(i => (byte)(i * 31 % 251)).ToArray()
            : Alive;
        var member = Gzip(payload);
        var withCopy = Concat(member, member[^8..]);

        Assert.Equal(payload, GzipBodies.Decode(member, 1 << 20));
        var refused = Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(withCopy, 1 << 20));
        Assert.Equal(Broken + "it has more than one member, or bytes after the first", refused.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASmallMemberAndALargeMemberDecodeToTheOriginalBytes(bool largeMember)
    {
        var payload = largeMember
            ? Enumerable.Range(0, 100_000).Select(i => (byte)(i * 31 % 251)).ToArray()
            : Alive;

        Assert.Equal(payload, GzipBodies.Decode(Gzip(payload), 1 << 20));
    }

    private static GzipBodies.Refused RefusedWithin(byte[] body)
        => Assert.Throws<GzipBodies.Refused>(() => GzipBodies.Decode(body, 1 << 20));

    /// <summary>An ended stream refuses every call: a disposed stream throws ObjectDisposedException.</summary>
    private static void AssertEnded(Stream? stream, string outcome)
    {
        Assert.NotNull(stream);
        Assert.Throws<ObjectDisposedException>(() =>
        {
            var read = stream.Read(new byte[1], 0, 1);
            Assert.Equal(0, read);
        });
    }

    private static CompressionLevel CompressionLevelFor(int level) => level switch
    {
        < 0 => CompressionLevel.Optimal,
        <= 3 => CompressionLevel.Fastest,
        >= 9 => CompressionLevel.SmallestSize,
        _ => CompressionLevel.Optimal,
    };

    /// <summary>A gzip member of the given data, with the header's optional fields as asked.</summary>
    private static byte[] WithHeader(
        int flags,
        int checksumError,
        byte[]? extra,
        byte[]? name,
        byte[]? comment)
    {
        var whole = Gzip(Alive);
        using var output = new MemoryStream();
        output.Write(new byte[] { 0x1f, 0x8b, 8, (byte)flags, 0, 0, 0, 0, 0, 0xff });
        if (extra is not null)
        {
            output.WriteByte((byte)(extra.Length & 0xFF));
            output.WriteByte((byte)(extra.Length >> 8));
            output.Write(extra);
        }

        if (name is not null)
            output.Write(name);
        if (comment is not null)
            output.Write(comment);
        if ((flags & 0x02) != 0)
        {
            var crc = GzipBodies.Crc32(output.ToArray());
            var low = (int)(crc & 0xFFFF) + checksumError;
            output.WriteByte((byte)(low & 0xFF));
            output.WriteByte((byte)((low >> 8) & 0xFF));
        }

        // the deflate data and the trailer of the plain member, after its ten-byte header
        output.Write(whole, 10, whole.Length - 10);
        return output.ToArray();
    }

    private static byte[] Concat(byte[] first, byte[] second)
    {
        var both = new byte[first.Length + second.Length];
        Array.Copy(first, both, first.Length);
        Array.Copy(second, 0, both, first.Length, second.Length);
        return both;
    }

    // A complete member of an empty payload, written out so the tests do not depend on what the encoder
    // of the running framework writes for empty input: the 10-byte header, an empty final fixed-Huffman
    // block (03 00), then the CRC-32 and the size, both zero.
    private static readonly byte[] EmptyMember =
    {
        0x1F, 0x8B, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF,
        0x03, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
    };

    private static byte[] Gzip(byte[] plain, CompressionLevel level = CompressionLevel.Optimal)
    {
        if (plain.Length == 0)
            return (byte[])EmptyMember.Clone();
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, level, leaveOpen: true))
            gzip.Write(plain, 0, plain.Length);
        return output.ToArray();
    }
}
