namespace Oddin.OddsFeedSdk.Internal.Loader;

/// <summary>
/// A cancellation source that fires at a deadline or when a parent token is cancelled. What is
/// registered on its token never runs on the timer's stack; a cancel of the parent runs it where the
/// parent's own registrations run.
/// </summary>
internal sealed class DeadlineCancellation : IDisposable
{
    private readonly CancellationTokenSource _source;
    private readonly CancellationTokenRegistration _parent;
    private ITimer? _timer;

    /// <param name="parent">fires this cancellation when it is cancelled, such as the close of the side loads</param>
    internal DeadlineCancellation(CancellationToken parent = default)
    {
        _source = new CancellationTokenSource();
        _parent = parent.UnsafeRegister(
            static state => ((CancellationTokenSource)state!).Cancel(),
            _source);
    }

    /// <summary>Fires at the deadline or when the parent is cancelled.</summary>
    internal CancellationToken Token => _source.Token;

    /// <summary>Cancels the token on the spot; nothing of a load is registered yet when the side loads use it.</summary>
    internal void Cancel() => _source.Cancel();

    /// <summary>Arms the one-shot timer that cancels the token after <paramref name="after"/>; called once.</summary>
    internal void CancelAfter(TimeSpan after, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(time);
        // A plain CreateTimer captures the execution context of whoever armed it, such as the first
        // caller of a fetch, and holds it for the whole deadline.
        if (ExecutionContext.IsFlowSuppressed())
        {
            _timer = Arm(after, time);
            return;
        }

        using (ExecutionContext.SuppressFlow())
        {
            _timer = Arm(after, time);
        }
    }

    /// <summary>Cancels <paramref name="source"/> off the caller's stack and observes its task.</summary>
    internal static void CancelAndObserve(CancellationTokenSource source) => Observe(source.CancelAsync());

    public void Dispose()
    {
        _timer?.Dispose();
        _parent.Dispose();
        // The source is not disposed: a timer's callback can be under way, and a cancel of a disposed
        // source is an error. It owns nothing that needs disposing.
    }

    private ITimer Arm(TimeSpan after, TimeProvider time) => time.CreateTimer(
        static state => CancelAndObserve((CancellationTokenSource)state!),
        _source,
        after,
        Timeout.InfiniteTimeSpan);

    private static void Observe(Task task)
    {
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
