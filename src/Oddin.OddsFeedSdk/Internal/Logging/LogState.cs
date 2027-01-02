using System.Collections;

namespace Oddin.OddsFeedSdk.Internal.Logging;

/// <summary>
/// The state of a queued line as the client's logger sees it: the values of the state the formatter
/// got, and the text the formatter gave.
/// </summary>
internal sealed class LogState : IReadOnlyList<KeyValuePair<string, object?>>
{
    private readonly KeyValuePair<string, object?>[] _values;
    private readonly string _text;

    private LogState(KeyValuePair<string, object?>[] values, string text)
    {
        _values = values;
        _text = text;
    }

    public int Count => _values.Length;

    public KeyValuePair<string, object?> this[int index] => _values[index];

    /// <summary>The text of the line, as the formatter gave it.</summary>
    public override string ToString() => _text;

    public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        => ((IEnumerable<KeyValuePair<string, object?>>)_values).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => _values.GetEnumerator();

    /// <summary>
    /// Copies the pairs of <paramref name="state"/> when it is such a list; otherwise the state is
    /// only the text.
    /// </summary>
    internal static LogState Copy<TState>(TState state, string text)
    {
        if (state is IReadOnlyList<KeyValuePair<string, object?>> values)
        {
            var copy = new KeyValuePair<string, object?>[values.Count];
            for (int i = 0; i < copy.Length; i++)
            {
                copy[i] = values[i];
            }

            return new LogState(copy, text);
        }

        return new LogState(new[] { new KeyValuePair<string, object?>("{OriginalFormat}", text) }, text);
    }

    /// <summary>
    /// The same pairs and text with every value and the text masked, and a text kept on one line
    /// without changing its length.
    /// </summary>
    internal LogState Mask(LogMask mask)
    {
        var values = new KeyValuePair<string, object?>[_values.Length];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = new KeyValuePair<string, object?>(_values[i].Key, mask.Value(_values[i].Value));
        }

        return new LogState(values, mask.Text(_text));
    }
}
