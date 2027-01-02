namespace Oddin.OddsFeedSdk.Internal.Getters;

/// <summary>
/// The result of a getter's asynchronous core, for the synchronous member. A completed core costs no
/// wait and no task.
/// </summary>
internal static class Blocking
{
    /// <summary>
    /// The result of <paramref name="core"/>; throws the core's own exception, never an
    /// <see cref="AggregateException"/>.
    /// </summary>
    internal static T Wait<T>(ValueTask<T> core)
    {
        if (core.IsCompleted)
        {
#pragma warning disable VSTHRD103 // The core has completed.
            return core.Result;
#pragma warning restore VSTHRD103
        }

#pragma warning disable VSTHRD002 // The synchronous member blocks, as in 1.1.39; every await uses ConfigureAwait(false).
        return core.AsTask().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
    }

    /// <summary>Waits for <paramref name="task"/>; throws its own exception, never an <see cref="AggregateException"/>.</summary>
    internal static void Wait(Task task)
    {
        ArgumentNullException.ThrowIfNull(task);
        if (task.IsCompleted)
            return;

#pragma warning disable VSTHRD002 // The synchronous member blocks, as in 1.1.39; every await uses ConfigureAwait(false).
        task.GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
    }
}
