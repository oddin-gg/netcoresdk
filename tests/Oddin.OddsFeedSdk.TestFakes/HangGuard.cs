namespace Oddin.OddsFeedSdk.TestFakes;

/// <summary>Ends a test that would otherwise hang, without depending on the time for an assertion.</summary>
public static class HangGuard
{
    private static readonly TimeSpan DefaultLimit = TimeSpan.FromSeconds(30);

    public static async Task OrHang(this Task task, string what) =>
        await task.OrHang(what, DefaultLimit);

    public static async Task<T> OrHang<T>(this Task<T> task, string what) =>
        await task.OrHang(what, DefaultLimit);

    internal static async Task OrHang(this Task task, string what, TimeSpan limit)
    {
        try
        {
#pragma warning disable RS0030 // The limit only ends a test that would hang; no assertion depends on it.
            await task.WaitAsync(limit);
#pragma warning restore RS0030
        }
        catch (TimeoutException) when (!task.IsCompleted)
        {
            throw new TimeoutException($"waited {limit} for {what}");
        }
    }

    internal static async Task<T> OrHang<T>(this Task<T> task, string what, TimeSpan limit)
    {
        try
        {
#pragma warning disable RS0030 // The limit only ends a test that would hang; no assertion depends on it.
            return await task.WaitAsync(limit);
#pragma warning restore RS0030
        }
        catch (TimeoutException) when (!task.IsCompleted)
        {
            throw new TimeoutException($"waited {limit} for {what}");
        }
    }
}
