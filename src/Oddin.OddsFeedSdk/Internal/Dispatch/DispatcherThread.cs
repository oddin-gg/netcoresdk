using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Dispatch;

/// <summary>
/// The one background thread the dispatchers share: a named thread that runs a loop and a task that
/// completes when it has ended. A close asks the thread to stop by its own signal and then waits for
/// it on the feed's monotonic clock, without blocking a thread of the pool.
/// </summary>
internal sealed class DispatcherThread
{
    private readonly string _name;
    private readonly Action _run;
    private readonly FeedClock _clock;
    private readonly DispatcherThreadLog _log;
    private readonly Thread _thread;
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _started;

    /// <param name="name">The thread's name, as in Java.</param>
    /// <param name="run">The loop the thread runs; it ends when the loop returns.</param>
    /// <param name="clock">The feed's clock, whose monotonic side the close's deadline is on.</param>
    /// <param name="logger">Where a thread that does not stop in time, or fails, is logged.</param>
    internal DispatcherThread(string name, Action run, FeedClock clock, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(clock);
        _name = name;
        _run = run;
        _clock = clock;
        _log = new DispatcherThreadLog(logger ?? NullLogger.Instance);
        _thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = name,
        };
    }

    /// <summary>Completes when the thread has ended; never before it was started.</summary>
#pragma warning disable VSTHRD003 // The task completes on the dispatcher's thread; whoever awaits it only waits for the end.
    internal Task Ended => _ended.Task;
#pragma warning restore VSTHRD003

    /// <summary>The thread itself, for a test that interrupts it.</summary>
    internal Thread Thread => _thread;

    /// <summary>Whether <see cref="Start"/> has been called.</summary>
    internal bool Started => Volatile.Read(ref _started) != 0;

    /// <summary>Starts the thread once.</summary>
    internal void Start()
    {
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
        {
            throw new InvalidOperationException("the dispatcher thread starts once");
        }

        try
        {
            // without the caller's execution context, which the thread would hold for as long as the feed lives
            _thread.UnsafeStart();
        }
        catch
        {
            Volatile.Write(ref _started, 0);
            _ended.TrySetResult();
            throw;
        }
    }

    /// <summary>
    /// Waits for the thread to end, until <paramref name="deadline"/> on the feed's monotonic clock,
    /// without blocking a thread. True at once when the thread was never started, has ended or is
    /// <paramref name="caller"/>, the thread that entered the feed's close (the close captures it
    /// before its first await; a handler's own thread is blocked on the close then). Otherwise false
    /// after the deadline, with one warning, and no timer is left behind.
    /// </summary>
    /// <param name="deadline">The deadline, millis on the feed's monotonic clock.</param>
    /// <param name="caller">The thread that entered the feed's close.</param>
    internal async Task<bool> AwaitStop(long deadline, Thread caller)
    {
        if (Volatile.Read(ref _started) == 0 || ReferenceEquals(_thread, caller))
        {
            return true;
        }

        long remaining = deadline - _clock.MonoMillis();
        if (remaining > 0)
        {
            try
            {
                await _ended.Task.WaitAsync(TimeSpan.FromMilliseconds(remaining), _clock.Wall()).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
            }
        }

        if (_ended.Task.IsCompleted)
        {
            return true;
        }

        _log.DidNotStopInTime(_name);
        return false;
    }

    private void Loop()
    {
        try
        {
            _run();
        }
        catch (Exception failure)
        {
            // an unhandled exception on a dedicated thread would end the client's process
            try
            {
                _log.Failed(_name, failure);
            }
            catch (Exception)
            {
                // nowhere left to say so
            }
        }
        finally
        {
            _ended.TrySetResult();
        }
    }
}

/// <summary>The dispatcher thread's log lines.</summary>
internal sealed partial class DispatcherThreadLog
{
    private readonly ILogger _logger;

    internal DispatcherThreadLog(ILogger logger) => _logger = logger;

    [LoggerMessage(EventId = 1, Level = LogLevel.Warning, Message = "The {Name} thread did not stop in time")]
    internal partial void DidNotStopInTime(string name);

    [LoggerMessage(EventId = 2, Level = LogLevel.Error, Message = "The {Name} thread failed; the dispatcher ended")]
    internal partial void Failed(string name, Exception? exception);
}
