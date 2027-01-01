using Oddin.OddsFeedSdk.Dispatch.EventArguments;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using Oddin.OddsFeedSdk.Sessions.Abstractions;

namespace Oddin.OddsFeedSdk.Abstractions;

/// <summary>A feed: its sessions, its open and close, and the events about the connection and the producers.</summary>
public interface IOddsFeed : IDisposable
{
    /// <summary>Recovery of one event's messages, on request.</summary>
    IRecoveryManager RecoveryManager { get; }

    /// <summary>A new builder of this feed's sessions.</summary>
    IOddsFeedSessionBuilder CreateBuilder();

    /// <summary>Opens the feed with the sessions built so far.</summary>
    void Open();

    /// <summary>Closes the feed.</summary>
    void Close();

    /// <summary>The broker client reported an exception from one of its callbacks.</summary>
    event EventHandler<ConnectionExceptionEventArgs>? ConnectionException;

    /// <summary>The feed was disconnected by the client's own close.</summary>
    event EventHandler<EventArgs>? Disconnected;

    /// <summary>The connection was closed, not by the client.</summary>
    event EventHandler<FeedCloseEventArgs>? Closed;

    /// <summary>An event recovery completed.</summary>
    event EventHandler<EventRecoveryCompletedEventArgs>? EventRecoveryCompleted;

    /// <summary>A producer went down.</summary>
    event EventHandler<ProducerStatusChangeEventArgs>? ProducerDown;

    /// <summary>A producer came back up.</summary>
    event EventHandler<ProducerStatusChangeEventArgs>? ProducerUp;
}
