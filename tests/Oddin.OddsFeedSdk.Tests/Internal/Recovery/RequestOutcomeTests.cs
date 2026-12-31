using Oddin.OddsFeedSdk.Internal.Recovery;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Recovery;

public class RequestOutcomeTests
{
    [Fact]
    public void EachKindKeepsItsFields()
    {
        RequestOutcome accepted = new RequestOutcome.Accepted(202);
        RequestOutcome rejected = new RequestOutcome.StartRejected(404, "range");
        RequestOutcome credentials = new RequestOutcome.CredentialsRejected(401, "denied", 7_000);
        RequestOutcome limited = new RequestOutcome.RateLimited(429, "slow down", 5_000);
        RequestOutcome failed = new RequestOutcome.Failed(503, "unavailable");

        Assert.Equal(new RequestOutcome.Accepted(202), accepted);
        Assert.Equal(202, Assert.IsType<RequestOutcome.Accepted>(accepted).HttpStatus);
        Assert.Null(new RequestOutcome.Accepted(null).HttpStatus);

        var startRejected = Assert.IsType<RequestOutcome.StartRejected>(rejected);
        Assert.Equal(404, startRejected.HttpStatus);
        Assert.Equal("range", startRejected.Message);

        var credentialsRejected = Assert.IsType<RequestOutcome.CredentialsRejected>(credentials);
        Assert.Equal(401, credentialsRejected.HttpStatus);
        Assert.Equal("denied", credentialsRejected.Message);
        Assert.Equal(7_000, credentialsRejected.AtMono);

        var rateLimited = Assert.IsType<RequestOutcome.RateLimited>(limited);
        Assert.Equal(429, rateLimited.HttpStatus);
        Assert.Equal("slow down", rateLimited.Message);
        Assert.Equal(5_000, rateLimited.NotBeforeMono);

        var failure = Assert.IsType<RequestOutcome.Failed>(failed);
        Assert.Equal(503, failure.HttpStatus);
        Assert.Equal("unavailable", failure.Message);
    }
}
