namespace Oddin.OddsFeedSdk.Internal;

/// <summary>Text of a message as an error text quotes it: a value may be as long as the message.</summary>
internal static class Quoted
{
    /// <summary>The longest single value.</summary>
    internal const int MaxValueLength = 100;

    /// <summary>At most <paramref name="max"/> characters, the last one an ellipsis when it is cut.</summary>
    internal static string Short(string text, int max = MaxValueLength)
    {
        if (text.Length <= max)
            return text;
        var length = max - 1;
        if (char.IsHighSurrogate(text[length - 1]))
            length--;
        return string.Concat(text.AsSpan(0, length), "…");
    }
}
