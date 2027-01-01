using Oddin.OddsFeedSdk.Dispatch;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Dispatch;

public class DispatcherBaseTest
{
    private static readonly string[] FirstThree = ["first", "second", "third"];
    private static readonly string[] FirstTwo = ["first", "second"];

    [Fact]
    public void EachSubscriberIsCalledOnItsOwnAndAThrowingOneDoesNotStopTheNext()
    {
        var dispatcher = new TestDispatcher();
        var calls = new List<string>();
        var error = new InvalidOperationException("boom");
        EventHandler<EventArgs> handler = (sender, _) =>
        {
            Assert.Same(dispatcher, sender);
            calls.Add("first");
            throw error;
        };
        handler += (sender, _) =>
        {
            Assert.Same(dispatcher, sender);
            calls.Add("second");
        };
        handler += (sender, _) =>
        {
            Assert.Same(dispatcher, sender);
            calls.Add("third");
        };

        dispatcher.Dispatch(handler, EventArgs.Empty, "OnOddsChange");

        Assert.Equal(FirstThree, calls);
        Assert.Equal(1, dispatcher.Failures);
        Assert.Equal("OnOddsChange", dispatcher.FailedHandler);
        Assert.Same(error, dispatcher.Failure);
    }

    [Fact]
    public void TheBaseHandlerFailedDoesNothingAndTheDispatchGoesOn()
    {
        var dispatcher = new SilentDispatcher();
        var calls = new List<string>();
        EventHandler<EventArgs> handler = (_, _) =>
        {
            calls.Add("first");
            throw new InvalidOperationException("boom");
        };
        handler += (_, _) => calls.Add("second");

        dispatcher.Dispatch(handler, EventArgs.Empty, "OnOddsChange");

        Assert.Equal(FirstTwo, calls);
    }

    [Fact]
    public void ANullHandlerDoesNothing()
    {
        var dispatcher = new TestDispatcher();

        dispatcher.Dispatch<EventArgs>(null, EventArgs.Empty, "OnOddsChange");

        Assert.Equal(0, dispatcher.Failures);
    }

    [Fact]
    public void EachSubscriberGetsTheSameEventArgsAndTheDispatcherAsSender()
    {
        var dispatcher = new TestDispatcher();
        var args = new EventArgs();
        var senders = new List<object?>();
        var received = new List<EventArgs>();
        EventHandler<EventArgs> handler = (sender, given) =>
        {
            senders.Add(sender);
            received.Add(given);
        };
        handler += (sender, given) =>
        {
            senders.Add(sender);
            received.Add(given);
        };

        dispatcher.Dispatch(handler, args, "OnOddsChange");

        Assert.Equal(new object?[] { dispatcher, dispatcher }, senders);
        Assert.Equal(2, received.Count);
        Assert.All(received, given => Assert.Same(args, given));
        Assert.Equal(0, dispatcher.Failures);
    }

    private sealed class TestDispatcher : DispatcherBase
    {
        internal string? FailedHandler { get; private set; }

        internal Exception? Failure { get; private set; }

        internal int Failures { get; private set; }

        private protected override void HandlerFailed(string eventHandlerName, Exception exception)
        {
            Failures++;
            FailedHandler = eventHandlerName;
            Failure = exception;
        }
    }

    private sealed class SilentDispatcher : DispatcherBase
    {
    }
}
