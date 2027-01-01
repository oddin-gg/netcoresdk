using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Internal.Session;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.Sessions.Abstractions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Session;

/// <summary>The session builder, as 1.1's: one session per builder, and the registry it fills.</summary>
public class SessionBuilderTest : IDisposable
{
    private static readonly int[] OneTwoThree = [1, 2, 3];

    private readonly FakeFeed _feed = new();
    private readonly SessionRegistry _registry;
    private readonly SessionBuilder _builder;

    public SessionBuilderTest()
    {
        _registry = new SessionRegistry(_feed, NullLogger.Instance);
        _builder = _registry.CreateBuilder();
    }

    public void Dispose()
    {
        _feed.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void ASessionIsRegisteredWithWhatItWasBuiltWith()
    {
        IOddsFeedSession session = _builder.SetMessageInterest(MessageInterest.LiveMessagesOnly).Build();

        Assert.IsType<OddsFeedSession>(session);
        var spec = Assert.Single(_registry.Open());
        Assert.Same(session, spec);
        Assert.Equal(1, spec.Id);
        Assert.Equal(MessageInterest.LiveMessagesOnly, spec.Interest);
        Assert.Empty(spec.Interest.Events);
        Assert.Same(_feed, spec.Feed);
        Assert.Equal("live", spec.Name);
        Assert.Equal("session 1 (live)", session.ToString());
    }

    [Fact]
    public void TheRegistryNamesASessionByItsIdOnceTheFeedIsOpen()
    {
        IOddsFeedSession first = _registry.CreateBuilder()
            .SetMessageInterest(MessageInterest.HighPriorityMessages)
            .Build();
        IOddsFeedSession second = _registry.CreateBuilder()
            .SetMessageInterest(MessageInterest.LowPriorityMessages)
            .Build();
        Assert.Null(_registry.Session(1));

        _registry.Open();
        Assert.Same(first, _registry.Session(1));
        Assert.Same(second, _registry.Session(2));
        Assert.Null(_registry.Session(0));
        Assert.Null(_registry.Session(3));
    }

    [Fact]
    public void TheBuildersOfAFeedNumberItsSessionsInTheOrderTheyWereBuilt()
    {
        var first = _registry.CreateBuilder();
        var second = _registry.CreateBuilder();

        var sessions = new List<IOddsFeedSession>
        {
            first.SetMessageInterest(MessageInterest.HighPriorityMessages).Build(),
            second.SetMessageInterest(MessageInterest.LowPriorityMessages).Build(),
            _registry.CreateBuilder().SetMessageInterest(MessageInterest.SystemAliveOnlyMessages).Build(),
        };

        var opened = _registry.Open();
        Assert.Equal(OneTwoThree, opened.Select(session => session.Id));
        Assert.Equal(sessions, opened);
        Assert.Equal(2, opened[1].Id);
    }

    [Fact]
    public void OnceTheFeedIsOpenNoSessionCanBeBuilt()
    {
        var before = _registry.CreateBuilder().SetMessageInterest(MessageInterest.LiveMessagesOnly);
        _builder.SetMessageInterest(MessageInterest.AllMessages).Build();
        var taken = _registry.Open();

        var after = _registry.CreateBuilder().SetMessageInterest(MessageInterest.LiveMessagesOnly);
        foreach (ISessionBuilder builder in new[] { before, after })
        {
            var exception = Assert.Throws<InvalidOperationException>(() => builder.Build());
            Assert.Equal("Cannot create a session in an already opened feed!", exception.Message);
        }

        Assert.True(_registry.IsOpen);
        Assert.Single(taken);
    }

    [Fact]
    public void TheArgumentsABuildChecksStillComeFirstOnceTheFeedIsOpen()
    {
        _builder.SetMessageInterest(MessageInterest.AllMessages).Build();
        _registry.Open();

        var withoutInterest = _registry.CreateBuilder();
        var exception = Assert.Throws<ArgumentNullException>(() => withoutInterest.Build());
        Assert.Equal("messageInterest", exception.ParamName);
    }

    [Fact]
    public void AFeedWithoutSessionsStaysUnopenedSoASessionCanStillBeBuilt()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => _registry.Open());
        Assert.Equal("Feed created without sessions", exception.Message);
        Assert.False(_registry.IsOpen);

        _builder.SetMessageInterest(MessageInterest.AllMessages).Build();
        Assert.Single(_registry.Open());
    }

    [Fact]
    public void TheSessionsAreTakenOnceAndAsTheyWere()
    {
        _builder.SetMessageInterest(MessageInterest.AllMessages).Build();
        var taken = _registry.Open();

        var again = Assert.Throws<InvalidOperationException>(() => _registry.Open());
        Assert.Equal("Open cannot be called when the feed is already opened!", again.Message);
        Assert.Throws<NotSupportedException>(() => ((IList<OddsFeedSession>)taken).Add(taken[0]));
        Assert.Throws<NotSupportedException>(() => ((IList<OddsFeedSession>)taken)[0] = taken[0]);
    }
}
