using System.Globalization;
using System.Text;

namespace Oddin.OddsFeedSdk.Common;

internal static class LogText
{
    internal const int MaxLength = 256;

    /// <summary>
    ///     Makes a value taken from a message safe to put into a line-oriented log: control characters
    ///     and line or paragraph separators become '?', and a value longer than <see cref="MaxLength" /> is cut and marked.
    /// </summary>
    // Control characters, and the Unicode line and paragraph separators (U+2028, U+2029), which
    // char.IsControl does not cover but log viewers and JSON consumers treat as line breaks.
    private static bool IsLineBreaking(char c) =>
        char.IsControl(c)
        || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    internal static string Sanitize(string value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var length = value.Length > MaxLength ? MaxLength : value.Length;
        var builder = new StringBuilder(length + 3);
        for (var i = 0; i < length; i++)
            builder.Append(IsLineBreaking(value[i]) ? '?' : value[i]);

        if (value.Length > MaxLength)
            builder.Append("...");

        return builder.ToString();
    }
}
