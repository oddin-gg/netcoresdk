using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Internal.Session;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.Sessions.Abstractions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Session;

/// <summary>What Build checks and in which order, as 1.1's builder did.</summary>
public class SessionBuilderChecksTest
{
    private const string AlreadyBuilt =
        "The IOddsFeedSession instance has already been built by the current instance of ISessionBuilder!";

    private const string FeedOpen = "Cannot create a session in an already opened feed!";

    private readonly SessionRegistry _registry = new(new FakeFeed(), NullLogger.Instance);

    [Fact]
    public void AlreadyBuiltIsCheckedBeforeTheInterestAndTheOpenFeed()
    {
        var builder = _registry.CreateBuilder();
        builder.SetMessageInterest(MessageInterest.LiveMessagesOnly).Build();
        _registry.Open();

        // a null interest and an open feed alike: the builder is used up first
        builder.SetMessageInterest(null!);
        var exception = Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.Equal(AlreadyBuilt, exception.Message);
    }

    [Fact]
    public void ANullInterestIsRefusedWithItsParameterNameAndUsesUpTheBuilder()
    {
        var builder = _registry.CreateBuilder();

        var exception = Assert.Throws<ArgumentNullException>(() => builder.Build());
        Assert.Equal("messageInterest", exception.ParamName);

        // the builder is used up even though nothing was built
        var again = Assert.Throws<InvalidOperationException>(
            () => builder.SetMessageInterest(MessageInterest.AllMessages).Build());
        Assert.Equal(AlreadyBuilt, again.Message);
        Assert.False(_registry.IsOpen);
    }

    [Fact]
    public void ANullInterestComesBeforeTheOpenFeed()
    {
        _registry.CreateBuilder().SetMessageInterest(MessageInterest.AllMessages).Build();
        _registry.Open();

        var builder = _registry.CreateBuilder();
        var exception = Assert.Throws<ArgumentNullException>(() => builder.Build());
        Assert.Equal("messageInterest", exception.ParamName);
    }

    [Fact]
    public void TheOpenFeedIsRefusedWithItsMessageAndUsesUpTheBuilder()
    {
        _registry.CreateBuilder().SetMessageInterest(MessageInterest.AllMessages).Build();
        _registry.Open();

        var builder = _registry.CreateBuilder().SetMessageInterest(MessageInterest.LiveMessagesOnly);
        var exception = Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.Equal(FeedOpen, exception.Message);

        var again = Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.Equal(AlreadyBuilt, again.Message);
    }

    [Fact]
    public void ABuildThatSucceedsReturnsTheSessionInTheRegistry()
    {
        var builder = _registry.CreateBuilder();

        IOddsFeedSession session = builder.SetMessageInterest(MessageInterest.AllMessages).Build();

        Assert.IsType<OddsFeedSession>(session);
        Assert.Same(session, Assert.Single(_registry.Open()));
    }

    [Fact]
    public void TheBuilderAndTheRegistryRefuseNullArguments()
    {
        Assert.Equal("registry", Assert.Throws<ArgumentNullException>(() => new SessionBuilder(null!)).ParamName);
        Assert.Equal(
            "feed",
            Assert.Throws<ArgumentNullException>(() => new SessionRegistry(null!, NullLogger.Instance)).ParamName);
        Assert.Equal(
            "logger",
            Assert.Throws<ArgumentNullException>(() => new SessionRegistry(new FakeFeed(), null!)).ParamName);
    }
}
