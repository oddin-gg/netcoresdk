using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Internal.Catalog;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Catalog;

/// <summary>
/// The void reasons and the match status descriptions over the real REST client, against the fake
/// API. Background refreshes wait in a queue until the test runs them.
/// </summary>
public sealed class ListedCatalogsTest : IAsyncLifetime
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");

    private const string VoidReasonsPath = "/v1/descriptions/void_reasons";
    private const string StatusesEn = "/v1/descriptions/en/match_status";
    private const string StatusesDe = "/v1/descriptions/de/match_status";

    private readonly HarnessClock _time = new(split: false);
    private readonly FeedClock _clock;
    private readonly List<Func<Task>> _queuedRefreshes = [];
    private readonly Lock _refreshLock = new();
    private FakeRestServer _api = null!;
    private RestTransport _transport = null!;
    private ApiClient _client = null!;
    private VoidReasons _voidReasons = null!;
    private MatchStatusDescriptions _statuses = null!;

    public ListedCatalogsTest() => _clock = FeedClock.Following(_time);

    public async ValueTask InitializeAsync()
    {
        _api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(_api.ApiHost, TimeSpan.FromSeconds(10));
        _transport = RestTestSupport.Transport(settings, _time);
        _client = new ApiClient(
            new ApiReader(_transport, settings, new LastSuccess()),
            settings,
            new ApiResults(NullLoggerFactory.Instance));
        var timeout = TimeSpan.FromSeconds(10);
        _voidReasons = new VoidReasons(_client, timeout, _clock);
        _statuses = new MatchStatusDescriptions(_client, timeout, _clock);
        _voidReasons.RunRefresh = AddRefresh;
        _statuses.RunRefresh = AddRefresh;
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        _transport?.Dispose();
        if (_api is not null)
            await _api.DisposeAsync();
    }

    [Fact]
    public async Task TheVoidReasonsAreListedByIdWithTheirParameters()
    {
        _api.Respond(
            VoidReasonsPath,
            200,
            Reasons(
                "<void_reason id=\"4\" name=\"LATE_START\" description=\"Match started late\""
                + " template=\"Late by {minutes} minutes\"><param name=\"minutes\"/></void_reason>"
                + "<void_reason id=\"1\" name=\"NOT_PLAYED\" description=\"Match not played\"/>"));
        Assert.Equal(
            [
                new VoidReason(1, "NOT_PLAYED", "Match not played", null, []),
                new VoidReason(4, "LATE_START", "Match started late", "Late by {minutes} minutes", ["minutes"]),
            ],
            await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken));
        var reason = await _voidReasons.ReasonAsync(4, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(reason);
        Assert.Equal(["minutes"], reason.Params);
        Assert.Null(await _voidReasons.ReasonAsync(99, cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(1, Requests("GET", VoidReasonsPath));
    }

    [Fact]
    public async Task TheVoidReasonsRefreshAfterTheirAgeAndAReloadFetchesAtOnce()
    {
        _api.Respond(VoidReasonsPath, 200, Reasons("<void_reason id=\"1\" name=\"NOT_PLAYED\" description=\"old\"/>"));
        await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken);
        _api.Respond(VoidReasonsPath, 200, Reasons("<void_reason id=\"1\" name=\"NOT_PLAYED\" description=\"new\"/>"));
        _time.Advance(VoidReasons.RefreshAge + TimeSpan.FromSeconds(1));
        var stale = await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken);
        // served stale
        Assert.Equal("old", stale[0].Description);
        await RunRefreshes();
        var refreshed = await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal("new", refreshed[0].Description);

        _api.Respond(VoidReasonsPath, 200, Reasons("<void_reason id=\"1\" name=\"NOT_PLAYED\" description=\"newer\"/>"));
        var reloaded = await _voidReasons.ReloadAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal("newer", reloaded[0].Description);
        Assert.Equal(3, Requests("GET", VoidReasonsPath));

        _voidReasons.Clear();
        await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(4, Requests("GET", VoidReasonsPath));
        Assert.Equal("void reasons", _voidReasons.Health().Name);
        Assert.Equal(1L, _voidReasons.Health().ServedStale);
    }

    [Fact]
    public async Task TheVoidReasonsAreServedForAsLongAsTheyCannotBeFetched()
    {
        await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken);
        _api.Respond(VoidReasonsPath, 404, Fixtures.Read("rest/error/not_found.xml"));
        _time.Advance(TimeSpan.FromDays(30));
        // stale, not gone
        Assert.NotEmpty(await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken));
        await RunRefreshes();
        Assert.NotEmpty(await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(1L, _voidReasons.Health().Failing);
    }

    [Fact]
    public async Task TheMatchStatusDescriptionsArePerLocale()
    {
        _api.Respond(StatusesEn, 200, Statuses("<match_status id=\"0\" description=\"Not started\"/>"));
        _api.Respond(StatusesDe, 200, Statuses("<match_status id=\"0\" description=\"Nicht begonnen\"/>"));
        Assert.Equal("Not started", await _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(
            "Nicht begonnen",
            await _statuses.DescriptionAsync(0, De, cancellation: TestContext.Current.CancellationToken));
        Assert.Null(await _statuses.DescriptionAsync(7, En, cancellation: TestContext.Current.CancellationToken));
        await _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(1, Requests("GET", StatusesEn));
        Assert.Equal(1, Requests("GET", StatusesDe));

        _api.Respond(StatusesEn, 200, Statuses("<match_status id=\"0\" description=\"Not started yet\"/>"));
        _time.Advance(MatchStatusDescriptions.RefreshAge + TimeSpan.FromSeconds(1));
        // served stale
        Assert.Equal("Not started", await _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken));
        await RunRefreshes();
        Assert.Equal(
            "Not started yet",
            await _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken));

        _statuses.Clear();
        await _statuses.DescriptionAsync(0, De, cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(2, Requests("GET", StatusesDe));
        Assert.Equal("match status descriptions", _statuses.Health().Name);
    }

    [Fact]
    public async Task AMatchStatusNewUpstreamShowsUpBeforeTheNextRefresh()
    {
        _api.Respond(StatusesEn, 200, Statuses("<match_status id=\"0\" description=\"Not started\"/>"));
        await _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken);
        _api.Respond(
            StatusesEn,
            200,
            Statuses(
                "<match_status id=\"0\" description=\"Not started\"/>"
                + "<match_status id=\"9\" description=\"Paused\"/>"));
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("Paused", await _statuses.DescriptionAsync(9, En, cancellation: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AnEmptyListOfVoidReasonsDoesNotReplaceOneWithReasonsInIt()
    {
        _api.Respond(VoidReasonsPath, 200, Reasons(""));
        // an empty list replaces nothing
        Assert.Empty(await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken));
        _api.Respond(
            VoidReasonsPath,
            200,
            Reasons("<void_reason id=\"1\" name=\"NOT_PLAYED\" description=\"old\"/>"));
        _voidReasons.Clear();
        await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken);
        _api.Respond(VoidReasonsPath, 200, Reasons(""));
        _time.Advance(VoidReasons.RefreshAge + TimeSpan.FromSeconds(1));
        await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken);
        await RunRefreshes();
        var all = await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal([1], all.Select(reason => reason.Id));
        Assert.Equal(1L, _voidReasons.Health().FailedFetches);
    }

    [Fact]
    public async Task AnEmptyListOfMatchStatusesDoesNotReplaceOneWithStatusesInIt()
    {
        _api.Respond(StatusesDe, 200, Statuses(""));
        // an empty list replaces nothing
        Assert.Null(await _statuses.DescriptionAsync(0, De, cancellation: TestContext.Current.CancellationToken));
        _api.Respond(StatusesEn, 200, Statuses("<match_status id=\"0\" description=\"Not started\"/>"));
        await _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken);
        _api.Respond(StatusesEn, 200, Statuses(""));
        _time.Advance(MatchStatusDescriptions.RefreshAge + TimeSpan.FromSeconds(1));
        await _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken);
        await RunRefreshes();
        Assert.Equal(
            "Not started",
            await _statuses.DescriptionAsync(0, En, cancellation: TestContext.Current.CancellationToken));
        Assert.Equal(1L, _statuses.Health().FailedFetches);
    }

    [Fact]
    public async Task AVoidReasonMissingFromAnOlderListFetchesTheListAgain()
    {
        _api.Respond(
            VoidReasonsPath,
            200,
            Reasons("<void_reason id=\"1\" name=\"NOT_PLAYED\" description=\"Match not played\"/>"));
        await _voidReasons.AllAsync(cancellation: TestContext.Current.CancellationToken);
        Assert.Equal(1, Requests("GET", VoidReasonsPath));

        _api.Respond(
            VoidReasonsPath,
            200,
            Reasons(
                "<void_reason id=\"1\" name=\"NOT_PLAYED\" description=\"Match not played\"/>"
                + "<void_reason id=\"2\" name=\"LATE_START\" description=\"Match started late\"/>"));
        _time.Advance(Catalog<int, VoidReason>.MissInterval + TimeSpan.FromSeconds(1));
        var reason = await _voidReasons.ReasonAsync(2, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(reason);
        Assert.Equal("LATE_START", reason.Name);
        Assert.Equal(2, Requests("GET", VoidReasonsPath));
    }

    [Fact]
    public async Task OfTwoVoidReasonsWithOneIdTheLastOneSentIsFoundById()
    {
        _api.Respond(
            VoidReasonsPath,
            200,
            Reasons(
                "<void_reason id=\"1\" name=\"FIRST\" description=\"first\"/>"
                + "<void_reason id=\"1\" name=\"SECOND\" description=\"second\"/>"));
        var reason = await _voidReasons.ReasonAsync(1, cancellation: TestContext.Current.CancellationToken);
        Assert.NotNull(reason);
        Assert.Equal("SECOND", reason.Name);
    }

    private void AddRefresh(Func<Task> refresh)
    {
        lock (_refreshLock)
            _queuedRefreshes.Add(refresh);
    }

    private async Task RunRefreshes()
    {
        List<Func<Task>> queued;
        lock (_refreshLock)
        {
            queued = [.. _queuedRefreshes];
            _queuedRefreshes.Clear();
        }

        foreach (var refresh in queued)
            await refresh().OrHang("a queued refresh");
    }

    private int Requests(string method, string path) =>
        _api.Requests().Count(request =>
            string.Equals(request.Method, method, StringComparison.Ordinal)
            && string.Equals(request.Path, path, StringComparison.Ordinal));

    private static string Reasons(string reasons) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><void_reasons response_code=\"OK\">" + reasons
        + "</void_reasons>";

    private static string Statuses(string statuses) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><match_status_descriptions response_code=\"OK\">" + statuses
        + "</match_status_descriptions>";
}
