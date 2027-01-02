namespace Oddin.OddsFeedSdk.Internal.Cache;

/// <summary>
/// A bounded store of values by key: at most <c>maximumSize</c> entries, each dropped <c>age</c> after
/// it was last set - never, for an age of <see cref="Timeout.InfiniteTimeSpan"/> - and the least
/// recently used one dropped when a new key needs room. Not thread-safe; its owner's lock guards it.
/// Every method takes the time on the monotonic clock and first drops what is aged out; no timer
/// runs. <c>Remove</c> and <c>Clear</c> drop entries without telling <c>dropped</c>. It
/// is built from one dictionary of nodes and two hand-linked lists, one by use and one by last set.
/// </summary>
/// <typeparam name="TKey">the type of the key</typeparam>
/// <typeparam name="TValue">the type of the value</typeparam>
internal sealed class BoundedStore<TKey, TValue>
    where TKey : notnull
    where TValue : class
{
    private const long NeverAges = -1;

    private readonly long _maximumSize;
    private readonly long _ageNanos;
    private readonly Action<TKey, TValue, bool>? _dropped;
    private readonly Dictionary<TKey, Node> _nodes = new();
    private Node? _useHead;
    private Node? _useTail;
    private Node? _setHead;
    private Node? _setTail;

    /// <param name="maximumSize">how many entries it holds at most</param>
    /// <param name="age">how long an entry lives after its last <see cref="Set"/></param>
    /// <param name="dropped">
    /// called for an entry that aged out (<c>false</c>) or was dropped for room (<c>true</c>), never
    /// for a replaced one
    /// </param>
    internal BoundedStore(long maximumSize, TimeSpan age, Action<TKey, TValue, bool>? dropped = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumSize);
        if (age != Timeout.InfiniteTimeSpan)
            ArgumentOutOfRangeException.ThrowIfLessThan(age, TimeSpan.Zero);
        _maximumSize = maximumSize;
        _ageNanos = age == Timeout.InfiniteTimeSpan ? NeverAges : checked(age.Ticks * 100L);
        _dropped = dropped;
    }

    /// <summary>The value of the key, counting as a use; null when there is none.</summary>
    internal TValue? Get(TKey key, long now)
    {
        DropAged(now);
        if (!_nodes.TryGetValue(key, out Node? node))
        {
            return null;
        }

        MoveToFrontOfUse(node);
        return node.Value;
    }

    /// <summary>The value of the key, without counting as a use; null when there is none.</summary>
    internal TValue? Peek(TKey key, long now)
    {
        DropAged(now);
        return _nodes.TryGetValue(key, out Node? node) ? node.Value : null;
    }

    /// <summary>
    /// Adds or replaces the value, counting as a use, with its age counted from <paramref name="now"/>.
    /// A new key in a full store drops the least recently used one first. An entry is dropped at
    /// exactly <c>age</c> after its last set, when <c>now - setAt &gt;= age</c>.
    /// </summary>
    internal void Set(TKey key, TValue value, long now)
    {
        DropAged(now);
        if (_nodes.TryGetValue(key, out Node? existing))
        {
            existing.Value = value;
            existing.SetAt = now;
            MoveToFrontOfUse(existing);
            MoveToFrontOfSet(existing);
            return;
        }

        while (_nodes.Count >= _maximumSize && _useTail is not null)
        {
            Node victim = _useTail;
            Remove(victim);
            _dropped?.Invoke(victim.Key, victim.Value, true);
        }

        var node = new Node(key, value, now);
        _nodes.Add(key, node);
        PushFrontOfUse(node);
        PushFrontOfSet(node);
    }

    /// <summary>Drops the key's entry without calling <c>dropped</c>; true when it was there.</summary>
    internal bool Remove(TKey key)
    {
        if (!_nodes.TryGetValue(key, out Node? node))
        {
            return false;
        }

        Remove(node);
        return true;
    }

    /// <summary>Drops every entry without calling <c>dropped</c>.</summary>
    internal void Clear()
    {
        // the tail too, though the next Set replaces it: through it the dropped entries would stay in memory
        _nodes.Clear();
        _useHead = null;
        _useTail = null;
        _setHead = null;
        _setTail = null;
    }

    /// <summary>How many entries it holds now, after dropping what is aged out.</summary>
    internal long Count(long now)
    {
        DropAged(now);
        return _nodes.Count;
    }

    /// <summary>How many entries it holds at most.</summary>
    internal long MaximumSize => _maximumSize;

    /// <summary>The keys it holds now, after dropping what is aged out.</summary>
    internal List<TKey> Keys(long now)
    {
        DropAged(now);
        var keys = new List<TKey>(_nodes.Count);
        for (Node? node = _useHead; node is not null; node = node.NextUse)
        {
            keys.Add(node.Key);
        }

        return keys;
    }

    /// <summary>Drops every entry that has reached its age, oldest set first; under the owner's lock.</summary>
    private void DropAged(long now)
    {
        if (_ageNanos == NeverAges)
        {
            return;
        }

        while (_setTail is not null && now - _setTail.SetAt >= _ageNanos)
        {
            Node expired = _setTail;
            Remove(expired);
            _dropped?.Invoke(expired.Key, expired.Value, false);
        }
    }

    private void Remove(Node node)
    {
        _nodes.Remove(node.Key);
        RemoveFromUse(node);
        RemoveFromSet(node);
    }

    private void MoveToFrontOfUse(Node node)
    {
        if (ReferenceEquals(node, _useHead))
        {
            return;
        }

        RemoveFromUse(node);
        PushFrontOfUse(node);
    }

    private void PushFrontOfUse(Node node)
    {
        node.PrevUse = null;
        node.NextUse = _useHead;
        if (_useHead is not null)
        {
            _useHead.PrevUse = node;
        }
        else
        {
            _useTail = node;
        }

        _useHead = node;
    }

    private void RemoveFromUse(Node node)
    {
        if (node.PrevUse is not null)
        {
            node.PrevUse.NextUse = node.NextUse;
        }
        else
        {
            _useHead = node.NextUse;
        }

        if (node.NextUse is not null)
        {
            node.NextUse.PrevUse = node.PrevUse;
        }
        else
        {
            _useTail = node.PrevUse;
        }

        node.PrevUse = null;
        node.NextUse = null;
    }

    private void MoveToFrontOfSet(Node node)
    {
        if (ReferenceEquals(node, _setHead))
        {
            return;
        }

        RemoveFromSet(node);
        PushFrontOfSet(node);
    }

    private void PushFrontOfSet(Node node)
    {
        node.PrevSet = null;
        node.NextSet = _setHead;
        if (_setHead is not null)
        {
            _setHead.PrevSet = node;
        }
        else
        {
            _setTail = node;
        }

        _setHead = node;
    }

    private void RemoveFromSet(Node node)
    {
        if (node.PrevSet is not null)
        {
            node.PrevSet.NextSet = node.NextSet;
        }
        else
        {
            _setHead = node.NextSet;
        }

        if (node.NextSet is not null)
        {
            node.NextSet.PrevSet = node.PrevSet;
        }
        else
        {
            _setTail = node.PrevSet;
        }

        node.PrevSet = null;
        node.NextSet = null;
    }

    private sealed class Node
    {
        internal Node(TKey key, TValue value, long setAt)
        {
            Key = key;
            Value = value;
            SetAt = setAt;
        }

        internal TKey Key { get; }

        internal TValue Value { get; set; }

        internal long SetAt { get; set; }

        internal Node? PrevUse { get; set; }

        internal Node? NextUse { get; set; }

        internal Node? PrevSet { get; set; }

        internal Node? NextSet { get; set; }
    }
}
