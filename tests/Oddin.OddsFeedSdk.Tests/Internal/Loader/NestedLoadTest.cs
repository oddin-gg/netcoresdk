using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.Internal.Rest;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Internal.Recovery;
using Oddin.OddsFeedSdk.Tests.Internal.Rest;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Loader;

/// <summary>
/// Loads inside loads, over the real REST client with a single entity permit: a match load that
/// then loads its competitors. The permit is held for one HTTP call only, so the nested loads get it
/// while their parents wait; with a permit held across the fan-out, every parent would hold one and
/// wait for children that never get one.
/// </summary>
public class NestedLoadTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    // the deadline of every attempt, on a clock that stands still: no load ends by it here
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    [Fact]
    public async Task NestedLoadsFinishWithOnePermitBetweenThem()
    {
        await using var api = await FakeRestServer.StartAsync();
        var settings = RestTestSupport.Settings(api.ApiHost, Timeout, restConcurrencyLimit: 1, apiCallLogging: true);
        var clock = FeedClock.Of(new HarnessClock(split: true));
        var logs = new RecordingLoggerFactory();
        using var transport = RestTestSupport.Transport(settings, clock, loggerFactory: logs);
        using var results = new ApiResults(NullLoggerFactory.Instance);
        var client = new ApiClient(new ApiReader(transport, settings, new LastSuccess()), settings, results);

        var competitors = new Loader<URN, string>(
            "competitor",
            async (id, scope) => (await client.GetCompetitorProfileAsync(id, En, scope.Token)).name ?? string.Empty,
            Timeout,
            TimeSpan.FromSeconds(1),
            clock);
        var matches = new Loader<URN, List<string>>(
            "match",
            async (id, scope) =>
            {
                var summary = await client.GetMatchSummaryAsync(id, En, scope.Token);
                var names = new List<string>();
                foreach (var competitor in summary.sport_event!.competitors!.competitor)
                {
                    var competitorId = new URN(competitor.id!);
                    names.Add(await competitors.LoadAsync(competitorId, scope.Deadline, cancellation: TestContext.Current.CancellationToken));
                }
                return names;
            },
            Timeout,
            TimeSpan.FromSeconds(1),
            clock);

        var loads = new List<Task<List<string>>>();
        for (var m = 1; m <= 4; m++)
        {
            var match = new URN("od:match:" + m);
            loads.Add(Task.Run(() => matches.LoadAsync(match, cancellation: TestContext.Current.CancellationToken)));
        }
        foreach (var load in loads)
            Assert.NotEmpty(await load.OrHang("a match load"));

        // an attempt that failed - an I/O failure is retried, and may still run on the fake past its
        // permit - is its own failure, not a count of two
        Assert.NotEmpty(logs.Lines);
        Assert.DoesNotContain(logs.Lines, line => line.Text.Contains("failed", StringComparison.Ordinal));
        Assert.Equal(1, api.MostInFlight); // one permit: one call at a time
    }
}
