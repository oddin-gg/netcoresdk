using System.Globalization;
using System.Text.RegularExpressions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>What one scenario has for itself: a clock, a REST server and a part of the broker.</summary>
// No SDK instance here: a later part adds it.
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
