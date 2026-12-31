using System.Globalization;
using System.Text;

namespace Oddin.OddsFeedSdk.Internal.Rest;

/// <summary>Encoding for the paths of the API, as the Java SDK writes them.</summary>
internal static class ApiPath
{
    private const string SegmentAsItIs = "-._~!$&'()*+,;=:@";

    /// <summary>
    /// <paramref name="value"/> as one path segment: what a segment may hold as it is, the rest
    /// percent-encoded. An id such as <c>od:match:1</c> is unchanged.
    /// </summary>
    internal static string Segment(string value)
    {
        var path = new StringBuilder(value.Length);
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            var c = (char)b;
            if (char.IsAsciiLetterOrDigit(c) || SegmentAsItIs.Contains(c))
                path.Append(c);
            else
                path.Append(CultureInfo.InvariantCulture, $"%{b:X2}");
        }

        return path.ToString();
    }
}
