using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Producers;

public partial class ProducersTest
{
    [Fact]
    public async Task WhoamiSaysWhoTheTokenBelongsTo()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var client = new ApiClient(
            new ApiReader(transport, settings, new LastSuccess()),
            settings,
            new ApiResults(NullLoggerFactory.Instance));

        var bookmaker = Bookmaker.From(await client.GetWhoAmIAsync(CancellationToken.None));

        Assert.Equal(53, bookmaker.BookmakerId);
        Assert.Equal("/oddinfeed/53", bookmaker.VirtualHost);
        // a time without a zone, read in the machine's zone as 0.0.x read it
        Assert.Equal(new DateTime(2099, 12, 31, 23, 59, 59), bookmaker.ExpireAt);
        Assert.Equal("of-sdk-53-7", bookmaker.ConnectionName(7));
        var expiry = new DateTimeOffset(bookmaker.ExpireAt);
        Assert.False(bookmaker.ExpiresSoon(expiry.AddDays(-8)));
        Assert.False(bookmaker.ExpiresSoon(expiry.AddDays(-7)));
        Assert.True(bookmaker.ExpiresSoon(expiry.AddDays(-6)));
        // the expiry is a value, so a change of the copy cannot reach the record
        var copy = bookmaker.ExpireAt;
        copy = copy.AddDays(1);
        Assert.Equal(expiry, new DateTimeOffset(bookmaker.ExpireAt));
        Assert.Equal("of-sdk-53--1", bookmaker.ConnectionName(null));
    }

    [Theory]
    [InlineData("expire_at=\"2099-12-31T23:59:59\"")]
    [InlineData("bookmaker_id=\"53\"")]
    [InlineData("virtual_host=\"/oddinfeed/53\"")]
    public async Task WhoamiWithoutWhatTheFeedNeedsFailsTheStartup(string attribute)
    {
        await using var api = await FakeRestServer.StartAsync();
        var whoami = Fixtures.Read("rest/whoami/bookmaker_details.xml");
        Assert.Contains(" " + attribute, whoami, StringComparison.Ordinal);
        api.Respond(
            RestTestSupport.Route("/users/whoami"),
            new Reply(200, whoami.Replace(" " + attribute, string.Empty, StringComparison.Ordinal)));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var client = new ApiClient(
            new ApiReader(transport, settings, new LastSuccess()),
            settings,
            new ApiResults(NullLoggerFactory.Instance));

        var thrown = await Assert.ThrowsAsync<CommunicationException>(
            async () => Bookmaker.From(await client.GetWhoAmIAsync(CancellationToken.None)));

        Assert.Equal(
            "Failed to init odds feed: whoami answered without " + attribute[..attribute.IndexOf('=')],
            thrown.Message);
    }

    [Fact]
    public async Task AnIdThatIsNotANumberReusesTheApiClientsMessage()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route("/users/whoami"),
            new Reply(
                200,
                "<bookmaker_details response_code=\"OK\" expire_at=\"2099-12-31T23:59:59\" bookmaker_id=\"one\""
                + " virtual_host=\"/oddinfeed/53\"/>"));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings);
        var client = new ApiClient(
            new ApiReader(transport, settings, new LastSuccess()),
            settings,
            new ApiResults(NullLoggerFactory.Instance));

        var thrown = await Assert.ThrowsAsync<CommunicationException>(
            async () => Bookmaker.From(await client.GetWhoAmIAsync(CancellationToken.None)));

        Assert.Equal("Failed to init odds feed: bookmaker_id 'one' is not a number the SDK can read", thrown.Message);
        var mapping = Assert.Throws<MappingException>(() => client.GetBookmakerDetails());
        Assert.Equal(thrown.Message, "Failed to init odds feed: " + mapping.Message);
    }

    [Theory]
    [InlineData(DateTimeKind.Unspecified)]
    [InlineData(DateTimeKind.Local)]
    [InlineData(DateTimeKind.Utc)]
    public void ATokenThatNeverExpiresDoesNotExpireSoon(DateTimeKind kind)
    {
        // the zone of the machine must not push the last moment of the calendar out of range
        var bookmaker = new Bookmaker(DateTime.SpecifyKind(DateTime.MaxValue, kind), 53, "/oddinfeed/53");

        Assert.False(bookmaker.ExpiresSoon(new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero)));
    }
}
