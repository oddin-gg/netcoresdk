using System.Net;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Producers;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Rest;

/// <summary>The bookmaker details and the producers the API client gives the client.</summary>
public partial class ApiClientTests
{
    private static readonly DateTimeOffset ProducerStart = new(2026, 10, 14, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task BookmakerDetailsComeFromTheFixtureAndASecondCallAsksTheApiAgain()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);

        var first = client.GetBookmakerDetails();
        var second = client.GetBookmakerDetails();

        Assert.Equal(53, first.BookmakerId);
        Assert.Equal(new DateTime(2099, 12, 31, 23, 59, 59), first.ExpireAt);
        Assert.Equal("/oddinfeed/53", first.VirtualHost);
        Assert.Equal(53, second.BookmakerId);
        Assert.Equal(
            ["GET /v1/users/whoami", "GET /v1/users/whoami"],
            api.Requests().Select(Wire));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" virtual_host=\"\"")]
    public async Task BookmakerDetailsWithoutAVirtualHostHaveAnEmptyOne(string virtualHostAttribute)
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);
        api.Respond(
            RestTestSupport.Route(Whoami),
            new Reply(
                200,
                "<bookmaker_details response_code=\"OK\" expire_at=\"2099-12-31T23:59:59\" bookmaker_id=\"53\""
                + virtualHostAttribute + "/>"));

        var details = client.GetBookmakerDetails();

        Assert.Equal(53, details.BookmakerId);
        Assert.Equal(string.Empty, details.VirtualHost);
    }

    [Theory]
    [InlineData("", "no bookmaker_id")]
    [InlineData(" bookmaker_id=\"one\"", "'one'")]
    [InlineData(" bookmaker_id=\"2147483648\"", "'2147483648'")]
    public async Task BookmakerDetailsWithoutAReadableIdAreAMappingFailure(string idAttribute, string named)
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = Transport(settings);
        var client = Client(transport, settings);
        api.Respond(
            RestTestSupport.Route(Whoami),
            new Reply(
                200,
                "<bookmaker_details response_code=\"OK\" expire_at=\"2099-12-31T23:59:59\"" + idAttribute + "/>"));

        var failure = Assert.Throws<MappingException>(() => client.GetBookmakerDetails());

        Assert.Contains(named, failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProducersComeFromTheFixtureInTheApiOrderAndASecondCallAsksTheApiAgain()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        var clock = new TimerCountingClock(ProducerStart);
        using var transport = RestTestSupport.Transport(settings, clock);
        var client = Client(transport, settings);

        var first = client.GetProducers().ToList();
        var second = client.GetProducers().ToList();

        Assert.Equal([1, 2], first.Select(producer => producer.Id));
        Assert.Equal(["pre", "live"], first.Select(producer => producer.Name));
        Assert.Equal(["Prematch feed", "Live feed"], first.Select(producer => producer.Description));
        Assert.Equal(
            ["https://api.example.invalid/v1/pre", "https://api.example.invalid/v1/live"],
            first.Select(producer => producer.ApiUrl));
        Assert.Equal([ProducerScope.Prematch], first[0].ProducerScopes);
        Assert.Equal([ProducerScope.Live], first[1].ProducerScopes);
        Assert.Equal([4320, 4320], first.Select(producer => producer.StatefulRecoveryWindowInMinutes));
        Assert.All(first, producer =>
        {
            Assert.IsType<LiveProducer>(producer);
            Assert.True(producer.IsAvailable);
            Assert.False(producer.IsDisabled);
            Assert.True(producer.IsProducerDown);
            Assert.Equal(0, producer.LastMessageTimestamp);
            Assert.Equal(0, producer.LastProcessedMessageGenTimestamp);
            Assert.Equal(ProducerStart.ToUnixTimeMilliseconds(), producer.ProcessingQueDelay);
            Assert.Equal(0, producer.TimestampForRecovery);
            Assert.Null(producer.RecoveryInfo);
        });
        Assert.Equal([1, 2], second.Select(producer => producer.Id));
        Assert.Equal(
            ["GET /v1/descriptions/producers", "GET /v1/descriptions/producers"],
            api.Requests().Select(Wire));
    }

    [Fact]
    public async Task EveryPropertyOfAProducerIsTheListsActiveAndNot()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        var clock = new TimerCountingClock(ProducerStart);
        using var transport = RestTestSupport.Transport(settings, clock);
        var client = Client(transport, settings);
        api.Respond(
            RestTestSupport.Route(Producers),
            new Reply(
                200,
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <producers response_code="OK">
                    <producer id="1" name="pre" description="Prematch feed" api_url="https://api.example.invalid/v1/pre" active="true" scope="prematch" stateful_recovery_window_in_minutes="4320"/>
                    <producer id="2" name="live" description="Live feed" api_url="https://api.example.invalid/v1/live" active="false" scope="live|prematch" stateful_recovery_window_in_minutes="60"/>
                </producers>
                """));

        var producers = client.GetProducers().ToList();

        Assert.Equal(2, producers.Count);
        var active = producers[0];
        Assert.IsType<LiveProducer>(active);
        Assert.Equal(1, active.Id);
        Assert.Equal("pre", active.Name);
        Assert.Equal("Prematch feed", active.Description);
        Assert.Equal("https://api.example.invalid/v1/pre", active.ApiUrl);
        Assert.True(active.IsAvailable);
        Assert.False(active.IsDisabled);
        Assert.True(active.IsProducerDown);
        Assert.Equal(0, active.LastMessageTimestamp);
        Assert.Equal(0, active.LastProcessedMessageGenTimestamp);
        Assert.Equal(ProducerStart.ToUnixTimeMilliseconds(), active.ProcessingQueDelay);
        Assert.Equal(0, active.TimestampForRecovery);
        Assert.Equal(4320, active.StatefulRecoveryWindowInMinutes);
        Assert.Null(active.RecoveryInfo);
        Assert.Equal([ProducerScope.Prematch], active.ProducerScopes);

        var inactive = producers[1];
        Assert.IsType<LiveProducer>(inactive);
        Assert.Equal(2, inactive.Id);
        Assert.Equal("live", inactive.Name);
        Assert.Equal("Live feed", inactive.Description);
        Assert.Equal("https://api.example.invalid/v1/live", inactive.ApiUrl);
        Assert.False(inactive.IsAvailable);
        Assert.True(inactive.IsDisabled);
        Assert.True(inactive.IsProducerDown);
        Assert.Equal(0, inactive.LastMessageTimestamp);
        Assert.Equal(0, inactive.LastProcessedMessageGenTimestamp);
        Assert.Equal(ProducerStart.ToUnixTimeMilliseconds(), inactive.ProcessingQueDelay);
        Assert.Equal(0, inactive.TimestampForRecovery);
        Assert.Equal(60, inactive.StatefulRecoveryWindowInMinutes);
        Assert.Null(inactive.RecoveryInfo);
        Assert.Equal([ProducerScope.Live, ProducerScope.Prematch], inactive.ProducerScopes);
    }

    [Fact]
    public async Task AProducerStaysAsItWasWhenTheApiAnswersAnotherList()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost);
        var clock = new TimerCountingClock(ProducerStart);
        using var transport = RestTestSupport.Transport(settings, clock);
        var client = Client(transport, settings);

        var first = client.GetProducers().ToList();
        api.Respond(
            RestTestSupport.Route(Producers),
            new Reply(
                200,
                """
                <?xml version="1.0" encoding="UTF-8"?>
                <producers response_code="OK">
                    <producer id="1" name="changed" description="Changed feed" api_url="https://api.example.invalid/v1/changed" active="false" scope="live" stateful_recovery_window_in_minutes="60"/>
                </producers>
                """));
        var second = client.GetProducers().ToList();

        Assert.Equal(2, first.Count);
        var kept = first[0];
        Assert.Equal(1, kept.Id);
        Assert.Equal("pre", kept.Name);
        Assert.Equal("Prematch feed", kept.Description);
        Assert.Equal("https://api.example.invalid/v1/pre", kept.ApiUrl);
        Assert.True(kept.IsAvailable);
        Assert.False(kept.IsDisabled);
        Assert.Equal([ProducerScope.Prematch], kept.ProducerScopes);
        Assert.Equal(4320, kept.StatefulRecoveryWindowInMinutes);

        var changed = Assert.Single(second);
        Assert.Equal("changed", changed.Name);
        Assert.False(changed.IsAvailable);
        Assert.True(changed.IsDisabled);
        Assert.NotSame(kept, changed);
        Assert.Equal(
            ["GET /v1/descriptions/producers", "GET /v1/descriptions/producers"],
            api.Requests().Select(Wire));
    }

    [Fact]
    public async Task A500IsTheCommunicationExceptionItself()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Whoami), new Reply(500, string.Empty));
        api.Respond(RestTestSupport.Route(Producers), new Reply(500, string.Empty));
        var settings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(5));

        var detailsClock = new TimerCountingClock(ProducerStart);
        using (var transport = RestTestSupport.Transport(settings, detailsClock))
        {
            var client = Client(transport, settings);
            var call = Task.Run(() => client.GetBookmakerDetails());
            await AdvanceWhileRunningAsync(call, detailsClock, "the bookmaker details");
            var failure = await FailureOf(call);
            Assert.Equal(HttpStatusCode.InternalServerError, failure.ResponseCode);
        }

        var producersClock = new TimerCountingClock(ProducerStart);
        using (var transport = RestTestSupport.Transport(settings, producersClock))
        {
            var client = Client(transport, settings);
            var call = Task.Run(() => client.GetProducers());
            await AdvanceWhileRunningAsync(call, producersClock, "the producers");
            var failure = await FailureOf(call);
            Assert.Equal(HttpStatusCode.InternalServerError, failure.ResponseCode);
        }
    }

    private static async Task AdvanceWhileRunningAsync(Task call, TimerCountingClock clock, string what)
    {
        var next = 1;
        while (true)
        {
            var pause = clock.WaitForTimerAsync(next);
            var finished = await Task.WhenAny(call, pause).OrHang(what);
            if (ReferenceEquals(finished, call))
                return;
            clock.Advance(await pause);
            next++;
        }
    }

    private static async Task<CommunicationException> FailureOf(Task call)
    {
        try
        {
            await call;
        }
        catch (CommunicationException failure)
        {
            return failure;
        }

        throw new InvalidOperationException("the call did not fail");
    }
}
