using System.Text;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Logging;
using Oddin.OddsFeedSdk.TestFakes;
using RabbitMQ.Client;
using Xunit;

namespace Oddin.OddsFeedSdk.ScenarioTests;

/// <summary>
/// The access token is the user name of the broker login, and the broker quotes the user in some of
/// its refusals. Against a broker that refuses the login, the virtual host and a declare in each of
/// the ways it does, at the open and while reconnecting, the token is nowhere the SDK says anything:
/// not in an exception it throws (messages, causes, suppressed and stacks as they print), not in what
/// it tells its listener, not in what it reports of its channels, and not in its log. A dummy token only.
/// </summary>
public class AmqpTokenLeakTest : ScenarioTest
{
    private const string Plain = TokenForms.Prefix;
    private const string Awkward = Plain + ".*+[](){}$^|";
    private const string Quotes = Plain + "\"\\'";
    private const string UrlIsh = Plain + "@+%/:";
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(2);

    public AmqpTokenLeakTest(FakeBroker broker)
        : base(broker)
    {
    }

    [Theory]
    [InlineData(Plain)]
    [InlineData(Awkward)]
    [InlineData(Quotes)]
    [InlineData(UrlIsh)]
    public async Task ARefusedOpenFailsWithoutTheToken(string token)
    {
        Broker.RegisterToken(token);
        var seen = new Seen(this, token);
        try
        {
            Broker.RefuseLogin(token);
            await seen.OpenFailsAsync("the login refused");
            Broker.AllowLogins(token);

            Broker.RefuseVirtualHost(token);
            await seen.OpenFailsAsync("the virtual host refused");
            Broker.AllowLogins(token);

            Broker.RefuseResources(token);
            await seen.OpenFailsAsync("a declare refused");
            Broker.AllowResources(token);

            seen.Logged();
        }
        finally
        {
            Broker.AllowLogins(token);
            Broker.AllowResources(token);
        }

        seen.AssertNothingTellsTheToken();
        Assert.True(Broker.RefusedLogins(token) > 0, "the broker refused logins");
    }

    [Theory]
    [InlineData(Plain)]
    [InlineData(Awkward)]
    [InlineData(Quotes)]
    [InlineData(UrlIsh)]
    public async Task RefusalsWhileReconnectingAreToldWithoutTheToken(string token)
    {
        Broker.RegisterToken(token);
        var seen = new Seen(this, token);
        try
        {
            var events = new RecordedConnectionEvents();
            var logger = new RecordedLogger();
            BrokerTransport transport = seen.Transport(events, logger);
            try
            {
                await transport.OpenAsync(Broker.VirtualHost, TestContext.Current.CancellationToken).OrHang("the open");
                // the virtual host refused on every try, until the refusals have gone on for the window
                Broker.RefuseVirtualHost(token);
                await Broker.CloseConnectionsAsync().OrHang("the close of the connections");
                await events.WhenAsync(e => e.StartsWith("fatal:", StringComparison.Ordinal)).OrHang("the fatal event");
                Assert.True(transport.HasFailed);
                Assert.Contains(events.Told, reason => reason.Contains(TokenMask.Token, StringComparison.Ordinal));
                seen.Told(events);
                seen.Channels(transport);
            }
            finally
            {
                await transport.CloseAsync().OrHang("the close");
            }

            Broker.AllowLogins(token);
            seen.Logged(logger);

            // a channel the broker closes for the user's lack of a permission, on a live connection
            events = new RecordedConnectionEvents();
            logger = new RecordedLogger();
            transport = seen.Transport(events, logger);
            try
            {
                await transport.OpenAsync(Broker.VirtualHost, TestContext.Current.CancellationToken).OrHang("the open");
                Broker.RefuseResources(token);
                await Broker.DeleteClientQueuesAsync().OrHang("deleting the client queues");
                await WaitUntilAsync(() => transport.ChannelRefusals().Streaks.Count > 0, "a channel refusal");
                seen.Told(events);
                seen.Channels(transport);
            }
            finally
            {
                Broker.AllowResources(token);
                await transport.CloseAsync().OrHang("the close");
            }

            seen.Logged(logger);
        }
        finally
        {
            Broker.AllowLogins(token);
            Broker.AllowResources(token);
        }

        seen.AssertNothingTellsTheToken();
    }

    [Theory]
    [InlineData(Plain)]
    [InlineData(Awkward)]
    [InlineData(Quotes)]
    [InlineData(UrlIsh)]
    public async Task ACallbackThatFailsOnALiveConnectionIsLoggedWithoutTheTokenInAnyForm(string token)
    {
        Broker.RegisterToken(token);
        var seen = new Seen(this, token);
        try
        {
            ConnectionFactory factory = BrokerClient.Factory(Broker);
            factory.UserName = token;
            await using IConnection connection = await factory.CreateConnectionAsync(TestContext.Current.CancellationToken)
                .OrHang("the connection with the token");
            await using IChannel channel = await connection.CreateChannelAsync(
                cancellationToken: TestContext.Current.CancellationToken).OrHang("the channel");
            Assert.NotEmpty((connection + " " + channel).Trim());

            var logger = new RecordedLogger();
            var handler = new BrokerCallbackHandler(logger, new TokenMask(token));
            // what a callback's failure says: the user in every form the broker or a proxy renders it
            var message = new StringBuilder("failed for ");
            foreach (string form in TokenForms.Of(token))
                message.Append(form).Append(' ');
            var failure = new InvalidOperationException(message.ToString());
            // the name the client prints the channel by, with the user in it as in its own log lines
            string channelName = "AMQChannel(amqp://" + token + "@" + Broker.Host + ":" + Broker.Port + "/"
                + Broker.VirtualHost + "/1)";
            handler.Log(channelName + " threw an exception", failure);
            seen.Logged(logger);
        }
        finally
        {
            Broker.AllowLogins(token);
        }

        seen.AssertNothingTellsTheToken();
    }

    /// <summary>
    /// The configured virtual host holds the token percent-encoded with the hex digits in mixed case, and the broker
    /// refuses it: what the open throws holds that form nowhere, neither in the SDK's text around the broker's reason,
    /// which names the virtual host, nor in the reason, which quotes it.
    /// </summary>
    [Fact]
    public async Task ARefusedOpenTellsNoMixedCaseEscapeOfTheTokenInTheVirtualHost()
    {
        const string Token = "/?";
        const string Mixed = "%2f%3F";
        Broker.RegisterToken(Token);
        var events = new RecordedConnectionEvents();
        var logger = new RecordedLogger();
        AmqpSettings settings = ScenarioTransports.Settings(Broker, Token);
        BrokerTransport transport = ScenarioTransports.Transport(Broker, Clock, settings, events, logger, refusalWindow: Window);
        transport.AddSession(["#"], new NoSessionEvents());
        try
        {
            CommunicationException thrown = await Assert.ThrowsAsync<CommunicationException>(
                () => transport.OpenAsync(Broker.VirtualHost + "-" + Mixed, TestContext.Current.CancellationToken)
                    .OrHang("the refused open"));
            foreach (Exception reachable in TokenForms.Reachable(thrown))
            {
                Assert.DoesNotContain(Mixed, reachable.Message, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(Mixed, reachable.ToString(), StringComparison.OrdinalIgnoreCase);
            }

            Assert.DoesNotContain(Mixed, thrown.Message, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith("Failed to open the feed", thrown.Message, StringComparison.Ordinal);
        }
        finally
        {
            await transport.CloseAsync().OrHang("the close");
        }
    }

    /// <summary>The forms differ for the token that has a user, a path and a query of its own, so the test tells them apart.</summary>
    [Fact]
    public void TheFormsOfATokenWithReservedCharactersAreSeveral()
    {
        Assert.Contains(UrlIsh, TokenForms.Of(UrlIsh));
        Assert.Contains(Plain + "%40+%25%2F:", TokenForms.Of(UrlIsh));
        Assert.Contains(Plain + "@+%25/:", TokenForms.Of(UrlIsh));
        Assert.Contains(Plain + "%40%2B%25%2F%3A", TokenForms.Of(UrlIsh));
        Assert.Contains(Plain + "%40%2b%25%2f%3a", TokenForms.Of(UrlIsh));
        Assert.Contains(Plain + "\\\"\\\\\\'", TokenForms.Of(Quotes));
        Assert.Contains(Plain + "%22%5C%27", TokenForms.Of(Quotes));
    }

    /// <summary>Everything the SDK said while one scenario ran, for the token to be looked for in.</summary>
    private sealed class Seen
    {
        private readonly AmqpTokenLeakTest _test;
        private readonly string _token;
        private readonly List<string> _said = [];

        internal Seen(AmqpTokenLeakTest test, string token)
        {
            _test = test;
            _token = token;
        }

        internal BrokerTransport Transport(RecordedConnectionEvents events, RecordedLogger logger)
        {
            AmqpSettings settings = ScenarioTransports.Settings(
                _test.Broker,
                _token,
                heartbeat: TimeSpan.FromSeconds(1),
                stepLimit: TimeSpan.FromSeconds(5));
            return ScenarioTransports.Transport(
                _test.Broker,
                _test.Clock,
                settings,
                events,
                logger,
                random: () => 0.5,
                firstBackoff: TimeSpan.FromMilliseconds(100),
                maxBackoff: TimeSpan.FromSeconds(1),
                resourceBackoff: TimeSpan.FromSeconds(1),
                refusalWindow: Window);
        }

        /// <summary>An open that must fail: what it throws, whole, is kept.</summary>
        internal async Task OpenFailsAsync(string why)
        {
            var events = new RecordedConnectionEvents();
            var logger = new RecordedLogger();
            BrokerTransport transport = Transport(events, logger);
            transport.AddSession(["#"], new NoSessionEvents());
            CommunicationException thrown = await Assert.ThrowsAsync<CommunicationException>(
                () => transport.OpenAsync(_test.Broker.VirtualHost, TestContext.Current.CancellationToken).OrHang(why));
            Thrown(why, thrown);
            _said.Add(why + ", what the listener was told: " + string.Join(" | ", events.Told));
            _said.Add(why + ", events: " + string.Join(" | ", events.Events));
            _said.Add(why + ", reasons: " + string.Join(" | ", events.Reasons));
            Logged(logger, why);
            // the broker lists a connection until it has finished closing it, a moment after the open failed
            await _test.Broker.WaitNoConnectionsAsync().OrHang("the connections to end after " + why);
            Assert.Equal(0, await _test.Broker.OpenConnectionsAsync().OrHang("the open connections after " + why));
            TransportCloseReport report = await transport.CloseAsync().OrHang("the close after " + why);
            Assert.True(report.AllEnded, report.NotEnded);
        }

        internal void Told(RecordedConnectionEvents events)
        {
            _said.Add("told: " + string.Join(" | ", events.Told));
            _said.Add("events: " + string.Join(" | ", events.Events));
            _said.Add("reasons: " + string.Join(" | ", events.Reasons));
            if (events.FatalCauses.Count > 0 && events.FatalCauses[^1] is { } fatal)
                Thrown("the fatal cause", fatal);
        }

        /// <summary>
        /// What the SDK threw or handed on, whole: as it prints, each exception reachable from it by
        /// its causes and aggregate ones.
        /// </summary>
        internal void Thrown(string what, Exception failure)
        {
            _said.Add(what + ", the exception as it prints: " + Printed(failure));
            _said.Add(what + ", ToString: " + failure);
            foreach (Exception reachable in TokenForms.Reachable(failure))
            {
                _said.Add(what + ", " + reachable.GetType().FullName + ": " + reachable.Message);
                _said.Add(what + ", " + reachable.GetType().FullName + " text: " + reachable);
                if (reachable.StackTrace is { } stack)
                    _said.Add(what + ", " + reachable.GetType().FullName + " stack: " + stack);
            }
        }

        internal void Channels(BrokerTransport transport)
        {
            BrokerTransport.ChannelRefusalReport refusals = transport.ChannelRefusals();
            _said.Add("channel refusals: total " + refusals.Total + ", streaks " + refusals.Streaks.Count);
            foreach (BrokerTransport.ChannelRefusalReport.Streak streak in refusals.Streaks)
                _said.Add("a streak: " + streak.Channel + " " + streak.Count + " " + streak.Lasted + " " + streak.Failure);
        }

        internal void Logged(RecordedLogger? logger = null, string what = "")
        {
            if (logger is null)
                return;
            _said.Add(what + " the SDK's log: " + string.Join("\n", logger.Lines));
            foreach (Exception exception in logger.Exceptions)
                Thrown(what + " the SDK's logged exception", exception);
        }

        internal void AssertNothingTellsTheToken()
        {
            foreach (string what in _said)
            {
                IReadOnlyList<string> found = TokenForms.In(what, _token);
                Assert.True(
                    found.Count == 0,
                    "the forms of the token in: "
                        + what[..Math.Min(what.Length, 80)]
                        + " -> "
                        + string.Join(", ", found));
            }

            Assert.NotEmpty(_said);
        }

        /// <summary>Every message, cause and suppressed exception, as it prints.</summary>
        private static string Printed(Exception failure)
        {
            var text = new StringBuilder();
            foreach (Exception reachable in TokenForms.Reachable(failure))
            {
                text.Append(reachable.GetType().FullName).Append(": ").Append(reachable.Message).Append('\n');
                if (reachable.StackTrace is { } stack)
                    text.Append(stack).Append('\n');
            }

            return text.ToString();
        }
    }
}
