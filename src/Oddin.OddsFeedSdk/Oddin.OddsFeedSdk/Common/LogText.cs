using System.Text;

namespace Oddin.OddsFeedSdk.Common;

internal static class LogText
{
    internal const int MaxLength = 256;

    /// <summary>
    ///     Makes a value taken from a message safe to put into a line-oriented log: control characters
    ///     (line breaks included) become '?', and a value longer than <see cref="MaxLength" /> is cut and marked.
    /// </summary>
    internal static string Sanitize(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var length = value.Length > MaxLength ? MaxLength : value.Length;
        var builder = new StringBuilder(length + 3);
        for (var i = 0; i < length; i++)
            builder.Append(char.IsControl(value[i]) ? '?' : value[i]);

        if (value.Length > MaxLength)
            builder.Append("...");

        return builder.ToString();
    }
}
