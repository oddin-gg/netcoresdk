using System.Threading.Channels;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Dispatch.EventArguments;
using Oddin.OddsFeedSdk.Internal.Events;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Events;

/// <summary>
/// Subscribes to every event of a <see cref="GlobalEvents"/> and records it as a line, with the
/// arguments in their own channels. Can be wedged in its next callback, made to throw, and made to
/// leave an interrupt behind.
/// </summary>
internal sealed class EventsListener : IDisposable
{
    private readonly Channel<string> _events = Channel.CreateUnbounded<string>();
    private readonly Channel<ProducerStatusChangeEventArgs> _statuses =
        Channel.CreateUnbounded<ProducerStatusChangeEventArgs>();
    private readonly Channel<ProducerCauseChangeEventArgs> _causes =
        Channel.CreateUnbounded<ProducerCauseChangeEventArgs>();
    private readonly Channel<CallbackFailureEventArgs> _failures =
        Channel.CreateUnbounded<CallbackFailureEventArgs>();
    private readonly Channel<FeedCloseEventArgs> _closes = Channel.CreateUnbounded<FeedCloseEventArgs>();
    private readonly Channel<ReconnectingEndedEventArgs> _reconnects =
        Channel.CreateUnbounded<ReconnectingEndedEventArgs>();
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ManualResetEventSlim _released = new(false);
    private readonly ManualResetEvent _probe = new(true);
    private volatile bool _wedgeNext;

    internal EventsListener(GlobalEvents events)
    {
        ArgumentNullException.ThrowIfNull(events);
        events.ProducerDown += (_, args) =>
        {
            _statuses.Writer.TryWrite(args);
            Heard("ProducerDown", "ProducerDown " + ThreadName());
        };
        events.ProducerUp += (_, args) =>
        {
            _statuses.Writer.TryWrite(args);
            Heard("ProducerUp", "ProducerUp " + ThreadName());
        };
        events.ProducerCauseChanged += (_, args) =>
        {
            _causes.Writer.TryWrite(args);
            Heard("ProducerCauseChanged", "ProducerCauseChanged " + ThreadName());
        };
        events.EventRecoveryCompleted += (_, args) =>
        {
            Heard("EventRecoveryCompleted", "EventRecoveryCompleted " + args.GetEventId() + " " + args.GetRequestId());
            InCompletion?.Invoke();
            if (ThrowOnce && args.GetRequestId() == 1)
            {
                ThrowOnce = false;
                throw new InvalidOperationException("the client's callback failed");
            }
        };
        events.Closed += (_, args) =>
        {
            _closes.Writer.TryWrite(args);
            Heard("Closed", "Closed " + args.GetReason());
            OnClosed?.Invoke();
        };
        events.ReconnectingEnded += (_, args) =>
        {
            _reconnects.Writer.TryWrite(args);
            Heard(
                "ReconnectingEnded",
                "ReconnectingEnded " + args.Reason + " " + (args.Exception?.Message ?? "null"));
            OnFatal?.Invoke();
        };
        events.CallbackFailed += (_, args) =>
        {
            _failures.Writer.TryWrite(args);
            Heard(
                "CallbackFailed",
                "CallbackFailed " + args.Callback + " " + (args.IsClientCode ? "true" : "false") + " "
                + args.Exception.Message);
        };
    }

    internal volatile string ThrowOn = "";

    internal volatile string ErrorOn = "";

    internal volatile string InterruptOn = "";

    internal volatile bool ThrowOnce;

    internal volatile bool InterruptedAfter;

    internal volatile Action? OnFatal;

    internal volatile Action? OnClosed;

    internal volatile Action? InCompletion;

    internal ChannelReader<string> Events => _events.Reader;

    internal ChannelReader<ProducerStatusChangeEventArgs> Statuses => _statuses.Reader;

    internal ChannelReader<ProducerCauseChangeEventArgs> Causes => _causes.Reader;

    internal ChannelReader<CallbackFailureEventArgs> Failures => _failures.Reader;

    internal ChannelReader<FeedCloseEventArgs> Closes => _closes.Reader;

    internal ChannelReader<ReconnectingEndedEventArgs> Reconnects => _reconnects.Reader;

    internal void Wedge() => _wedgeNext = true;

    internal Task AwaitWedgedAsync() => _entered.Task.OrHang("a callback wedged");

    internal void Release() => _released.Set();

    internal async Task<string> NextAsync()
        => await _events.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("the next callback");

    internal async Task<List<string>> TakeAsync(int count)
    {
        var taken = new List<string>(count);
        for (int i = 0; i < count; i++)
        {
            taken.Add(await NextAsync());
        }

        return taken;
    }

    internal bool TryRead(out string? text) => _events.Reader.TryRead(out text);

    internal Task<ProducerStatusChangeEventArgs> NextStatusAsync()
        => _statuses.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("a status");

    internal Task<ProducerCauseChangeEventArgs> NextCauseAsync()
        => _causes.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("a cause");

    internal Task<CallbackFailureEventArgs> NextFailureAsync()
        => _failures.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("a failure");

    internal Task<FeedCloseEventArgs> NextCloseAsync()
        => _closes.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("a close");

    internal Task<ReconnectingEndedEventArgs> NextReconnectAsync()
        => _reconnects.Reader.ReadAsync(TestContext.Current.CancellationToken).AsTask().OrHang("a reconnect end");

    public void Dispose()
    {
        _probe.Dispose();
        _released.Dispose();
    }

    private static string ThreadName() => Thread.CurrentThread.Name ?? "null";

    private void Heard(string callback, string text)
    {
        ProbeInterrupt();
        if (_wedgeNext)
        {
            _wedgeNext = false;
            _entered.TrySetResult();
            _released.Wait(TestContext.Current.CancellationToken);
        }

        // read before the event is out: a test that has heard it may already ask for the next one to throw
        bool throwing = callback == ThrowOn;
        _events.Writer.TryWrite(text);
        if (throwing)
        {
            throw new InvalidOperationException("thrown by the client");
        }

        if (callback == ErrorOn)
        {
            throw new ClientError("an error of the client's");
        }

        if (callback == InterruptOn)
        {
            InterruptOn = "";
            Thread.CurrentThread.Interrupt();
        }
    }

    private void ProbeInterrupt()
    {
        try
        {
            _probe.WaitOne();
        }
        catch (ThreadInterruptedException)
        {
            InterruptedAfter = true;
        }
    }

    private sealed class ClientError : Exception
    {
        internal ClientError(string message)
            : base(message)
        {
        }
    }
}

/// <summary>A producer for the events tests.</summary>
internal sealed class TestProducer : IProducer
{
    private readonly bool _known;

    internal TestProducer(int id, string name, bool known = true)
    {
        Id = id;
        Name = name;
        _known = known;
    }

    public int Id { get; }

    public string Name { get; }

    public string Description => "description";

    public long LastMessageTimestamp => 0;

    public bool IsAvailable => _known;

    public bool IsDisabled => !_known;

    public bool IsProducerDown => false;

    public string ApiUrl => "https://api.example.invalid/v1/" + Name;

    public IEnumerable<ProducerScope> ProducerScopes => [];

    public long LastProcessedMessageGenTimestamp => 0;

    public long ProcessingQueDelay => 0;

    public long TimestampForRecovery => 0;

    public int StatefulRecoveryWindowInMinutes => 4320;

    public IRecoveryInfo? RecoveryInfo => null;
}
