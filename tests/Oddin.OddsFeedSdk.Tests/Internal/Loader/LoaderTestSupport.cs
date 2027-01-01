using Oddin.OddsFeedSdk.Internal.Loader;

namespace Oddin.OddsFeedSdk.Tests.Internal.Loader;

/// <summary>A count that signals when it reaches a number, for a test that waits for joins or fetches.</summary>
internal sealed class Counter
{
    private readonly Lock _lock = new();
    private readonly List<(int Count, TaskCompletionSource Signal)> _waiters = [];
    private int _value;

    internal int Value
    {
        get
        {
            lock (_lock)
                return _value;
        }
    }

    /// <summary>Counts one more and gives the new count.</summary>
    internal int Increment()
    {
        List<TaskCompletionSource>? ready = null;
        int value;
        lock (_lock)
        {
            value = ++_value;
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                if (_waiters[i].Count <= value)
                {
                    ready ??= [];
                    ready.Add(_waiters[i].Signal);
                    _waiters.RemoveAt(i);
                }
            }
        }

        if (ready is not null)
        {
            foreach (var signal in ready)
                signal.TrySetResult();
        }

        return value;
    }

    /// <summary>Completes once the count has reached <paramref name="count"/>.</summary>
    internal Task WaitAsync(int count)
    {
        lock (_lock)
        {
            if (_value >= count)
                return Task.CompletedTask;
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((count, signal));
            return signal.Task;
        }
    }
}

internal static class LoaderTestSupport
{
    /// <summary>Counts the callers that join or start a flight.</summary>
    internal static Counter CountJoins<TKey, TValue>(Loader<TKey, TValue> loader)
        where TKey : notnull
    {
        var joins = new Counter();
        loader.Joined = _ => joins.Increment();
        return joins;
    }

    /// <summary>Counts the fetches that have ended and left the map.</summary>
    internal static Counter CountLeft<TKey, TValue>(Loader<TKey, TValue> loader)
        where TKey : notnull
    {
        var left = new Counter();
        loader.Left = _ => left.Increment();
        return left;
    }
}
