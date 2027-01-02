using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Descriptions;
using Oddin.OddsFeedSdk.Internal.Getters;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Descriptions;

/// <summary>
/// The match status descriptions as a match's status gives them, over the real catalog and REST
/// client, against the fake API.
/// </summary>
public sealed class StatusDescriptionsTest : IAsyncLifetime
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private const string StatusesEn = "/v1/descriptions/en/match_status";
    private const string StatusesDe = "/v1/descriptions/de/match_status";

    private readonly HarnessClock _time = new(split: false);
    private readonly FeedClock _clock;
    private FakeRestServer _api = null!;
    private RestTransport _transport = null!;
    private ApiClient _client = null!;
    private MatchStatusDescriptions _catalog = null!;
    private StatusDescriptions _descriptions = null!;

    public StatusDescriptionsTest() => _clock = FeedClock.Following(_time);

    public async ValueTask InitializeAsync()
    {
        _api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(_api.ApiHost, Timeout);
        _transport = RestTestSupport.Transport(settings, _time);
        _client = new ApiClient(
            new ApiReader(_transport, settings, new LastSuccess()),
            settings,
            new ApiResults(NullLoggerFactory.Instance));
        _catalog = new MatchStatusDescriptions(_client, Timeout, _clock);
        _descriptions = new StatusDescriptions(
            _catalog,
            new Strategy(ExceptionHandlingStrategy.THROW, NullLogger.Instance));
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        _transport?.Dispose();
        if (_api is not null)
            await _api.DisposeAsync();
    }

    [Fact]
    public async Task AStatusReadsItsDescriptionAndLooksUpOtherLocalesWhenAsked()
    {
        _api.Respond(StatusesDe, 200, Statuses("<match_status id=\"1\" description=\"Beendet\"/>"));
        var ended = await _descriptions.DescribeAsync(1, [En], TestContext.Current.CancellationToken);
        Assert.NotNull(ended);
        Assert.Equal(1, ended.Id);
        Assert.Equal("Ended", ended.Description);
        Assert.Equal("Ended", ended.GetDescription(En));
        Assert.Equal("Ended", ended.Descriptions[En]);
        Assert.False(ended.Descriptions.ContainsKey(De));
        // not before it is asked for
        Assert.Equal(0, Requests("GET", StatusesDe));
        Assert.Equal("Beendet", ended.GetDescription(De));
        Assert.Equal(1, Requests("GET", StatusesEn));
        Assert.Equal(1, Requests("GET", StatusesDe));
        // as it was when it was got
        Assert.False(ended.Descriptions.ContainsKey(De));
        var mutable = ended.Descriptions as IDictionary<CultureInfo, string>;
        if (mutable is not null)
            Assert.Throws<NotSupportedException>(() => mutable.Add(CultureInfo.GetCultureInfo("fr"), "x"));
    }

    [Fact]
    public async Task AStatusNoLocaleDescribesIsNull()
    {
        Assert.Null(await _descriptions.DescribeAsync(99, [En], TestContext.Current.CancellationToken));
        _api.Respond(StatusesDe, 200, Statuses("<match_status id=\"0\" description=\"Nicht begonnen\"/>"));
        var status = await _descriptions.DescribeAsync(1, [En], TestContext.Current.CancellationToken);
        Assert.NotNull(status);
        // a locale whose list does not describe it
        Assert.Null(status.GetDescription(De));
    }

    [Fact]
    public async Task AStatusInSeveralLocalesLoadsThemInParallelAndIsTheFirstThatDescribesIt()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _api.Respond(
                StatusesEn,
                new Reply(200, Statuses("<match_status id=\"0\" description=\"Not started\"/>")).After(release.Task));
            _api.Respond(
                StatusesDe,
                new Reply(200, Statuses("<match_status id=\"1\" description=\"Beendet\"/>")).After(release.Task));
            var call = Task.Run(() => _descriptions.DescribeAsync(
                1, [En, De], TestContext.Current.CancellationToken).AsTask());
            await WaitFor(_api.AwaitRequestsAsync("GET", StatusesEn, 1), call, "the English status request");
            await WaitFor(_api.AwaitRequestsAsync("GET", StatusesDe, 1), call, "the German status request");
            // both lists at once
            Assert.Equal(2, _api.MostInFlight);
            release.TrySetResult();
            var ended = await call.OrHang("the read");
            Assert.NotNull(ended);
            Assert.Equal("Beendet", ended.Description);
            Assert.Null(ended.GetDescription(En));
            Assert.Equal("Beendet", ended.Descriptions[De]);
            Assert.False(ended.Descriptions.ContainsKey(En));
            var zero = await _descriptions.DescribeAsync(0, [En, De], TestContext.Current.CancellationToken);
            Assert.NotNull(zero);
            Assert.Equal("Not started", zero.Description);
            Assert.Equal(1, Requests("GET", StatusesEn));
            Assert.Equal(1, Requests("GET", StatusesDe));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task TheCallersListCanChangeWhileItsLocalesLoad()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _api.Respond(
                StatusesEn,
                new Reply(200, Statuses("<match_status id=\"1\" description=\"Ended\"/>")).After(release.Task));
            CultureInfo[] languages = [En];
            var call = _descriptions.DescribeAsync(1, languages, TestContext.Current.CancellationToken).AsTask();
            await WaitFor(_api.AwaitRequestsAsync("GET", StatusesEn, 1), call, "the English status request");
            languages[0] = De;
            release.TrySetResult();
            var ended = await call.OrHang("the read");
            Assert.NotNull(ended);
            Assert.Equal("Ended", ended.Descriptions[En]);
            Assert.False(ended.Descriptions.ContainsKey(De));
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task AStatusInSeveralLocalesThatAllDescribeItIsTheFirstLocales()
    {
        _api.Respond(StatusesDe, 200, Statuses("<match_status id=\"1\" description=\"Beendet\"/>"));
        foreach (var read in new[] { "cold", "warm" })
        {
            var enFirst = await _descriptions.DescribeAsync(1, [En, De], TestContext.Current.CancellationToken);
            Assert.NotNull(enFirst);
            Assert.Equal("Ended", enFirst.Description);
            Assert.Equal("Ended", enFirst.Descriptions[En]);
            Assert.Equal("Beendet", enFirst.Descriptions[De]);
            var deFirst = await _descriptions.DescribeAsync(1, [De, En], TestContext.Current.CancellationToken);
            Assert.NotNull(deFirst);
            Assert.Equal("Beendet", deFirst.Description);
        }

        Assert.Equal(1, Requests("GET", StatusesEn));
        Assert.Equal(1, Requests("GET", StatusesDe));
    }

    [Fact]
    public async Task ALocaleThatFailsMakesTheStatusNull()
    {
        _api.Respond(StatusesDe, 400, Fixtures.Read("rest/error/not_found.xml"));
        // never a description from part of the locales, and never a failure: 0.0.x had none
        Assert.Null(await _descriptions.DescribeAsync(1, [En, De], TestContext.Current.CancellationToken));

        var status = await _descriptions.DescribeAsync(1, [En], TestContext.Current.CancellationToken);
        Assert.NotNull(status);
        Assert.Null(status.GetDescription(De));
        Assert.Equal(status.Description, status.GetDescription(En));
    }

    [Fact]
    public void AStatusInNoLocaleIsRefused()
    {
#pragma warning disable CA2012 // The call is expected to throw before it returns a ValueTask.
        Assert.Throws<ArgumentException>(
            () => { _ = _descriptions.DescribeAsync(1, [], TestContext.Current.CancellationToken); });
#pragma warning restore CA2012
    }

    [Theory]
    [InlineData("THROW", "cancelled")]
    [InlineData("CATCH", "cancelled")]
    [InlineData("THROW", "closed")]
    [InlineData("CATCH", "closed")]
    public async Task ACancellationOrAClosedClientWinsOverTheFirstLanguagesApiFailure(
        string strategyName,
        string kind)
    {
        var releaseEn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseDe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _api.Respond(StatusesEn, new Reply(400, Fixtures.Read("rest/error/not_found.xml")).After(releaseEn.Task));
            _api.Respond(
                StatusesDe,
                new Reply(200, Statuses("<match_status id=\"1\" description=\"Beendet\"/>")).After(releaseDe.Task));
            var strategy = string.Equals(strategyName, "THROW", StringComparison.Ordinal)
                ? ExceptionHandlingStrategy.THROW
                : ExceptionHandlingStrategy.CATCH;
            var descriptions = new StatusDescriptions(_catalog, new Strategy(strategy, NullLogger.Instance));
            var direct = _catalog.DescriptionAsync(1, En, cancellation: TestContext.Current.CancellationToken).AsTask();
            await _api.AwaitRequestsAsync("GET", StatusesEn, 1).OrHang("the English request");
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var call = descriptions.DescribeAsync(1, [En, De], cancellation.Token).AsTask();
            await _api.AwaitRequestsAsync("GET", StatusesDe, 1).OrHang("the German request");
            releaseEn.TrySetResult();
            await Assert.ThrowsAsync<CommunicationException>(() => direct.OrHang("the English read"));
            if (string.Equals(kind, "cancelled", StringComparison.Ordinal))
            {
                await cancellation.CancelAsync();
                var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => call.OrHang("the cancelled read"));
                Assert.Equal(cancellation.Token, failure.CancellationToken);
            }
            else
            {
                _transport.Dispose();
                await Assert.ThrowsAsync<ObjectDisposedException>(() => call.OrHang("the closed read"));
            }
        }
        finally
        {
            releaseEn.TrySetResult();
            releaseDe.TrySetResult();
        }
    }

    private int Requests(string method, string path) =>
        _api.Requests().Count(request =>
            string.Equals(request.Method, method, StringComparison.Ordinal)
            && string.Equals(request.Path, path, StringComparison.Ordinal));

    /// <summary>
    /// Waits for <paramref name="signal"/> while <paramref name="call"/> runs; a call that ends first
    /// fails the test with its failure rather than waiting for a signal that cannot come.
    /// </summary>
    private static async Task WaitFor(Task signal, Task call, string what)
    {
        var first = await Task.WhenAny(signal, call).OrHang(what);
        if (first == call)
        {
            await call;
            Assert.Fail("the call ended before " + what);
        }

        await signal.OrHang(what);
    }

    private static string Statuses(params string[] statuses) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><match_status_descriptions response_code=\"OK\">"
        + string.Concat(statuses) + "</match_status_descriptions>";
}
