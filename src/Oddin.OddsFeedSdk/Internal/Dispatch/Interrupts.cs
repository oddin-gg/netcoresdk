namespace Oddin.OddsFeedSdk.Internal.Dispatch;

/// <summary>
/// Consumes an interrupt a callback left behind, before the next wait or lock: a wait of zero
/// length on a handle that is always signaled throws the pending interrupt and clears it.
/// </summary>
internal static class Interrupts
{
    /// <summary>Consumes a pending interrupt of the calling thread through <paramref name="probe"/>.</summary>
    internal static void Consume(WaitHandle probe)
    {
        try
        {
            probe.WaitOne();
        }
        catch (ThreadInterruptedException)
        {
        }
    }
}
