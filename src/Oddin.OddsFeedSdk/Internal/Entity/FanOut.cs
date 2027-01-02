namespace Oddin.OddsFeedSdk.Internal.Entity;

/// <summary>
/// Loads side by side, at most <c>limit</c> at once: a match's locales, a competitor's players. A
/// load starts only when one before it has finished, so each load's deadline starts when the load
/// does, and a long list cannot spend its last loads' time waiting for a place. The loads go through
/// the loaders, so two lists that share an entity share its load.
///
/// <para>All of them or none: the first load that fails fails the whole, at once, and no later load
/// is started. A load already running is told to stop waiting; what it asked for is written when it
/// comes, for the next reader.</para>
///
/// <para>Safe for concurrent use.</para>
/// </summary>
internal sealed class FanOut
{
    private readonly int _limit;

    /// <summary>A fan-out runs one load at least.</summary>
    internal FanOut(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        _limit = limit;
    }

    /// <summary>
    /// What <paramref name="load"/> returns for each item, in their order. The first loads are
    /// started on the caller's thread.
    /// </summary>
    /// <exception cref="Exception">The first failure of a load, as it was thrown.</exception>
    internal async ValueTask<IReadOnlyList<TR>> EachAsync<T, TR>(
        IReadOnlyList<T> items,
        Func<T, CancellationToken, ValueTask<TR>> load,
        CancellationToken cancellation = default)
    {
        if (items.Count == 0)
        {
            return [];
        }

        cancellation.ThrowIfCancellationRequested();
        if (items.Count == 1)
        {
            return [await load(items[0], cancellation).ConfigureAwait(false)];
        }

        var results = new TR[items.Count];
        var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        // Each lane takes the next item when its last one is loaded.
        var lanes = Math.Min(_limit, items.Count);
        var running = lanes;
        var taken = -1;
        var whole = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        for (var lane = 0; lane < lanes; lane++)
        {
            _ = LaneAsync();
        }

        try
        {
            using (cancellation.UnsafeRegister(
                static (state, token) => ((TaskCompletionSource)state!).TrySetCanceled(token),
                whole))
            {
                await whole.Task.ConfigureAwait(false);
            }

            return results;
        }
        catch (Exception)
        {
            // A load may have seen the caller's cancellation first, on the token it was given; and a
            // caller that cancelled gets its cancellation, although a load failed meanwhile.
            cancellation.ThrowIfCancellationRequested();
            throw;
        }

        async Task LaneAsync()
        {
            try
            {
                for (var i = Interlocked.Increment(ref taken); i < results.Length; i = Interlocked.Increment(ref taken))
                {
                    // Not the linked token: it follows the failure and the caller's token, a moment later.
                    if (whole.Task.IsCompleted)
                    {
                        return;
                    }

                    cancellation.ThrowIfCancellationRequested();
                    results[i] = await load(items[i], stop.Token).ConfigureAwait(false);
                }
            }
            catch (Exception e)
            {
                // The failure first: the cancellation it causes must not hide it.
                whole.TrySetException(e);
                _ = whole.Task.Exception; // The caller may have left.
#pragma warning disable VSTHRD103 // What waits on the token only ends its wait.
                stop.Cancel();
#pragma warning restore VSTHRD103
            }
            finally
            {
                // The last lane: no load holds the token any more.
                if (Interlocked.Decrement(ref running) == 0)
                {
                    stop.Dispose();
                    whole.TrySetResult();
                }
            }
        }
    }
}
