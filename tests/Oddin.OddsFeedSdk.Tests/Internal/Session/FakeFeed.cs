using Oddin.OddsFeedSdk.Abstractions;
using Oddin.OddsFeedSdk.Dispatch.EventArguments;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using Oddin.OddsFeedSdk.Sessions.Abstractions;

namespace Oddin.OddsFeedSdk.Tests.Internal.Session;

/// <summary>A feed for the session tests: the sessions only hold it and give it back.</summary>
internal sealed class FakeFeed : IOddsFeed
{
    public IRecoveryManager RecoveryManager => throw new NotSupportedException();

    public IOddsFeedSessionBuilder CreateBuilder() => throw new NotSupportedException();

    public void Open() => throw new NotSupportedException();

    public void Close() => throw new NotSupportedException();

    public void Dispose()
    {
    }

    public event EventHandler<ConnectionExceptionEventArgs>? ConnectionException
    {
        add { }
        remove { }
    }

    public event EventHandler<EventArgs>? Disconnected
    {
        add { }
        remove { }
    }

    public event EventHandler<FeedCloseEventArgs>? Closed
    {
        add { }
        remove { }
    }

    public event EventHandler<EventRecoveryCompletedEventArgs>? EventRecoveryCompleted
    {
        add { }
        remove { }
    }

    public event EventHandler<ProducerStatusChangeEventArgs>? ProducerDown
    {
        add { }
        remove { }
    }

    public event EventHandler<ProducerStatusChangeEventArgs>? ProducerUp
    {
        add { }
        remove { }
    }
}
