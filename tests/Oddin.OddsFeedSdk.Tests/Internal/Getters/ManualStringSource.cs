using System.Threading.Tasks.Sources;

namespace Oddin.OddsFeedSdk.Tests.Internal.Getters;

/// <summary>
/// A read the test completes, which tells when it is awaited and when its result or failure is taken.
/// </summary>
internal sealed class ManualStringSource : IValueTaskSource<string?>
{
    private ManualResetValueTaskSourceCore<string?> _core = new()
    {
        RunContinuationsAsynchronously = true,
    };
    private readonly TaskCompletionSource _awaited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _observed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task Awaited => _awaited.Task;

    internal Task Observed => _observed.Task;

    internal ValueTask<string?> ValueTask => new(this, _core.Version);

    public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

    public void OnCompleted(
        Action<object?> continuation,
        object? state,
        short token,
        ValueTaskSourceOnCompletedFlags flags)
    {
        _awaited.TrySetResult();
        _core.OnCompleted(continuation, state, token, flags);
    }

    public string? GetResult(short token)
    {
        _observed.TrySetResult();
        return _core.GetResult(token);
    }

    internal void SetException(Exception exception) => _core.SetException(exception);

    internal void SetResult(string? result) => _core.SetResult(result);
}
