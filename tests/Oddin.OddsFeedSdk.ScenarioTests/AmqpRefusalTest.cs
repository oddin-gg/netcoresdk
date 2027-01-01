using System.Text;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>
/// A broker that refuses the login: at open, and over and over while reconnecting, which ends only
/// once the refusals have gone on for the whole window - here two seconds, for the test to wait out.
/// </summary>
public class AmqpRefusalTest : ScenarioTest
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(2);

    public AmqpRefusalTest(FakeBroker broker)
        : base(broker)
    {
    }

    [Fact]
    public async Task AConnectionThatCameUpInBetweenStartsTheRefusalsAgain()
    {
        var events = new RecordedConnectionEvents();
        BrokerTransport transport = Transport(events);
        try
        {
            await transport.OpenAsync(Broker.VirtualHost, TestContext.Current.CancellationToken).OrHang("the open");

            // two refusals, then the connection comes up again - and the window passes
            long firstPhase = Clock.GetTimestamp();
            Broker.RefuseVirtualHost(Broker.Token);
            await Broker.CloseConnectionsAsync().OrHang("the close of the connections");
            await AwaitRefusalsAsync(2);
            Broker.AllowLogins(Broker.Token);
            await events.WhenCountAsync("up", 2).OrHang("the second up");
            TimeSpan elapsed = Clock.GetElapsedTime(firstPhase);
            TimeSpan remaining = Window + TimeSpan.FromMilliseconds(500) - elapsed;
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining, Clock, TestContext.Current.CancellationToken);

            // refused again: counted from now, not from the refusals before the connection came up,
            // which would end it at the first refusal
            Broker.RefuseVirtualHost(Broker.Token);
            await Broker.CloseConnectionsAsync().OrHang("the close of the connections");
            await events.WhenAsync(e => e.StartsWith("fatal:", StringComparison.Ordinal)).OrHang("the fatal event");
            long recoverings = RecoveringSinceTheLastUp(events);
            Assert.True(
                recoverings >= 4,
                $"tries since the connection was up, until their refusals went on for the window: {recoverings}");
            Assert.True(transport.HasFailed);
        }
        finally
        {
            Broker.AllowLogins(Broker.Token);
            await transport.CloseAsync().OrHang("the close");
        }
    }

    [Fact]
    public async Task RefusalsThatGoOnForTheWindowEndTheReconnectingAndOneAtOpenFailsIt()
    {
        var events = new RecordedConnectionEvents();
        BrokerTransport transport = Transport(events);
        try
        {
            await transport.OpenAsync(Broker.VirtualHost, TestContext.Current.CancellationToken).OrHang("the open");

            // the virtual host refused: the broker's reason quotes the user, which is the token
            Broker.RefuseVirtualHost(Broker.Token);
            await Broker.CloseConnectionsAsync().OrHang("the close of the connections");
            await events.WhenAsync(e => e.StartsWith("fatal:", StringComparison.Ordinal)).OrHang("the fatal event");
            long recoverings = RecoveringSinceTheLastUp(events);
            Assert.True(
                recoverings >= 4,
                $"not at the third refusal, within a second: once they went on for the window: {recoverings}");
            Assert.True(transport.HasFailed);
            string fatal = Assert.Single(events.Events, e => e.StartsWith("fatal:", StringComparison.Ordinal));
            Assert.Matches(@"fatal: the broker refused the login \d+ times over [2-9] s: .*", fatal);
            Assert.Contains("closed by the fake broker", events.Reasons[0], StringComparison.Ordinal);
            Assert.True(events.Reasons.Count >= 4, $"reasons: {events.Reasons.Count}");
            foreach (string reason in events.Reasons.Skip(1))
            {
                Assert.Contains("NOT_ALLOWED", reason, StringComparison.Ordinal);
                Assert.Contains(TokenMask.Token, reason, StringComparison.Ordinal);
            }

            Assert.DoesNotContain(Broker.Token, string.Join(" ", events.Told), StringComparison.Ordinal);
            Assert.Contains(TokenMask.Token, fatal, StringComparison.Ordinal);
            Exception? fatalCause = events.FatalCauses.Count > 0 ? events.FatalCauses[^1] : null;
            Assert.NotNull(fatalCause);
            var messages = new StringBuilder();
            for (Exception? cause = fatalCause; cause is not null; cause = cause.InnerException)
                messages.Append(cause.Message).Append('\n');
            string causeText = messages.ToString();
            Assert.DoesNotContain(Broker.Token, causeText, StringComparison.Ordinal);
            Assert.Contains(TokenMask.Token, causeText, StringComparison.Ordinal);
            int refused = Broker.RefusedLogins(Broker.Token);
            await Task.Delay(TimeSpan.FromSeconds(1), Clock, TestContext.Current.CancellationToken);
            Assert.Equal(refused, Broker.RefusedLogins(Broker.Token));
        }
        finally
        {
            Broker.AllowLogins(Broker.Token);
            await transport.CloseAsync().OrHang("the close");
        }

        Broker.RefuseLogin(Broker.Token);
        try
        {
            BrokerTransport refused = Transport(new RecordedConnectionEvents());
            try
            {
                refused.AddSession(["#"], new NoSessionEvents());
                CommunicationException error = await Assert.ThrowsAsync<CommunicationException>(
                    () => refused.OpenAsync(Broker.VirtualHost, TestContext.Current.CancellationToken)
                        .OrHang("the refused open"));
                Assert.Contains("refused the login or the virtual host", error.Message, StringComparison.Ordinal);
            }
            finally
            {
                await refused.CloseAsync().OrHang("the close");
            }
        }
        finally
        {
            Broker.AllowLogins(Broker.Token);
        }

        await Broker.WaitNoConnectionsAsync().OrHang("the connections to end");
        Assert.Equal(0, await Broker.OpenConnectionsAsync().OrHang("the open connections"));
    }

    /// <summary>
    /// The tries since the connection was last up: the one after the loss, then one after each
    /// refusal that did not end it. With backoffs from 100 ms, three refusals come within a second,
    /// and a window of two seconds takes four at least.
    /// </summary>
    private static long RecoveringSinceTheLastUp(RecordedConnectionEvents events)
    {
        IReadOnlyList<string> told = events.Events;
        int lastUp = -1;
        for (int i = 0; i < told.Count; i++)
        {
            if (told[i] == "up")
                lastUp = i;
        }

        return told.Skip(lastUp + 1).Count(e => e == "recovering");
    }

    private Task AwaitRefusalsAsync(int count) =>
        WaitUntilAsync(() => Broker.RefusedLogins(Broker.Token) >= count, $"{count} refused logins");

    private BrokerTransport Transport(RecordedConnectionEvents events)
    {
        AmqpSettings settings = ScenarioTransports.Settings(
            Broker,
            Broker.Token,
            heartbeat: TimeSpan.FromSeconds(1),
            stepLimit: TimeSpan.FromSeconds(5));
        return ScenarioTransports.Transport(
            Broker,
            Clock,
            settings,
            events,
            random: () => 0.5,
            firstBackoff: TimeSpan.FromMilliseconds(100),
            maxBackoff: TimeSpan.FromSeconds(1),
            resourceBackoff: TimeSpan.FromSeconds(1),
            refusalWindow: Window);
    }
}
