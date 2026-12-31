namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>What did not end when the transport closed.</summary>
internal sealed record TransportCloseReport(bool LoopEnded, bool CloseEnded, bool DisposeEnded)
{
    internal static readonly TransportCloseReport Ended = new(true, true, true);

    /// <summary>The close is under way: the loop and the library's close have not ended yet.</summary>
    internal static readonly TransportCloseReport UnderWay = new(false, false, false);

    internal bool AllEnded => LoopEnded && CloseEnded && DisposeEnded;

    internal string? NotEnded
    {
        get
        {
            if (AllEnded)
                return null;
            var parts = new List<string>(3);
            if (!LoopEnded)
                parts.Add("the transport's loop");
            if (!CloseEnded)
                parts.Add("the library's close");
            if (!DisposeEnded)
                parts.Add("the library's dispose");
            return string.Join(", ", parts);
        }
    }
}
