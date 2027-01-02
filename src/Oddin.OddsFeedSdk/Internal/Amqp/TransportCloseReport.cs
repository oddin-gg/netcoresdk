namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>What did not end when the transport closed; null is a part whose end is not known.</summary>
internal sealed record TransportCloseReport(bool LoopEnded, bool? CloseEnded, bool? DisposeEnded)
{
    internal static readonly TransportCloseReport Ended = new(true, true, true);

    /// <summary>The close is under way: the loop has not ended and the library's close and dispose are not known.</summary>
    internal static readonly TransportCloseReport UnderWay = new(false, null, null);

    internal bool AllEnded => LoopEnded && CloseEnded == true && DisposeEnded == true;

    internal string? NotEnded
    {
        get
        {
            if (AllEnded)
                return null;
            var parts = new List<string>(3);
            if (!LoopEnded)
                parts.Add("the transport's loop");
            if (CloseEnded is false)
                parts.Add("the library's close");
            if (DisposeEnded is false)
                parts.Add("the library's dispose");
            return string.Join(", ", parts);
        }
    }
}
