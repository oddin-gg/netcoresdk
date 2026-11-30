using System.IO;
using System.IO.Compression;

namespace Oddin.OddsFeedSdk.Tests.Sessions;

internal static class TestGzip
{
    internal static byte[] Compress(byte[] data)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, true))
            gzip.Write(data, 0, data.Length);

        return output.ToArray();
    }
}
