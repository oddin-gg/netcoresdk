using System.Globalization;
using System.Text.RegularExpressions;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>What one scenario has for itself: a clock, a REST server and a part of the broker.</summary>
public abstract class ScenarioTest : IAsyncLifetime
{
    private readonly FakeBroker _broker;
    private int _disposed;

    protected ScenarioTest(FakeBroker broker) => _broker = broker;

    protected RunningClock Clock { get; private set; } = null!;

    protected FakeRestServer Rest { get; private set; } = null!;

    protected BrokerSpace Broker { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Clock = new RunningClock();
        try
        {
            Rest = await FakeRestServer.StartAsync();
            Broker = await _broker.OpenAsync(Clock);
            Rest.Respond("/v1/users/whoami", 200, Whoami(Broker));
        }
        catch (Exception error)
        {
            try
            {
                await DisposeAsync();
            }
            catch (Exception cleanup)
            {
                throw new AggregateException(error, cleanup);
            }
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        GC.SuppressFinalize(this);
        var errors = new List<Exception>();
        if (Broker is not null)
        {
            try
            {
                await Broker.DisposeAsync();
            }
            catch (Exception error)
            {
                errors.Add(error);
            }
        }
        if (Rest is not null)
        {
            try
            {
                await Rest.DisposeAsync();
            }
            catch (Exception error)
            {
                errors.Add(error);
            }
        }
        if (Clock is not null)
        {
            try
            {
                await Clock.DisposeAsync();
            }
            catch (Exception error)
            {
                errors.Add(error);
            }
        }
        if (errors.Count > 0)
            throw new AggregateException("disposing the scenario failed", errors);
    }

    /// <summary>
    /// Starts the feed's open over this scenario's broker, REST server and clock, with recovery and the
    /// given sessions; none means one all-messages session.
    /// </summary>
    private protected Task<RecoveryScenario> StartFeedAsync(params MessageInterest[] interests) =>
        StartFeedAsync(recovery: true, sampleCapacity: null, interests);

    /// <summary>As above, with a recovery actor whose samples queue has the given capacity.</summary>
    private protected Task<RecoveryScenario> StartFeedAsync(int sampleCapacity, params MessageInterest[] interests) =>
        StartFeedAsync(recovery: true, sampleCapacity, interests);

    /// <summary>As above, with or without recovery.</summary>
    private protected Task<RecoveryScenario> StartFeedAsync(bool recovery, params MessageInterest[] interests) =>
        StartFeedAsync(recovery, sampleCapacity: null, interests);

    private protected async Task<RecoveryScenario> StartFeedAsync(
        bool recovery,
        int? sampleCapacity,
        params MessageInterest[] interests)
    {
        var scenario = new RecoveryScenario(
            Broker,
            Rest,
            Clock,
            recovery,
            interests.Length == 0 ? [MessageInterest.AllMessages] : interests,
            sampleCapacity);
        await scenario.StartAsync();
        return scenario;
    }

    /// <summary>Waits for a condition the broker's real-time answer brings, with the scenario's clock.</summary>
    protected async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        long started = Clock.GetTimestamp();
        while (!condition())
        {
            if (Clock.GetElapsedTime(started) > TimeSpan.FromSeconds(30))
                throw new TimeoutException($"waited 30 s for {what}");
            await Task.Delay(TimeSpan.FromMilliseconds(10), Clock, TestContext.Current.CancellationToken);
        }
    }

    private static string Whoami(BrokerSpace broker)
    {
        var xml = Fixtures.Read("rest/whoami/bookmaker_details.xml");
        xml = Regex.Replace(
            xml,
            "bookmaker_id=\"[^\"]*\"",
            $"bookmaker_id=\"{broker.BookmakerId.ToString(CultureInfo.InvariantCulture)}\"");
        return Regex.Replace(xml, "virtual_host=\"[^\"]*\"", $"virtual_host=\"{broker.VirtualHost}\"");
    }
}
