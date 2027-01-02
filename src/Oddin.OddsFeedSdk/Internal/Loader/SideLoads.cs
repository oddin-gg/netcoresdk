using System.Diagnostics.CodeAnalysis;
using Oddin.OddsFeedSdk.Internal.Clock;

namespace Oddin.OddsFeedSdk.Internal.Loader;

/// <summary>
/// One load, with the deadline every REST call it makes is given and the token that fires when that
/// deadline has passed or the close began.
/// </summary>
/// <param name="deadline">the load's one deadline, the HTTP client timeout from when its worker starts it</param>
/// <param name="cancellation">fires at the deadline or when the close began; every REST call and every loader call gets it</param>
internal delegate Task SideLoad(Deadline deadline, CancellationToken cancellation);

/// <summary>
/// Loads worth doing in the background, such as a match's competitors after the match: a bounded
/// queue and a fixed number of workers. Offering never blocks the one who offers; when the queue is
/// full the load is dropped and counted, and the next read fetches it if it is still needed. Each
/// load has one deadline, the HTTP client timeout from when a worker starts it, for every REST call
/// it makes.
///
/// <para>Loads that only warm what a reader may want later, such as the members of a list, go to a
/// queue of their own, as bounded, and run only on what the others leave idle: a worker takes one
/// only when the main queue is empty, and at most half the workers, one at least, run them at once.
/// So however many of them a client's reads start, they never take the main queue's room, and
/// never hold every worker while a load of the main queue waits - unless there is one worker only.</para>
///
/// <para>Safe for concurrent use.</para>
/// </summary>
[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The token source is cancelled when the close begins and left to the garbage collector so a load still in flight can read its token.")]
internal sealed class SideLoads
{
    private readonly int _capacity;
    private readonly int _workers;
    private readonly int _idleLimit;
    private readonly TimeSpan _deadline;
    private readonly FeedClock _clock;
    private readonly Lock _gate = new();

    /// <summary>The main queue; under the lock.</summary>
    private readonly Queue<SideLoad> _queue = new();

    /// <summary>The loads that run only on idle workers; under the lock.</summary>
    private readonly Queue<SideLoad> _whenIdle = new();

    /// <summary>How many of those are running; under the lock.</summary>
    private int _idleRunning;

    /// <summary>How many workers run now; under the lock.</summary>
    private int _runningWorkers;

    /// <summary>
    /// Set before the close's token is cancelled: a load can swallow the cancellation, and a worker
    /// must not go back to the queue after the close.
    /// </summary>
    private volatile bool _closed;

    private long _dropped;
    private long _failed;

    private readonly CancellationTokenSource _closeCancellation = new();
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <param name="capacity">how many loads each of the two queues holds</param>
    /// <param name="workers">how many loads run at once at most</param>
    /// <param name="deadline">each load's deadline, the HTTP client timeout</param>
    /// <param name="clock">the feed's clock, which each load's deadline is counted on</param>
    internal SideLoads(int capacity, int workers, TimeSpan deadline, FeedClock clock)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workers);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(deadline, TimeSpan.Zero);
        ArgumentNullException.ThrowIfNull(clock);
        // a deadline too long for a timer is refused here, not in every load
        new CancellationTokenSource(deadline, clock.Wall()).Dispose();
        _capacity = capacity;
        _workers = workers;
        _idleLimit = Math.Max(1, workers / 2);
        _deadline = deadline;
        _clock = clock;
    }

    /// <summary>Queues the load, or drops and counts it when the queue is full; never waits.</summary>
    internal bool Offer(SideLoad load) => Enqueue(_queue, load);

    /// <summary>
    /// Queues a load that runs only on a worker the main queue leaves idle, or drops and counts it
    /// when its own queue is full; never waits, and never takes the main queue's room.
    /// </summary>
    internal bool OfferWhenIdle(SideLoad load) => Enqueue(_whenIdle, load);

    /// <summary>Loads dropped because their queue was full or the close began.</summary>
    internal long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>Loads that threw, errors included; a side-load's failure reaches no caller.</summary>
    internal long Failed => Interlocked.Read(ref _failed);

    /// <summary>Whether the close has begun: a lock-free read.</summary>
    internal bool IsClosed => _closed;

    /// <summary>
    /// Completes when the close began and no worker runs any more.
    /// </summary>
#pragma warning disable VSTHRD003 // A test awaits the end; the task is completed by the close or a worker, not by the caller.
    internal Task Ended => _ended.Task;
#pragma warning restore VSTHRD003

    /// <summary>
    /// Stops taking loads, cancels what runs and returns at once; what waited never runs. Idempotent, and
    /// runs no load's code on the caller's stack.
    /// </summary>
    internal void Close()
    {
        bool complete;
        lock (_gate)
        {
            _closed = true;
            complete = _runningWorkers == 0;
        }

        if (complete)
        {
            _ended.TrySetResult();
        }

        // A registration on the token is a load's code: CancelAsync runs it off the caller's stack,
        // and its task is observed.
        Observe(_closeCancellation.CancelAsync());
    }

    private bool Enqueue(Queue<SideLoad> to, SideLoad load)
    {
        ArgumentNullException.ThrowIfNull(load);
        bool start;
        lock (_gate)
        {
            if (_closed || to.Count >= _capacity)
            {
                Interlocked.Increment(ref _dropped);
                return false;
            }

            to.Enqueue(load);
            start = _runningWorkers < _workers;
            if (start)
            {
                _runningWorkers++;
            }
        }

        if (start)
        {
            StartWorker();
        }

        return true;
    }

    private void StartWorker()
    {
        if (ExecutionContext.IsFlowSuppressed())
        {
            _ = Task.Run(WorkAsync);
            return;
        }

        // A worker serves every offerer, not only the first: the first one's execution context does
        // not flow into it.
        using (ExecutionContext.SuppressFlow())
            _ = Task.Run(WorkAsync);
    }

    private async Task WorkAsync()
    {
        var idleDone = false;
        while (true)
        {
            SideLoad? load = null;
            var idle = false;
            var ended = false;
            lock (_gate)
            {
                if (idleDone)
                {
                    _idleRunning--;
                    idleDone = false;
                }

                if (_closed)
                {
                    _runningWorkers--;
                    ended = _runningWorkers == 0;
                }
                else if (_queue.Count > 0)
                {
                    load = _queue.Dequeue();
                }
                else if (_idleRunning < _idleLimit && _whenIdle.Count > 0)
                {
                    _idleRunning++;
                    load = _whenIdle.Dequeue();
                    idle = true;
                }
                else
                {
                    // leaves in the same hold of the lock, so that an offer either is seen here or
                    // starts another worker
                    _runningWorkers--;
                }
            }

            if (load is null)
            {
                if (ended)
                {
                    _ended.TrySetResult();
                }

                return;
            }

            await RunAsync(load).ConfigureAwait(false);
            // A load can end on the thread that completed what it waited for, such as one that holds
            // a lock: the next load does not run there.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            idleDone = idle;
        }
    }

    private async Task RunAsync(SideLoad load)
    {
        try
        {
            Deadline deadline = Deadline.In(_deadline, _clock.MonoNanos);
            using var timeout = new CancellationTokenSource(_deadline, _clock.Wall());
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, _closeCancellation.Token);
            await load(deadline, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_closed)
        {
            // the close stopped it; that is not a failure
        }
        catch (Exception)
        {
            // whatever one load throws, or the clock as it starts, the worker stays for the next
            Interlocked.Increment(ref _failed);
        }
    }

    private static void Observe(Task task)
    {
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
