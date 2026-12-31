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

    /// <summary>The connection was lost, not closed by the feed.</summary>
    void Down(string reason)
    {
    }
}
