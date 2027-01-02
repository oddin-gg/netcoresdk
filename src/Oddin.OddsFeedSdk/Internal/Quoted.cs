using System.Text;

namespace Oddin.OddsFeedSdk.Internal;

/// <summary>Text of a message as an error text quotes it: a value may be as long as the message.</summary>
internal static class Quoted
{
    /// <summary>The longest single value.</summary>
    internal const int MaxValueLength = 100;

    /// <summary>The longest text that is not a single value.</summary>
    internal const int MaxTextLength = 512;

    /// <summary>
    /// At most <paramref name="max"/> characters, the last one an ellipsis when it is cut. Control
    /// characters and the line and paragraph separators become <c>?</c>, so a value from the wire
    /// cannot write lines into a log; a value with nothing to replace is returned as it is.
    /// </summary>
    internal static string Short(string text, int max = MaxValueLength)
    {
        bool cut = text.Length > max;
        int length = cut ? max - 1 : text.Length;
        if (cut && length > 0 && char.IsHighSurrogate(text[length - 1]))
            length--;
        bool changed = false;
        for (int i = 0; i < length; i++)
        {
            if (NeedsReplacing(text[i]))
            {
                changed = true;
                break;
            }
        }

        if (!cut && !changed)
            return text;
        var shown = new StringBuilder(length + (cut ? 1 : 0));
        for (int i = 0; i < length; i++)
        {
            char c = text[i];
            shown.Append(NeedsReplacing(c) ? '?' : c);
        }

        if (cut)
            shown.Append('…');
        return shown.ToString();
    }

    /// <summary>
    /// Every control character and the line and paragraph separators become <c>?</c>, the length
    /// unchanged; a text with nothing to replace is returned as it is.
    /// </summary>
    internal static string SingleLine(string text)
    {
        int first = -1;
        for (int i = 0; i < text.Length; i++)
        {
            if (NeedsReplacing(text[i]))
            {
                first = i;
                break;
            }
        }

        if (first < 0)
            return text;
        var shown = new StringBuilder(text.Length);
        shown.Append(text, 0, first);
        for (int i = first; i < text.Length; i++)
        {
            char c = text[i];
            shown.Append(NeedsReplacing(c) ? '?' : c);
        }

        return shown.ToString();
    }

    private static bool NeedsReplacing(char c)
        => char.IsControl(c) || c == '\u2028' || c == '\u2029';
}
