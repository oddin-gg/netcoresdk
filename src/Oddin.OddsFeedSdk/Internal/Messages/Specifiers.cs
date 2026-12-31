using System.Collections;
using Oddin.OddsFeedSdk.Exceptions;

namespace Oddin.OddsFeedSdk.Internal.Messages;

/// <summary>
/// The specifiers of a market: trimmed <c>name=value</c> pairs sorted by name in ordinal order.
/// Read-only and not castable to a writable dictionary.
/// </summary>
internal sealed class Specifiers : IReadOnlyDictionary<string, string>
{
    internal static readonly Specifiers Empty = new([], []);

    private readonly string[] _names;
    private readonly string[] _values;

    private Specifiers(string[] names, string[] values)
    {
        _names = names;
        _values = values;
    }

    public int Count => _names.Length;

    public IEnumerable<string> Keys => Array.AsReadOnly(_names);

    public IEnumerable<string> Values => Array.AsReadOnly(_values);

    public string this[string key] =>
        TryGetValue(key, out var value)
            ? value
            : throw new KeyNotFoundException($"No specifier named {key}.");

    public bool ContainsKey(string key) => IndexOf(key) >= 0;

    public bool TryGetValue(string key, out string value)
    {
        var index = IndexOf(key);
        if (index >= 0)
        {
            value = _values[index];
            return true;
        }

        value = null!;
        return false;
    }

    public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => new Enumerator(_names, _values);

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private int IndexOf(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Array.IndexOf(_names, key);
    }

    private sealed class Enumerator : IEnumerator<KeyValuePair<string, string>>
    {
        private readonly string[] _names;
        private readonly string[] _values;
        private int _index = -1;

        internal Enumerator(string[] names, string[] values)
        {
            _names = names;
            _values = values;
        }

        public KeyValuePair<string, string> Current =>
            _index < 0 || _index >= _names.Length
                ? throw new InvalidOperationException("The enumerator is not on an entry.")
                : new KeyValuePair<string, string>(_names[_index], _values[_index]);

        object IEnumerator.Current => Current;

        public bool MoveNext()
        {
            if (_index < _names.Length)
                _index++;
            return _index < _names.Length;
        }

        public void Reset() => _index = -1;

        public void Dispose()
        {
        }
    }

    internal static Specifiers Parse(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return Empty;

        var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in text.Split('|'))
        {
            // as 1.1.39 split it: an equals sign with nothing on its other side is skipped
            var parts = pair.Split('=', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2)
                throw Bad($"specifier '{Quoted.Short(pair)}' is not a name=value pair");

            var name = parts[0].Trim();
            var value = parts[1].Trim();
            if (name.Length == 0 || value.Length == 0)
                throw Bad($"specifier '{Quoted.Short(pair)}' has an empty name or value");
            if (!sorted.TryAdd(name, value))
                throw Bad($"specifier name '{Quoted.Short(name)}' appears twice");
        }

        var names = new string[sorted.Count];
        var values = new string[sorted.Count];
        var at = 0;
        foreach (var (name, value) in sorted)
        {
            names[at] = name;
            values[at] = value;
            at++;
        }

        return new Specifiers(names, values);
    }

    private static MappingException Bad(string reason) => new(reason, new FormatException(reason));
}
