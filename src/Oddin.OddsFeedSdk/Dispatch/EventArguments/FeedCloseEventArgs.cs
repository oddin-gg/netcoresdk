namespace Oddin.OddsFeedSdk.Dispatch.EventArguments;

/// <summary>The arguments of a feed's close.</summary>
public class FeedCloseEventArgs : EventArgs
{
    private readonly string _reason;

    internal FeedCloseEventArgs(string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);

        if (reason == string.Empty)
            throw new ArgumentException($"Argument {nameof(reason)} cannot be empty!");

        _reason = reason;
    }

    /// <summary>Why the feed closed.</summary>
    public string GetReason() => _reason;
}
