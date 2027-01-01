using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Internal.Session;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Session;

public class OddsFeedSessionTest : IDisposable
{
    private readonly FakeFeed _feed = new();

    public void Dispose()
    {
        _feed.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void ToStringNamesTheSessionAndItsInterestAsJava()
    {
        var session = new OddsFeedSession(2, MessageInterest.LiveMessagesOnly, _feed, NullLogger.Instance);

        Assert.Equal("session 2 (live)", session.ToString());
    }

    [Fact]
    public void TheSessionKeepsItsIdInterestFeedAndName()
    {
        var session = new OddsFeedSession(3, MessageInterest.PrematchMessagesOnly, _feed, NullLogger.Instance);

        Assert.Equal(3, session.Id);
        Assert.Same(MessageInterest.PrematchMessagesOnly, session.Interest);
        Assert.Same(_feed, session.Feed);
        Assert.Equal("prematch", session.Name);
    }

    [Fact]
    public void TheSessionIsBuiltWithItsIdInTheOrderBuilt()
    {
        var registry = new SessionRegistry(_feed, NullLogger.Instance);
        var first = registry.CreateBuilder().SetMessageInterest(MessageInterest.HighPriorityMessages).Build();
        var second = registry.CreateBuilder().SetMessageInterest(MessageInterest.LowPriorityMessages).Build();

        Assert.Equal(1, Assert.IsType<OddsFeedSession>(first).Id);
        Assert.Equal(2, Assert.IsType<OddsFeedSession>(second).Id);
        Assert.Equal("session 1 (high_priority)", first.ToString());
        Assert.Equal("session 2 (low_priority)", second.ToString());
    }

    [Fact]
    public void HandlerFailedLogsAWarningWithTheExceptionAndThrottlesTheRepeatedOnes()
    {
        var log = new CapturingLogger();
        var session = new OddsFeedSession(7, MessageInterest.LiveMessagesOnly, _feed, log);
        var error = new InvalidOperationException("boom");
        EventHandler<EventArgs> handler = (_, _) => throw error;

        for (int i = 0; i < 1_001; i++)
        {
            session.Dispatch(handler, EventArgs.Empty, "OnOddsChange");
        }

        var warnings = log.Lines.Where(line => line.StartsWith("WARN ", StringComparison.Ordinal)).ToList();
        var debugs = log.Lines.Where(line => line.StartsWith("DEBUG ", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.Equal(999, debugs.Count);
        Assert.Contains("OnOddsChange", warnings[0]);
        Assert.Contains("7", warnings[0]);
        Assert.Contains("1 so far", warnings[0]);
        Assert.Contains("OnOddsChange", warnings[1]);
        Assert.Contains("1000 so far", warnings[1]);
        Assert.All(log.Exceptions, exception => Assert.Same(error, exception));
    }

    [Fact]
    public void TheSessionIsTheSenderOfItsDispatch()
    {
        var session = new OddsFeedSession(1, MessageInterest.AllMessages, _feed, NullLogger.Instance);
        object? sender = null;
        EventHandler<EventArgs> handler = (from, _) => sender = from;

        session.Dispatch(handler, EventArgs.Empty, "OnOddsChange");

        Assert.Same(session, sender);
    }

    [Fact]
    public void TheConstructorRefusesNullArguments()
    {
        Assert.Equal(
            "interest",
            Assert.Throws<ArgumentNullException>(
                () => new OddsFeedSession(1, null!, _feed, NullLogger.Instance)).ParamName);
        Assert.Equal(
            "feed",
            Assert.Throws<ArgumentNullException>(
                () => new OddsFeedSession(1, MessageInterest.AllMessages, null!, NullLogger.Instance)).ParamName);
        Assert.Equal(
            "logger",
            Assert.Throws<ArgumentNullException>(
                () => new OddsFeedSession(1, MessageInterest.AllMessages, _feed, null!)).ParamName);
    }
}
