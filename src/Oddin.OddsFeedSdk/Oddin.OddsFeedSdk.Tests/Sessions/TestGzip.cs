using System.IO;
using System.Linq;
using System.IO.Compression;

namespace Oddin.OddsFeedSdk.Tests.Sessions;

internal static class TestGzip
{
    private const int HeaderLength = 10;

    // The framework's member with its header flags replaced and the given bytes (extra field, name,
    // comment, header CRC, as the flags say) put between the 10-byte header and the deflate data.
    internal static byte[] Splice(byte[] member, byte flags, params byte[] afterHeader)
    {
        var header = member[..HeaderLength];
        header[3] = flags;
        return header.Concat(afterHeader).Concat(member[HeaderLength..]).ToArray();
    }

    internal static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, true))
            gzip.Write(data, 0, data.Length);

        return output.ToArray();
    }
}
