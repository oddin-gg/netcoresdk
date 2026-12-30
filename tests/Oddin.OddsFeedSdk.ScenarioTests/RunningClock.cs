#pragma warning disable RS0030 // The running clock mirrors real time; no test assertion depends on the real clock.
using Microsoft.Extensions.Time.Testing;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>A fake clock that goes on with the real time; a test moves it forward on top.</summary>
public sealed class RunningClock : FakeTimeProvider, IAsyncDisposable
{
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;
    private int _disposed;

    public RunningClock()
        : base(TimeProvider.System.GetUtcNow())
    {
        _loop = RunAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        await _stop.CancelAsync();
        await _loop;
        _stop.Dispose();
    }

    private async Task RunAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(10));
        var last = TimeProvider.System.GetTimestamp();
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                var now = TimeProvider.System.GetTimestamp();
                var elapsed = TimeProvider.System.GetElapsedTime(last, now);
                last = now;
                Advance(elapsed);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
    }
}
#pragma warning restore RS0030
