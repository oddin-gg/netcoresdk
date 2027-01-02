using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.Internal.Recovery;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Rest;

/// <summary>The recovery requests: the outcome of each answer, the paths and the pools.</summary>
public class RecoveryRequestsTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 14, 12, 0, 0, TimeSpan.Zero);
    private const string ProducerRecovery = "/pre/recovery/initiate_request";
    private const string LiveRecovery = "/live/recovery/initiate_request";
    private const string EventOdds = "/pre/odds/events/od:match:1/initiate_request";
    private const string EventOdds2 = "/pre/odds/events/od:match:2/initiate_request";
    private const string Summary = "/sports/en/sport_events/od:match:1/summary";
    private const string Whoami = "/users/whoami";

    [Fact]
    public async Task AFourOhFourThatGivesTheRangeAnswerIsRejected()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(ProducerRecovery), new Reply(404, "Supported is only 3 day range"));
        var requests = Requests(api, out var transport);
        using var _ = transport;

        var outcome = await requests.SendAsync(
            Snapshot(1, after: DateTimeOffset.FromUnixTimeMilliseconds(1000)),
            CancellationToken.None).OrHang("the request");

        var rejected = Assert.IsType<RequestOutcome.StartRejected>(outcome);
        Assert.Equal(404, rejected.HttpStatus);
        Assert.Contains("Failed to post data: POST ", rejected.Message, StringComparison.Ordinal);
        Assert.Contains("answered 404", rejected.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AFourOhFourThatIsNotTheRangeAnswerIsNotRejected()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(ProducerRecovery), new Reply(404, string.Empty));
        var requests = Requests(api, out var transport);
        using var _ = transport;

        var first = await requests.SendAsync(Snapshot(1), CancellationToken.None).OrHang("the request");
        var failed = Assert.IsType<RequestOutcome.Failed>(first);
        Assert.Equal(404, failed.HttpStatus);

        api.Respond(RestTestSupport.Route(EventOdds), new Reply(404, "Not Found"));
        var second = await requests.SendAsync(Event(2), CancellationToken.None).OrHang("the request");
        var other = Assert.IsType<RequestOutcome.Failed>(second);
        Assert.Equal(404, other.HttpStatus);
    }

    [Fact]
    public async Task AFourHundredIsNotRejectedWhateverItsBody()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(ProducerRecovery), new Reply(400, string.Empty));
        var requests = Requests(api, out var transport);
        using var _ = transport;

        var first = await requests.SendAsync(Snapshot(1), CancellationToken.None).OrHang("the request");
        Assert.Equal(400, Assert.IsType<RequestOutcome.Failed>(first).HttpStatus);

        api.Respond(RestTestSupport.Route(ProducerRecovery), new Reply(400, "Supported is only 3 day range"));
        var second = await requests.SendAsync(Snapshot(2), CancellationToken.None).OrHang("the request");
        Assert.Equal(400, Assert.IsType<RequestOutcome.Failed>(second).HttpStatus);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(405)]
    [InlineData(408)]
    [InlineData(409)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task AnyOtherAnswerIsNotRejected(int status)
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(ProducerRecovery), new Reply(status, "Supported is only 3 day range"));
        // on the test's clock, which stands: too short for a second attempt, so a 429 or a 5xx is not asked again
        var settings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromMilliseconds(100));
        using var transport = RestTestSupport.Transport(settings);
        var requests = new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);

        var outcome = await requests.SendAsync(Snapshot(1), CancellationToken.None).OrHang("the request");

        var expected = status switch
        {
            401 or 403 => typeof(RequestOutcome.CredentialsRejected),
            429 => typeof(RequestOutcome.RateLimited),
            _ => typeof(RequestOutcome.Failed),
        };
        Assert.IsType(expected, outcome);
        Assert.Equal(status, StatusOf(outcome));
    }

    [Theory]
    [InlineData("Supported is only 3 day range")]
    [InlineData("SUPPORTED IS ONLY 3 DAY RANGE")]
    [InlineData("<response><message>Supported is only 3 day range.</message></response>")]
    public async Task TheRangeAnswerIsReadFromTheBodyWhateverItsCase(string body)
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(ProducerRecovery), new Reply(404, body));
        var requests = Requests(api, out var transport);
        using var _ = transport;

        var outcome = await requests.SendAsync(Snapshot(1), CancellationToken.None).OrHang("the request");

        Assert.IsType<RequestOutcome.StartRejected>(outcome);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Not Found")]
    [InlineData("<response><message>Match not found</message></response>")]
    [InlineData("3 days")]
    public async Task AnyOtherBodyIsNotTheRangeAnswer(string body)
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(ProducerRecovery), new Reply(404, body));
        var requests = Requests(api, out var transport);
        using var _ = transport;

        var outcome = await requests.SendAsync(Snapshot(1), CancellationToken.None).OrHang("the request");

        Assert.Equal(404, Assert.IsType<RequestOutcome.Failed>(outcome).HttpStatus);
    }

    [Fact]
    public async Task AFourOhFourRangeAnswerOfAnEventIsNotRejected()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(EventOdds), new Reply(404, "Supported is only 3 day range"));
        var requests = Requests(api, out var transport);
        using var _ = transport;

        var outcome = await requests.SendAsync(Event(1), CancellationToken.None).OrHang("the request");

        Assert.Equal(404, Assert.IsType<RequestOutcome.Failed>(outcome).HttpStatus);
    }

    [Fact]
    public async Task RetryAfterIsRoundedUpToAMillisecond()
    {
        await using var api = await FakeRestServer.StartAsync();
        var start = new DateTimeOffset(2026, 10, 14, 12, 0, 0, TimeSpan.Zero).AddTicks(5_000);
        var header = (start.ToUnixTimeSeconds() + 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
        api.Respond(
            RestTestSupport.Route(ProducerRecovery),
            new Reply(429, string.Empty).WithHeader("Retry-After", header));
        var clock = new TimerCountingClock(start);
        var settings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(1));
        using var transport = RestTestSupport.Transport(settings, clock);
        var requests = new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);

        var outcome = await requests.SendAsync(Snapshot(1), CancellationToken.None).OrHang("the request");

        var limited = Assert.IsType<RequestOutcome.RateLimited>(outcome);
        Assert.Equal(clock.GetUtcNow().ToUnixTimeMilliseconds() + 2000, limited.NotBeforeMono);
    }

    [Fact]
    public async Task AFailureWithNoAnswerIsNotRejected()
    {
        var handler = new StubHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new IOException("reset")));
        var settings = RestTestSupport.Settings("api.invalid", TimeSpan.FromMilliseconds(100));
        using var transport = RestTestSupport.TransportWith(settings, handler);
        var requests = new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);

        var outcome = await requests.SendAsync(Snapshot(1), CancellationToken.None).OrHang("the request");

        Assert.IsNotType<RequestOutcome.StartRejected>(outcome);
        var failed = Assert.IsType<RequestOutcome.Failed>(outcome);
        Assert.Null(failed.HttpStatus);
    }

    [Theory]
    [InlineData("seconds")]
    [InlineData("unix")]
    [InlineData("date")]
    public async Task TooManyRequestsIsRetriedAtTheTimeForEachForm(string form)
    {
        await using var api = await FakeRestServer.StartAsync();
        var header = form switch
        {
            "seconds" => "3",
            "unix" => (Start.ToUnixTimeSeconds() + 3).ToString(System.Globalization.CultureInfo.InvariantCulture),
            _ => (Start + TimeSpan.FromSeconds(3)).ToUniversalTime().ToString("r", System.Globalization.CultureInfo.InvariantCulture),
        };
        api.Respond(
            RestTestSupport.Route(ProducerRecovery),
            new Reply(429, string.Empty).WithHeader("Retry-After", header),
            new Reply(202, string.Empty));
        var clock = new TimerCountingClock(Start);
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings, clock);
        var requests = new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);

        var call = requests.SendAsync(Snapshot(1), CancellationToken.None);
        await api.AwaitRequestAsync("POST", RestTestSupport.Route(ProducerRecovery));
        var pause = await clock.WaitForTimerAsync(1).OrHang("the pause");

        Assert.Equal(TimeSpan.FromSeconds(3), pause);
        clock.Advance(TimeSpan.FromSeconds(3) - TimeSpan.FromMilliseconds(1));
        Assert.Single(api.Requests());
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var outcome = await call.OrHang("the retried recovery");

        Assert.IsType<RequestOutcome.Accepted>(outcome);
        Assert.Equal(2, api.Requests().Count);
    }

    [Fact]
    public async Task TooManyRequestsOnTheThirdAttemptGivesRateLimitedWithItsTime()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(ProducerRecovery),
            new Reply(429, string.Empty).WithHeader("Retry-After", "1"));
        var clock = new TimerCountingClock(Start);
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings, clock);
        var requests = new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);

        var call = requests.SendAsync(Snapshot(1), CancellationToken.None);
        await api.AwaitRequestAsync("POST", RestTestSupport.Route(ProducerRecovery));
        var firstPause = await clock.WaitForTimerAsync(1).OrHang("the first pause");
        clock.Advance(firstPause);
        await api.AwaitRequestsAsync("POST", RestTestSupport.Route(ProducerRecovery), 2);
        var secondPause = await clock.WaitForTimerAsync(2).OrHang("the second pause");
        clock.Advance(secondPause);
        await api.AwaitRequestsAsync("POST", RestTestSupport.Route(ProducerRecovery), 3);
        var outcome = await call.OrHang("the third answer");

        var limited = Assert.IsType<RequestOutcome.RateLimited>(outcome);
        Assert.Equal(429, limited.HttpStatus);
        Assert.Contains("gave up after 3 attempts", limited.Message, StringComparison.Ordinal);
        var atMono = Start.ToUnixTimeMilliseconds() + (long)(firstPause + secondPause).TotalMilliseconds;
        Assert.Equal(atMono + 1000, limited.NotBeforeMono);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancelOrACloseInThePauseAfterTooManyRequestsGivesRateLimited(bool cancel)
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(ProducerRecovery),
            new Reply(429, string.Empty).WithHeader("Retry-After", "20"),
            new Reply(202, string.Empty));
        var clock = new TimerCountingClock(Start);
        var settings = RestTestSupport.Settings(api.ApiHost);
        var transport = RestTestSupport.Transport(settings, clock);
        var requests = new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var call = requests.SendAsync(Snapshot(1), cancellation.Token);
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(ProducerRecovery));
            await clock.WaitForTimerAsync(1).OrHang("the pause");

            if (cancel)
                await cancellation.CancelAsync();
            else
                transport.Dispose();

            var outcome = await call.OrHang("the rate limited call");
            var limited = Assert.IsType<RequestOutcome.RateLimited>(outcome);
            Assert.Equal(429, limited.HttpStatus);
            Assert.Equal(Start.ToUnixTimeMilliseconds() + 20_000, limited.NotBeforeMono);
        }
        finally
        {
            transport.Dispose();
        }
    }

    [Fact]
    public async Task TooManyRequestsThenAnAttemptCutOffWithoutHeadersGivesFailed()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(ProducerRecovery),
            new Reply(429, string.Empty).WithHeader("Retry-After", "0"),
            new Reply(202, string.Empty).ClosesBeforeStatus());
        var clock = new TimerCountingClock(Start);
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings, clock);
        var requests = new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);

        var call = requests.SendAsync(Snapshot(1), CancellationToken.None);
        await api.AwaitRequestAsync("POST", RestTestSupport.Route(ProducerRecovery));
        var firstPause = await clock.WaitForTimerAsync(1).OrHang("the first pause");
        clock.Advance(firstPause);
        await api.AwaitRequestsAsync("POST", RestTestSupport.Route(ProducerRecovery), 2);
        var secondPause = await clock.WaitForTimerAsync(2).OrHang("the second pause");
        clock.Advance(secondPause);
        await api.AwaitRequestsAsync("POST", RestTestSupport.Route(ProducerRecovery), 3);
        var outcome = await call.OrHang("the failed recovery");

        var failed = Assert.IsType<RequestOutcome.Failed>(outcome);
        Assert.Null(failed.HttpStatus);
        Assert.Contains("gave up after 3 attempts", failed.Message, StringComparison.Ordinal);
        Assert.Equal(3, api.Requests().Count);
    }

    [Fact]
    public async Task RetryAfterSevenDaysIsKeptAndOneSecondMoreIsIgnored()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(ProducerRecovery),
            new Reply(429, string.Empty).WithHeader("Retry-After", "604800"));
        var clock = new TimerCountingClock(Start);
        var settings = RestTestSupport.Settings(api.ApiHost);
        using (var transport = RestTestSupport.Transport(settings, clock))
        {
            var requests = new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);
            var outcome = await requests.SendAsync(Snapshot(1), CancellationToken.None).OrHang("the request");

            var limited = Assert.IsType<RequestOutcome.RateLimited>(outcome);
            Assert.Equal(Start.ToUnixTimeMilliseconds() + 604_800_000, limited.NotBeforeMono);
        }

        api.Respond(
            RestTestSupport.Route(ProducerRecovery),
            new Reply(429, string.Empty).WithHeader("Retry-After", "604801"));
        var logs = new RecordingLoggerFactory();
        using (var transport = RestTestSupport.Transport(settings, clock, loggerFactory: logs))
        {
            var requests = new RecoveryRequests(transport, settings, new LastSuccess(), logs);
            var outcome = await requests.SendAsync(Snapshot(2), CancellationToken.None).OrHang("the request");

            var limited = Assert.IsType<RequestOutcome.RateLimited>(outcome);
            Assert.Equal(Start.ToUnixTimeMilliseconds(), limited.NotBeforeMono);
            var line = Assert.Single(logs.Lines);
            Assert.Equal("Oddin.OddsFeedSdk.Rest", line.Category);
            Assert.Equal(LogLevel.Warning, line.Level);
            Assert.Contains("604801", line.Text, StringComparison.Ordinal);
            Assert.Contains("ignored", line.Text, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(202)]
    [InlineData(401)]
    [InlineData(429)]
    public async Task ACancelledBodyAfterAnAnswerKeepsTheAnswer(int status)
    {
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new BlockingStream(readStarted, release, ignoreCancellation: true);
        var handler = new StubHandler((_, _) =>
        {
            var answer = Response(status, new StreamContent(stream));
            if (status == 429)
                answer.Headers.Add("Retry-After", "5");
            return Task.FromResult(answer);
        });
        var clock = new FakeTimeProvider(Start);
        var settings = RestTestSupport.Settings("api.invalid");
        using var transport = RestTestSupport.TransportWith(settings, handler, clock);
        var last = new LastSuccess();
        var requests = new RecoveryRequests(transport, settings, last, NullLoggerFactory.Instance);
        using var cancellation = new CancellationTokenSource();
        try
        {
            var call = requests.SendAsync(Snapshot(1), cancellation.Token);
            await readStarted.Task.OrHang("the body read");

            await cancellation.CancelAsync();
            release.TrySetResult();
            var outcome = await call.OrHang("the cancelled body");

            var atMono = Start.ToUnixTimeMilliseconds();
            Assert.Equal(1, handler.Calls);
            if (status == 202)
            {
                Assert.Equal(202, Assert.IsType<RequestOutcome.Accepted>(outcome).HttpStatus);
                Assert.Equal(atMono, last.AtMono);
            }
            else if (status == 401)
            {
                var refused = Assert.IsType<RequestOutcome.CredentialsRejected>(outcome);
                Assert.Equal(401, refused.HttpStatus);
                Assert.Equal(atMono, refused.AtMono);
                Assert.Contains("answered 401", refused.Message, StringComparison.Ordinal);
            }
            else
            {
                var limited = Assert.IsType<RequestOutcome.RateLimited>(outcome);
                Assert.Equal(429, limited.HttpStatus);
                Assert.Equal(atMono + 5_000, limited.NotBeforeMono);
                Assert.Contains("the request was given up", limited.Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task ARequestTheApiAcceptedIsAcceptedWhenItsBodyBreaksOff()
    {
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var broken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        broken.SetException(new IOException("the connection broke off"));
        var handler = new StubHandler((_, _) =>
            Task.FromResult(Response(202, new StreamContent(new BlockingStream(readStarted, broken)))));
        var settings = RestTestSupport.Settings("api.invalid");
        using var transport = RestTestSupport.TransportWith(settings, handler, new FakeTimeProvider(Start));
        var last = new LastSuccess();
        var requests = new RecoveryRequests(transport, settings, last, NullLoggerFactory.Instance);

        var outcome = await requests.SendAsync(Snapshot(1), CancellationToken.None).OrHang("the answer");

        await readStarted.Task.OrHang("the body read");
        Assert.Equal(202, Assert.IsType<RequestOutcome.Accepted>(outcome).HttpStatus);
        Assert.Equal(Start.ToUnixTimeMilliseconds(), last.AtMono);
    }

    [Theory]
    [InlineData(202)]
    [InlineData(401)]
    [InlineData(429)]
    public async Task AStalledBodyAfterAnAnswerKeepsTheAnswer(int status)
    {
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new BlockingStream(readStarted, release, ignoreCancellation: true);
        var handler = new StubHandler((_, _) =>
        {
            var answer = Response(status, new StreamContent(stream));
            if (status == 429)
                answer.Headers.Add("Retry-After", "5");
            return Task.FromResult(answer);
        });
        var clock = new FakeTimeProvider(Start);
        var settings = RestTestSupport.Settings("api.invalid", TimeSpan.FromSeconds(10));
        using var transport = RestTestSupport.TransportWith(settings, handler, clock);
        var last = new LastSuccess();
        var requests = new RecoveryRequests(transport, settings, last, NullLoggerFactory.Instance);
        try
        {
            var call = requests.SendAsync(Snapshot(1), CancellationToken.None);
            await readStarted.Task.OrHang("the body read");

            clock.Advance(TimeSpan.FromSeconds(10));
            var outcome = await call.OrHang("the stalled body");

            var atMono = Start.ToUnixTimeMilliseconds() + 10_000;
            Assert.Equal(1, handler.Calls);
            if (status == 202)
            {
                Assert.Equal(202, Assert.IsType<RequestOutcome.Accepted>(outcome).HttpStatus);
                Assert.Equal(atMono, last.AtMono);
            }
            else if (status == 401)
            {
                var refused = Assert.IsType<RequestOutcome.CredentialsRejected>(outcome);
                Assert.Equal(401, refused.HttpStatus);
                Assert.Equal(atMono, refused.AtMono);
                Assert.Contains("answered 401", refused.Message, StringComparison.Ordinal);
            }
            else
            {
                var limited = Assert.IsType<RequestOutcome.RateLimited>(outcome);
                Assert.Equal(429, limited.HttpStatus);
                Assert.Equal(atMono + 5_000, limited.NotBeforeMono);
                Assert.Contains("not done within 10000 ms", limited.Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(202)]
    [InlineData(401)]
    [InlineData(403)]
    public async Task AtMonoIsTheClockAtTheEndOfTheAttempt(int status)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return Response(status, new ByteArrayContent(Array.Empty<byte>()));
        });
        var clock = new FakeTimeProvider(Start);
        var settings = RestTestSupport.Settings("api.invalid");
        using var transport = RestTestSupport.TransportWith(settings, handler, clock);
        var last = new LastSuccess();
        var requests = new RecoveryRequests(transport, settings, last, NullLoggerFactory.Instance);

        var call = requests.SendAsync(Snapshot(1), CancellationToken.None);
        await entered.Task.OrHang("the request");
        clock.Advance(TimeSpan.FromSeconds(5));
        release.TrySetResult();
        var outcome = await call.OrHang("the answer");

        var expected = Start.ToUnixTimeMilliseconds() + 5000;
        if (status == 202)
        {
            Assert.IsType<RequestOutcome.Accepted>(outcome);
            Assert.Equal(expected, last.AtMono);
            Assert.Equal(expected, requests.LastSuccessAt);
        }
        else
        {
            var refused = Assert.IsType<RequestOutcome.CredentialsRejected>(outcome);
            Assert.Equal(status, refused.HttpStatus);
            Assert.Equal(expected, refused.AtMono);
            Assert.Equal(0, last.AtMono);
        }
    }

    [Fact]
    public async Task LastSuccessNeverGoesBackAndIsSetBeforeSendAsyncReturns()
    {
        var last = new LastSuccess();
        var writers = Enumerable.Range(0, 8)
            .Select(seed => Task.Run(() =>
            {
                var random = new Random(seed);
                var values = Enumerable.Range(1, 2000).OrderBy(_ => random.Next()).ToArray();
                foreach (var value in values)
                    last.Record(value);
            }))
            .ToArray();
        await Task.WhenAll(writers).OrHang("the writers");

        Assert.Equal(2000, last.AtMono);
        last.Record(1999);
        Assert.Equal(2000, last.AtMono);

        await using var api = await FakeRestServer.StartAsync();
        var clock = new FakeTimeProvider(Start);
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings, clock);
        var success = new LastSuccess();
        var requests = new RecoveryRequests(transport, settings, success, NullLoggerFactory.Instance);

        var outcome = await requests.SendAsync(Snapshot(1), CancellationToken.None).OrHang("the request");

        Assert.IsType<RequestOutcome.Accepted>(outcome);
        Assert.Equal(Start.ToUnixTimeMilliseconds(), success.AtMono);
        Assert.Equal(Start.ToUnixTimeMilliseconds(), requests.LastSuccessAt);
    }

    [Fact]
    public async Task ARepeatedRecoveryCarriesTheSameRequestId()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(
            RestTestSupport.Route(ProducerRecovery),
            new Reply(503, string.Empty),
            new Reply(202, string.Empty));
        var clock = new TimerCountingClock(Start);
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings, clock);
        var requests = new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);

        var call = requests.SendAsync(Snapshot(42), CancellationToken.None);
        await api.AwaitRequestAsync("POST", RestTestSupport.Route(ProducerRecovery));
        var pause = await clock.WaitForTimerAsync(1).OrHang("the pause");
        clock.Advance(pause);
        var outcome = await call.OrHang("the repeated recovery");

        Assert.IsType<RequestOutcome.Accepted>(outcome);
        var recorded = api.Requests();
        Assert.Equal(2, recorded.Count);
        Assert.All(recorded, request =>
        {
            Assert.Contains("request_id=42", request.Query, StringComparison.Ordinal);
            Assert.Equal(request.RawTarget, recorded[0].RawTarget);
        });
    }

    [Fact]
    public async Task PoolsDoNotBlockEachOtherThroughRecoveryRequests()
    {
        await using var api = await FakeRestServer.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.RespondWith(request =>
        {
            if (request.Path == RestTestSupport.Route(Summary))
                return new Reply(200, "<ok/>").After(release.Task);
            if (request.Method == "POST" && request.Path.EndsWith("/initiate_request", StringComparison.Ordinal))
                return new Reply(202, string.Empty).After(release.Task);
            return null;
        });
        var clock = new FakeTimeProvider(Start);
        var settings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromSeconds(20), restConcurrencyLimit: 1);
        using var transport = RestTestSupport.Transport(settings, clock);
        var requests = new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);
        try
        {
            var data = transport.CallAsync(HttpMethod.Get, Pool.Data, Summary, true, true, CancellationToken.None);
            var event1 = requests.SendAsync(Event(1, "pre", "od:match:1"), CancellationToken.None);
            var event2 = requests.SendAsync(Event(2, "pre", "od:match:2"), CancellationToken.None);
            var snapshot1 = requests.SendAsync(Snapshot(3, "pre"), CancellationToken.None);
            var snapshot2 = requests.SendAsync(Snapshot(4, "live"), CancellationToken.None);

            await api.AwaitRequestAsync("GET", RestTestSupport.Route(Summary));
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(EventOdds));
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(EventOdds2));
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(ProducerRecovery));
            await api.AwaitRequestAsync("POST", RestTestSupport.Route(LiveRecovery));

            release.TrySetResult();
            Assert.True((await data.OrHang("the data load")).Succeeded);
            Assert.IsType<RequestOutcome.Accepted>(await event1.OrHang("the first event recovery"));
            Assert.IsType<RequestOutcome.Accepted>(await event2.OrHang("the second event recovery"));
            Assert.IsType<RequestOutcome.Accepted>(await snapshot1.OrHang("the first snapshot recovery"));
            Assert.IsType<RequestOutcome.Accepted>(await snapshot2.OrHang("the second snapshot recovery"));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EachKindOfRecoveryTakesThePermitsOfItsOwnPool(bool ofAnEvent)
    {
        var release = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = 0;
        var handler = new StubHandler((request, _) =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/initiate_request", StringComparison.Ordinal))
                return Task.FromResult(Response(200, new ByteArrayContent([])));
            if (Interlocked.Increment(ref held) == 2)
                bothHeld.TrySetResult();
            return release.Task;
        });
        var clock = new FakeTimeProvider(Start);
        var settings = RestTestSupport.Settings("api.invalid", TimeSpan.FromSeconds(10), restConcurrencyLimit: 1);
        using var transport = RestTestSupport.TransportWith(settings, handler, clock);
        var requests = new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);
        var own = ofAnEvent ? Pool.Recovery : Pool.Producer;
        IOutbox.Call Request(long id) => ofAnEvent ? Event(id) : Snapshot(id);

        var first = requests.SendAsync(Request(1), CancellationToken.None);
        var second = requests.SendAsync(Request(2), CancellationToken.None);
        await bothHeld.Task.OrHang("the two requests on the wire");
        foreach (var pool in Enum.GetValues<Pool>().Where(pool => pool != own))
        {
            var free = await transport
                .CallAsync(HttpMethod.Get, pool, Summary, true, true, CancellationToken.None)
                .OrHang("a call of the pool " + pool);
            Assert.True(free.Succeeded);
        }

        var sent = handler.Calls;
        var third = requests.SendAsync(Request(3), CancellationToken.None);
        var waiting = transport.CallAsync(HttpMethod.Get, own, Summary, true, true, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(10));

        var failed = Assert.IsType<RequestOutcome.Failed>(await third.OrHang("the third request"));
        Assert.Null(failed.HttpStatus);
        Assert.EndsWith("not done within 10000 ms, waiting for its turn", failed.Message, StringComparison.Ordinal);
        Assert.Equal(0, (await waiting.OrHang("the other call of the pool")).Status);
        Assert.Equal(sent, handler.Calls);

        Assert.IsType<RequestOutcome.Failed>(await first.OrHang("the first request"));
        Assert.IsType<RequestOutcome.Failed>(await second.OrHang("the second request"));
    }

    [Fact]
    public async Task PathAndQueryEncodingAndNodeIdLeftOut()
    {
        Assert.Equal("od:match:1", ApiPath.Segment("od:match:1"));
        Assert.Equal("od:dynamic_outcomes:27%7Cv1", ApiPath.Segment("od:dynamic_outcomes:27|v1"));
        Assert.Equal("a%2Fb%20c", ApiPath.Segment("a/b c"));
        Assert.Equal("-._~!$&'()*+,;=:@", ApiPath.Segment("-._~!$&'()*+,;=:@"));
        Assert.Equal("%C5%BE%25%3F%23", ApiPath.Segment("\u017e%?#"));

        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost, nodeId: null);
        using var transport = RestTestSupport.Transport(settings);
        var requests = new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);

        Assert.IsType<RequestOutcome.Accepted>(await requests.SendAsync(
            Snapshot(5, "pre", DateTimeOffset.FromUnixTimeMilliseconds(1000)), CancellationToken.None).OrHang("the request"));
        Assert.IsType<RequestOutcome.Accepted>(await requests.SendAsync(
            Event(6, "live", "od:match:1", stateful: true), CancellationToken.None).OrHang("the request"));
        Assert.IsType<RequestOutcome.Accepted>(await requests.SendAsync(
            Event(7, "pre", "od:a b/c:2"), CancellationToken.None).OrHang("the request"));
        Assert.IsType<RequestOutcome.Accepted>(await requests.SendAsync(
            Snapshot(8, "a b/c"), CancellationToken.None).OrHang("the request"));

        var recorded = api.Requests();
        Assert.Equal(
            [
                "/v1/pre/recovery/initiate_request?request_id=5&after=1000",
                "/v1/live/stateful_messages/events/od:match:1/initiate_request?request_id=6",
                "/v1/pre/odds/events/od:a%20b%2Fc:2/initiate_request?request_id=7",
                "/v1/a%20b%2Fc/recovery/initiate_request?request_id=8",
            ],
            recorded.Select(request => request.RawTarget));

        var withNode = RestTestSupport.Settings(api.ApiHost, nodeId: 7);
        using var nodeTransport = RestTestSupport.Transport(withNode);
        var nodeRequests = new RecoveryRequests(nodeTransport, withNode, new LastSuccess(), NullLoggerFactory.Instance);
        Assert.IsType<RequestOutcome.Accepted>(await nodeRequests.SendAsync(
            Snapshot(9, "pre", DateTimeOffset.FromUnixTimeMilliseconds(1000)), CancellationToken.None).OrHang("the request"));
        Assert.IsType<RequestOutcome.Accepted>(await nodeRequests.SendAsync(
            Event(10, "pre", "od:match:1"), CancellationToken.None).OrHang("the request"));
        Assert.IsType<RequestOutcome.Accepted>(await nodeRequests.SendAsync(
            Event(11, "live", "od:match:1", stateful: true), CancellationToken.None).OrHang("the request"));
        Assert.Equal(
            [
                "/v1/pre/recovery/initiate_request?request_id=9&node_id=7&after=1000",
                "/v1/pre/odds/events/od:match:1/initiate_request?request_id=10&node_id=7",
                "/v1/live/stateful_messages/events/od:match:1/initiate_request?request_id=11&node_id=7",
            ],
            api.Requests().Skip(4).Select(request => request.RawTarget));
    }

    [Fact]
    public async Task NoMessageHoldsTheTokenWhenExceptionTextOrUriDoes()
    {
        const string token = "s3cr3t-token-value";
        var handler = new StubHandler((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("the network failed for " + token)));
        var settings = RestTestSupport.Settings("api.invalid", TimeSpan.FromMilliseconds(100), accessToken: token);
        using (var transport = RestTestSupport.TransportWith(settings, handler))
        {
            var result = await transport
                .CallAsync(HttpMethod.Post, Pool.Data, "/replay/play", false, false, CancellationToken.None)
                .OrHang("the failed call");
            Assert.DoesNotContain(token, result.Why, StringComparison.Ordinal);
            Assert.Contains(TokenMask.Token, result.Why, StringComparison.Ordinal);
        }

        using (var transport = RestTestSupport.TransportWith(settings, handler))
        {
            var requests = new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);
            var outcome = await requests.SendAsync(Snapshot(2, token), CancellationToken.None).OrHang("the request");
            var failed = Assert.IsType<RequestOutcome.Failed>(outcome);
            Assert.DoesNotContain(token, failed.Message, StringComparison.Ordinal);
            Assert.Contains(TokenMask.Token, failed.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AnAddressOverTheLongestTextIsCutAndTheReasonAfterItStaysWhole()
    {
        const string host = "api.invalid";
        string prefix = "https://" + host + "/v1/";
        string suffix = "/recovery/initiate_request?request_id=1&node_id=7";
        var settings = RestTestSupport.Settings(host);
        var handler = new StubHandler((_, _) => Task.FromResult(Response(400, new ByteArrayContent([]))));
        using var transport = RestTestSupport.TransportWith(settings, handler);
        var requests = new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);

        string exactProducer = new('p', Quoted.MaxTextLength - prefix.Length - suffix.Length);
        string exact = prefix + exactProducer + suffix;
        Assert.Equal(Quoted.MaxTextLength, exact.Length);
        var unchanged = await requests.SendAsync(Snapshot(1, exactProducer), CancellationToken.None)
            .OrHang("the exact request");
        Assert.Equal(
            "Failed to post data: POST " + exact + ": answered 400",
            Assert.IsType<RequestOutcome.Failed>(unchanged).Message);

        string longerProducer = exactProducer + "p";
        string longer = prefix + longerProducer + suffix;
        Assert.Equal(Quoted.MaxTextLength + 1, longer.Length);
        var cut = await requests.SendAsync(Snapshot(1, longerProducer), CancellationToken.None)
            .OrHang("the longer request");
        var message = Assert.IsType<RequestOutcome.Failed>(cut).Message;
        Assert.Equal(
            "Failed to post data: POST " + Quoted.Short(longer, Quoted.MaxTextLength) + ": answered 400",
            message);
        Assert.EndsWith(": answered 400", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATokenAcrossTheCutOfAnAddressLeavesNoPartOfItself()
    {
        const string host = "api.invalid";
        const string token = "QzXwVuTrSqPoNmLkJiHg";
        string prefix = "https://" + host + "/v1/";
        string suffix = "/recovery/initiate_request?request_id=1&node_id=7";
        string producer = new string('a', 497 - prefix.Length) + token + "tail";
        string address = prefix + producer + suffix;
        Assert.Equal(497, address.IndexOf(token, StringComparison.Ordinal));
        Assert.True(address.Length > Quoted.MaxTextLength);
        var settings = RestTestSupport.Settings(host, accessToken: token);
        var handler = new StubHandler((_, _) => Task.FromResult(Response(400, new ByteArrayContent([]))));
        using var transport = RestTestSupport.TransportWith(settings, handler);
        var requests = new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);

        var outcome = await requests.SendAsync(Snapshot(1, producer), CancellationToken.None)
            .OrHang("the request");

        var message = Assert.IsType<RequestOutcome.Failed>(outcome).Message;
        Assert.Contains(TokenMask.Token, message, StringComparison.Ordinal);
        Assert.DoesNotContain(token[..4], message, StringComparison.Ordinal);
        Assert.EndsWith(": answered 400", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOutcomeHidesATokenThatItsAddressHoldsEncoded()
    {
        const string token = "s3cr3t/token+value";
        var settings = RestTestSupport.Settings("api.invalid", accessToken: token);
        var handler = new StubHandler((_, _) => Task.FromResult(Response(400, new ByteArrayContent([]))));
        using var transport = RestTestSupport.TransportWith(settings, handler);
        var requests = new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);

        var outcome = await requests
            .SendAsync(Snapshot(1, token), CancellationToken.None)
            .OrHang("the request");

        Assert.Equal(
            "Failed to post data: POST https://api.invalid/v1/" + TokenMask.Token
            + "/recovery/initiate_request?request_id=1&node_id=7: answered 400",
            Assert.IsType<RequestOutcome.Failed>(outcome).Message);
    }

    [Fact]
    public async Task AnOkCheckRecordsTheEndOfTheAttemptAndEachCheckSendsItsOwnRequest()
    {
        await using var api = await FakeRestServer.StartAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        api.RespondWith(request =>
        {
            if (request.Method == "GET" && request.Path == RestTestSupport.Route(Whoami))
            {
                entered.TrySetResult();
                return new Reply(200, Fixtures.Read("rest/whoami/bookmaker_details.xml")).After(release.Task);
            }

            return null;
        });
        var clock = new FakeTimeProvider(Start);
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings, clock);
        var last = new LastSuccess();
        var requests = new RecoveryRequests(transport, settings, last, NullLoggerFactory.Instance);

        var call = requests.CheckCredentialsAsync(CancellationToken.None);
        await entered.Task.OrHang("the who-am-I request");
        clock.Advance(TimeSpan.FromSeconds(5));
        release.TrySetResult();
        await call.OrHang("the check");

        Assert.Equal(Start.ToUnixTimeMilliseconds() + 5000, last.AtMono);
        Assert.Equal(last.AtMono, requests.LastSuccessAt);
        var first = Assert.Single(api.Requests());
        Assert.Equal("GET", first.Method);
        Assert.Equal("/v1/users/whoami", first.Path);

        await requests.CheckCredentialsAsync(CancellationToken.None).OrHang("the second check");
        var recorded = api.Requests();
        Assert.Equal(2, recorded.Count);
        Assert.All(recorded, request =>
        {
            Assert.Equal("GET", request.Method);
            Assert.Equal("/v1/users/whoami", request.Path);
        });
    }

    [Theory]
    [InlineData(401, "")]
    [InlineData(403, "")]
    [InlineData(404, "")]
    [InlineData(200, "<bookmaker_details response_code=\"FORBIDDEN\"/>")]
    [InlineData(200, "<bookmaker_details")]
    public async Task AFailedCheckLeavesLastSuccessAsItWas(int status, string body)
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Whoami), new Reply(status, body));
        var settings = RestTestSupport.Settings(api.ApiHost);
        using var transport = RestTestSupport.Transport(settings, new FakeTimeProvider(Start));
        var last = new LastSuccess();
        long before = Start.ToUnixTimeMilliseconds() - 5_000;
        last.Record(before);
        var requests = new RecoveryRequests(transport, settings, last, NullLoggerFactory.Instance);

        await Assert.ThrowsAsync<CommunicationException>(
            () => requests.CheckCredentialsAsync(CancellationToken.None).OrHang("the failed check"));

        Assert.Equal(before, last.AtMono);
        Assert.Equal(before, requests.LastSuccessAt);
    }

    [Fact]
    public async Task ACancelledCheckEndsWithTheCallersTokenAndFreesBothProducerPermits()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = 0;
        var handler = new StubHandler(async (request, cancellation) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/whoami", StringComparison.Ordinal))
            {
                entered.TrySetResult();
                return await never.Task.WaitAsync(cancellation);
            }

            if (Interlocked.Increment(ref held) == 2)
                bothHeld.TrySetResult();
            await release.Task;
            return Response(200, new ByteArrayContent([]));
        });
        var clock = new FakeTimeProvider(Start);
        var settings = RestTestSupport.Settings("api.invalid", TimeSpan.FromSeconds(10), restConcurrencyLimit: 1);
        using var transport = RestTestSupport.TransportWith(settings, handler, clock);
        var requests = new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);
        using var cancellation = new CancellationTokenSource();

        var check = requests.CheckCredentialsAsync(cancellation.Token);
        await entered.Task.OrHang("the who-am-I request");
        await cancellation.CancelAsync();

        var failure = await Assert.ThrowsAsync<OperationCanceledException>(
            () => check.OrHang("the cancelled check"));
        Assert.Equal(cancellation.Token, failure.CancellationToken);

        var first = transport.CallAsync(HttpMethod.Get, Pool.Producer, Summary, true, true, CancellationToken.None);
        var second = transport.CallAsync(HttpMethod.Get, Pool.Producer, Summary, true, true, CancellationToken.None);
        await bothHeld.Task.OrHang("the two calls on the wire");
        release.TrySetResult();
        Assert.True((await first.OrHang("the first call")).Succeeded);
        Assert.True((await second.OrHang("the second call")).Succeeded);
    }

    [Fact]
    public async Task ACheckThatNeverGetsAnAnswerEndsAtItsDeadline()
    {
        await using var api = await FakeRestServer.StartAsync();
        api.Respond(RestTestSupport.Route(Whoami), new Reply(200, string.Empty).NeverComes());
        var clock = new FakeTimeProvider(Start);
        var settings = RestTestSupport.Settings(api.ApiHost, TimeSpan.FromMilliseconds(800));
        using var transport = RestTestSupport.Transport(settings, clock);
        var last = new LastSuccess();
        var requests = new RecoveryRequests(transport, settings, last, NullLoggerFactory.Instance);

        var call = requests.CheckCredentialsAsync(CancellationToken.None);
        await api.AwaitRequestAsync("GET", RestTestSupport.Route(Whoami));
        clock.Advance(TimeSpan.FromMilliseconds(800));

        await Assert.ThrowsAsync<CommunicationException>(
            () => call.OrHang("the timed out check"));
        Assert.Equal(0, last.AtMono);
    }

    [Fact]
    public async Task ACheckTakesThePermitsOfTheProducerPoolOnly()
    {
        var never = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = 0;
        var handler = new StubHandler((request, _) =>
        {
            if (!request.RequestUri!.AbsolutePath.EndsWith("/whoami", StringComparison.Ordinal))
                return Task.FromResult(Response(200, new ByteArrayContent([])));
            if (Interlocked.Increment(ref held) == 2)
                bothHeld.TrySetResult();
            return never.Task;
        });
        var clock = new FakeTimeProvider(Start);
        var settings = RestTestSupport.Settings("api.invalid", TimeSpan.FromSeconds(10), restConcurrencyLimit: 1);
        using var transport = RestTestSupport.TransportWith(settings, handler, clock);
        var requests = new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);

        var first = requests.CheckCredentialsAsync(CancellationToken.None);
        var second = requests.CheckCredentialsAsync(CancellationToken.None);
        await bothHeld.Task.OrHang("the two checks on the wire");
        foreach (var pool in Enum.GetValues<Pool>().Where(pool => pool != Pool.Producer))
        {
            var free = await transport
                .CallAsync(HttpMethod.Get, pool, Summary, true, true, CancellationToken.None)
                .OrHang("a call of the pool " + pool);
            Assert.True(free.Succeeded);
        }

        var sent = handler.Calls;
        var third = requests.CheckCredentialsAsync(CancellationToken.None);
        var waiting = transport.CallAsync(HttpMethod.Get, Pool.Producer, Summary, true, true, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(10));

        await Assert.ThrowsAsync<CommunicationException>(() => third.OrHang("the third check"));
        Assert.Equal(0, (await waiting.OrHang("the other call of the pool")).Status);
        Assert.Equal(sent, handler.Calls);
        await Assert.ThrowsAsync<CommunicationException>(() => first.OrHang("the first check"));
        await Assert.ThrowsAsync<CommunicationException>(() => second.OrHang("the second check"));
    }

    private static RecoveryRequests Requests(FakeRestServer api, out RestTransport transport)
    {
        var settings = RestTestSupport.Settings(api.ApiHost);
        transport = RestTestSupport.Transport(settings);
        return new RecoveryRequests(transport, settings, new LastSuccess(), NullLoggerFactory.Instance);
    }

    private static IOutbox.Call.Snapshot Snapshot(long requestId, string producer = "pre", DateTimeOffset? after = null) =>
        new(1, producer, requestId, after);

    private static IOutbox.Call.Event Event(
        long requestId,
        string producer = "pre",
        string eventId = "od:match:1",
        bool stateful = false) =>
        new(1, producer, requestId, new URN(eventId), stateful);

    private static int? StatusOf(RequestOutcome outcome) => outcome switch
    {
        RequestOutcome.Accepted accepted => accepted.HttpStatus,
        RequestOutcome.StartRejected rejected => rejected.HttpStatus,
        RequestOutcome.CredentialsRejected refused => refused.HttpStatus,
        RequestOutcome.RateLimited limited => limited.HttpStatus,
        RequestOutcome.Failed failed => failed.HttpStatus,
        _ => null,
    };

    private static HttpResponseMessage Response(int status, HttpContent content) =>
        new((HttpStatusCode)status) { Content = content };
}
