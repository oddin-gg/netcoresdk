namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>Where the transport reports the connection's state: the feed's events dispatcher.</summary>
internal interface IConnectionEvents
{
    void Connecting()
    {
    }

    void Up()
    {
    }

    /// <summary>The connection was lost, not closed by the feed; reconnection starts.</summary>
    void Down(string reason)
    {
    }

    /// <summary>
    /// Another try at reconnecting, after <paramref name="wait"/>, and why the last one failed - so a
    /// broker out of resources says so each time.
    /// </summary>
    void Recovering(int attempt, TimeSpan wait, string reason)
    {
    }

    /// <summary>
    /// No reconnect can succeed: the broker has refused the login or the virtual host for a minute,
    /// three times at least, with no connection in between. The transport stops trying; the feed has
    /// to be closed and made again.
    /// </summary>
    void Fatal(string reason, Exception? cause)
    {
    }
}
