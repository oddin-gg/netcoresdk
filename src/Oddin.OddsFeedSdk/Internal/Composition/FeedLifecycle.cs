using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Internal.Events;
using Oddin.OddsFeedSdk.Internal.Getters;

namespace Oddin.OddsFeedSdk.Internal.Composition;

/// <summary>
/// Owns what a feed is made of: the parts built before any API call, the one start that asks the API
/// for the rest and the state of the feed. A close stops every part at once and waits for them under
/// one deadline on the feed's clock, then closes the logger last; it never faults and completes its
/// waiters asynchronously.
/// </summary>
internal sealed class FeedLifecycle
{
    /// <summary>The least time the logger gets to close, even when the deadline is used up.</summary>
    private static readonly TimeSpan LoggerCloseFloor = TimeSpan.FromMilliseconds(200);

    private enum State
    {
        New,
        Closed,
    }

    private readonly FeedParts _parts;
    private readonly FeedStart<FeedCoreParts> _start;
    private readonly FeedLog _log;
    private readonly Lock _lock = new();
    private State _state = State.New;
    private FeedCoreParts? _core;
    private Task? _closeTask;

    internal FeedLifecycle(FeedParts parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        _parts = parts;
        _log = new FeedLog(parts.LoggerFactory.CreateLogger(FeedLog.Category));
        TimeSpan startupTimeout = parts.Settings.Options.StartupTimeout
            ?? TimeSpan.FromTicks(parts.Settings.HttpClientTimeout.Ticks * FeedOptionDefaults.StartupTimeouts);
        _start = new FeedStart<FeedCoreParts>(
            parts.Client,
            startupTimeout,
            parts.Clock,
            parts.LoggerFactory,
            parts.Core);
    }

    internal FeedParts Parts => _parts;

    /// <summary>
    /// The core the start built, starting it if none is kept and none runs. After the close has begun
    /// it throws <see cref="ObjectDisposedException"/>; a core that arrives after the close began is
    /// never handed out, so nothing of it was started.
    /// </summary>
    internal async Task<FeedCoreParts> CoreAsync(CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            if (_state == State.Closed)
                throw Closed();
        }

        FeedCoreParts core = await _start.GetAsync(cancellationToken).ConfigureAwait(false);

        lock (_lock)
        {
            if (_state == State.Closed)
                throw Closed();
            _core ??= core;
            return _core;
        }
    }

    /// <summary>
    /// Stops every part of the feed at once and waits for them under one shutdown deadline on the
    /// feed's clock. Called at the same time, callers share one task; called from one of the feed's
    /// own threads while a close still runs, it returns a completed task at once, since waiting there
    /// would wait for that thread. The returned task never faults.
    /// </summary>
    internal Task CloseAsync()
    {
        Thread caller = Thread.CurrentThread;
        Task task;
        TaskCompletionSource? start = null;
        FeedCoreParts? core;
        lock (_lock)
        {
            if (_closeTask is not null)
            {
                if (!_closeTask.IsCompleted && IsOwnThread(caller))
                    return Task.CompletedTask;
                return _closeTask;
            }

            core = _core;
            core?.Core.EventsDispatcher.Stop();
            _state = State.Closed;
            start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _closeTask = start.Task;
            task = _closeTask;
        }

        Deadline deadline = Deadline.After(_parts.Clock, _parts.Settings.ShutdownTimeout);
        StopParts();
        _ = FinishCloseAsync(caller, core, deadline, start);
        return task;
    }

    /// <summary>Waits for the close, as the synchronous member of 1.1.39 does.</summary>
    internal void Close() => Blocking.Wait(CloseAsync());

    private bool IsOwnThread(Thread caller)
    {
        if (_core is { } core && ReferenceEquals(core.Core.EventsDispatcher.Thread, caller))
            return true;
        if (_parts.Results.IsOwnThread(caller))
            return true;
        return _parts.LogFactory is { } logs && logs.IsOwnThread(caller);
    }

    private void StopParts()
    {
        Step("the API results", _parts.Results.Dispose);
        Step("the start", _start.Stop);
        Step("the REST transport", _parts.Transport.Dispose);
        Step("the side loads", _parts.SideLoads.Close);
    }

    private void Step(string name, Action step)
    {
        try
        {
            step();
        }
        catch (Exception failure)
        {
            _log.CloseStepFailed(name, failure);
        }
    }

    private async Task FinishCloseAsync(
        Thread caller,
        FeedCoreParts? core,
        Deadline deadline,
        TaskCompletionSource completion)
    {
        try
        {
            var waits = new List<Task>(4)
            {
                WaitForPartAsync(_start.Ended, "the start", deadline),
                WaitForPartAsync(_parts.SideLoads.Ended, "the side loads", deadline),
            };
            if (!_parts.Results.IsOwnThread(caller))
                waits.Add(WaitForPartAsync(_parts.Results.Ended, "the API results", deadline));
            if (core is not null)
                waits.Add(WaitForDispatcherAsync(core.Core.EventsDispatcher, deadline, caller));

            await Task.WhenAll(waits).ConfigureAwait(false);
            await CloseLoggerAsync(caller, deadline).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            _log.CloseStepFailed("the close", failure);
        }
        finally
        {
            completion.TrySetResult();
        }
    }

    private async Task WaitForPartAsync(Task ended, string name, Deadline deadline)
    {
        try
        {
            TimeSpan remaining = Remaining(deadline);
            if (remaining > TimeSpan.Zero)
            {
                await ended.WaitAsync(remaining, _parts.Clock.Wall()).ConfigureAwait(false);
                return;
            }

            if (!ended.IsCompleted)
                _log.PartDidNotEnd(name);
        }
        catch (TimeoutException)
        {
            _log.PartDidNotEnd(name);
        }
        catch (Exception failure)
        {
            _log.CloseStepFailed(name, failure);
        }
    }

    private async Task WaitForDispatcherAsync(EventsDispatcher dispatcher, Deadline deadline, Thread caller)
    {
        try
        {
            await dispatcher.AwaitStop(deadline.Millis, caller).ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            _log.CloseStepFailed("the events dispatcher", failure);
        }
    }

    private async Task CloseLoggerAsync(Thread caller, Deadline deadline)
    {
        if (_parts.LogFactory is not { } logFactory)
            return;

        TimeSpan left = Remaining(deadline);
        if (left < LoggerCloseFloor)
            left = LoggerCloseFloor;
        try
        {
            Task closing = logFactory.CloseAsync(left);
            if (!logFactory.IsOwnThread(caller))
                await closing.ConfigureAwait(false);
        }
        catch (Exception failure)
        {
            _log.CloseStepFailed("the logger", failure);
        }
    }

    private TimeSpan Remaining(Deadline deadline)
    {
        long nanos = deadline.Nanos - _parts.Clock.MonoNanos();
        return nanos > 0 ? TimeSpan.FromTicks(nanos / 100) : TimeSpan.Zero;
    }

    private static ObjectDisposedException Closed() =>
        new(nameof(Feed), "Failed to init odds feed: the feed was closed");
}
