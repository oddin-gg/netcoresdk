using Oddin.OddsFeedSdk.Abstractions;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Dispatch.Abstractions;
using Oddin.OddsFeedSdk.Dispatch.EventArguments;
using Oddin.OddsFeedSdk.Managers.Recovery;
using Oddin.OddsFeedSdk.Sessions.Abstractions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Dispatch.EventArguments;

public class EventArgumentsTest
{
    [Fact]
    public void ConnectionExceptionEventArgsKeepsItsExceptionAndDetail()
    {
        var error = new InvalidOperationException("boom");
        var detail = new Dictionary<string, object> { ["key"] = "value" };

        var args = new ConnectionExceptionEventArgs(error, detail);

        Assert.Same(error, args.Exception);
        Assert.Same(detail, args.Detail);
    }

    [Fact]
    public void EventRecoveryCompletedEventArgsKeepsItsRequestIdAndEventId()
    {
        var eventId = new URN("od:match:1");
        var args = new EventRecoveryCompletedEventArgs(42, eventId);

        Assert.Equal(42, args.GetRequestId());
        Assert.Same(eventId, args.GetEventId());
        Assert.False(typeof(EventArgs).IsAssignableFrom(typeof(EventRecoveryCompletedEventArgs)));
    }

    [Fact]
    public void EventRecoveryCompletedEventArgsRefusesANullEventId()
    {
        var exception = Assert.Throws<ArgumentNullException>(() => new EventRecoveryCompletedEventArgs(42, null!));
        Assert.Equal("eventId", exception.ParamName);
    }

    [Fact]
    public void FeedCloseEventArgsKeepsItsReason()
    {
        var args = new FeedCloseEventArgs("closed");

        Assert.Equal("closed", args.GetReason());
    }

    [Fact]
    public void FeedCloseEventArgsRefusesANullOrEmptyReason()
    {
        Assert.Equal("reason", Assert.Throws<ArgumentNullException>(() => new FeedCloseEventArgs(null!)).ParamName);
        var exception = Assert.Throws<ArgumentException>(() => new FeedCloseEventArgs(string.Empty));
        Assert.Equal("Argument reason cannot be empty!", exception.Message);
    }

    [Fact]
    public void ProducerStatusChangeEventArgsKeepsItsStatusChange()
    {
        var change = new FakeStatusChange();
        var args = new ProducerStatusChangeEventArgs(change);

        Assert.Same(change, args.GetProducerStatusChange());
    }

    [Fact]
    public void ProducerStatusChangeEventArgsRefusesANullStatusChange()
    {
        var exception = Assert.Throws<ArgumentNullException>(() => new ProducerStatusChangeEventArgs(null!));
        Assert.Equal("producerStatusChange", exception.ParamName);
    }

    [Fact]
    public void CallbackFailureEventArgsKeepsEveryField()
    {
        var error = new InvalidOperationException("boom");
        var session = new FakeSession();
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var args = new CallbackFailureEventArgs("OnOddsChange", true, error, session, at);

        Assert.Equal("OnOddsChange", args.Callback);
        Assert.True(args.IsClientCode);
        Assert.Same(error, args.Exception);
        Assert.Same(session, args.Session);
        Assert.Equal(at, args.At);
        Assert.IsAssignableFrom<EventArgs>(args);
    }

    [Fact]
    public void CallbackFailureEventArgsAllowsNoSessionAndRefusesNullCallbackOrException()
    {
        var error = new InvalidOperationException("boom");
        var at = DateTimeOffset.UnixEpoch;
        var args = new CallbackFailureEventArgs("build", false, error, null, at);
        Assert.Null(args.Session);
        Assert.False(args.IsClientCode);

        Assert.Equal(
            "callback",
            Assert.Throws<ArgumentNullException>(
                () => new CallbackFailureEventArgs(null!, true, error, null, at)).ParamName);
        Assert.Equal(
            "exception",
            Assert.Throws<ArgumentNullException>(
                () => new CallbackFailureEventArgs("build", true, null!, null, at)).ParamName);
    }

    [Fact]
    public void ProducerCauseChangeEventArgsKeepsEveryField()
    {
        var producer = new FakeProducer();
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var args = new ProducerCauseChangeEventArgs(
            5,
            producer,
            true,
            false,
            ProducerStatusReason.DownAliveIntervalViolation,
            ProducerStatusCause.AliveIntervalViolation,
            at);

        Assert.Equal(5, args.ProducerId);
        Assert.Same(producer, args.Producer);
        Assert.True(args.IsDown);
        Assert.False(args.IsDelayed);
        Assert.Equal(ProducerStatusReason.DownAliveIntervalViolation, args.Reason);
        Assert.Equal(ProducerStatusCause.AliveIntervalViolation, args.Cause);
        Assert.Equal(at, args.At);
        Assert.IsAssignableFrom<EventArgs>(args);

        var back = new ProducerCauseChangeEventArgs(
            5,
            producer,
            false,
            true,
            ProducerStatusReason.UpReturnedFromInactivity,
            ProducerStatusCause.RecoveryCompleted,
            at);
        Assert.False(back.IsDown);
        Assert.True(back.IsDelayed);
    }

    [Fact]
    public void ProducerCauseChangeEventArgsRefusesANullProducer()
    {
        var exception = Assert.Throws<ArgumentNullException>(
            () => new ProducerCauseChangeEventArgs(
                5,
                null!,
                true,
                false,
                ProducerStatusReason.DownAliveIntervalViolation,
                ProducerStatusCause.AliveIntervalViolation,
                new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));

        Assert.Equal("producer", exception.ParamName);
    }

    [Fact]
    public void ReconnectingEndedEventArgsKeepsItsReasonAndException()
    {
        var error = new InvalidOperationException("boom");
        var withError = new ReconnectingEndedEventArgs("refused", error);
        Assert.Equal("refused", withError.Reason);
        Assert.Same(error, withError.Exception);
        Assert.IsAssignableFrom<EventArgs>(withError);

        var withoutError = new ReconnectingEndedEventArgs("refused", null);
        Assert.Null(withoutError.Exception);

        Assert.Equal(
            "reason",
            Assert.Throws<ArgumentNullException>(() => new ReconnectingEndedEventArgs(null!, null)).ParamName);
    }

    private sealed class FakeStatusChange : IProducerStatusChange
    {
        public IProducer Producer => throw new NotSupportedException();

        public IMessageTimestamp Timestamps => throw new NotSupportedException();

        public bool IsDown => false;

        public bool IsDelayed => false;

        public ProducerStatusReason ProducerStatusReason => ProducerStatusReason.DownOther;
    }

    private sealed class FakeSession : IOddsFeedSession
    {
        public IOddsFeed Feed => throw new NotSupportedException();

        public string Name => "fake";

        public event EventHandler<Oddin.OddsFeedSdk.AMQP.EventArguments.RawMessageEventArgs>? OnRawFeedMessageReceived
        {
            add { }
            remove { }
        }

        public event EventHandler<Oddin.OddsFeedSdk.AMQP.EventArguments.UnparsableMessageEventArgs>?
            OnUnparsableMessageReceived
        {
            add { }
            remove { }
        }

        public event EventHandler<Oddin.OddsFeedSdk.AMQP.EventArguments.OddsChangeEventArgs<ISportEvent>>? OnOddsChange
        {
            add { }
            remove { }
        }

        public event EventHandler<Oddin.OddsFeedSdk.AMQP.EventArguments.BetStopEventArgs<ISportEvent>>? OnBetStop
        {
            add { }
            remove { }
        }

        public event EventHandler<Oddin.OddsFeedSdk.AMQP.EventArguments.BetSettlementEventArgs<ISportEvent>>?
            OnBetSettlement
        {
            add { }
            remove { }
        }

        public event EventHandler<Oddin.OddsFeedSdk.AMQP.EventArguments.RollbackBetSettlementEventArgs<ISportEvent>>?
            OnRollbackBetSettlement
        {
            add { }
            remove { }
        }

        public event EventHandler<Oddin.OddsFeedSdk.AMQP.EventArguments.RollbackBetCancelEventArgs<ISportEvent>>?
            OnRollbackBetCancel
        {
            add { }
            remove { }
        }

        public event EventHandler<Oddin.OddsFeedSdk.AMQP.EventArguments.BetCancelEventArgs<ISportEvent>>? OnBetCancel
        {
            add { }
            remove { }
        }

        public event EventHandler<Oddin.OddsFeedSdk.AMQP.EventArguments.FixtureChangeEventArgs<ISportEvent>>?
            OnFixtureChange
        {
            add { }
            remove { }
        }
    }

    private sealed class FakeProducer : IProducer
    {
        public int Id => 5;

        public string Name => "producer";

        public string Description => "description";

        public long LastMessageTimestamp => 0;

        public bool IsAvailable => true;

        public bool IsDisabled => false;

        public bool IsProducerDown => false;

        public string ApiUrl => "https://api.example.invalid";

        public IEnumerable<ProducerScope> ProducerScopes => [];

        public long LastProcessedMessageGenTimestamp => 0;

        public long ProcessingQueDelay => 0;

        public long TimestampForRecovery => 0;

        public int StatefulRecoveryWindowInMinutes => 0;

        public IRecoveryInfo? RecoveryInfo => null;
    }
}
