using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Schema;
using System.Xml.Serialization;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.Internal;
using Oddin.OddsFeedSdk.Internal.Xml;
using Oddin.OddsFeedSdk.TestFakes;
using Oddin.OddsFeedSdk.Tests.Xml;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Xml;

/// <summary>What the decoder does with input it should not trust.</summary>
public class FeedDecoderTest
{
    private const string Alive = "<alive product=\"1\" timestamp=\"1777832981632\" subscribed=\"1\"/>";
    private const string Root = "<alive product=\"1\" timestamp=\"1\" subscribed=\"1\">";
    private const int OneMebibyte = 1 << 20;

    private static readonly Dictionary<string, Type> Classes = new(StringComparer.Ordinal)
    {
        ["alive"] = typeof(alive),
        ["bet_cancel"] = typeof(bet_cancel),
        ["bet_settlement"] = typeof(bet_settlement),
        ["bet_stop"] = typeof(bet_stop),
        ["fixture_change"] = typeof(fixture_change),
        ["odds_change"] = typeof(odds_change),
        ["rollback_bet_cancel"] = typeof(rollback_bet_cancel),
        ["rollback_bet_settlement"] = typeof(rollback_bet_settlement),
        ["snapshot_complete"] = typeof(snapshot_complete),
    };

    private static readonly Lazy<XmlSchemaSet> Schema = new(() =>
        XmlFixtures.Schema(Path.Combine(XmlFixtures.Vendored(), "schema", "feed")));

    private static string FixturesDir => Path.Combine(XmlFixtures.Vendored(), "test", "fixtures", "feed");

    [Fact]
    public async Task NeitherAnExternalEntityNorAnExternalDtdIsFetched()
    {
        // A server the parser would call if it resolved anything; nothing may reach it.
        var cancellation = TestContext.Current.CancellationToken;
        var requests = 0;
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var server = Task.Run(async () =>
        {
            while (!stopping.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(stopping.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                Interlocked.Increment(ref requests);
                using (client)
                {
                    var stream = client.GetStream();
                    var buffer = new byte[1024];
                    var read = await stream.ReadAsync(buffer, cancellation);
                    if (read == 0)
                        continue;
                    var answer = Encoding.UTF8.GetBytes("<!ENTITY leak \"x\">");
                    var head = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Length: " + answer.Length
                        + "\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(head, cancellation);
                    await stream.WriteAsync(answer, cancellation);
                }
            }
        }, cancellation);
        try
        {
            var baseUrl = "http://127.0.0.1:" + port;
            // the server answers, so the zero below means the parser never called, not that it could not
            using (var control = new TcpClient())
            {
                await control.ConnectAsync(IPAddress.Loopback, port, cancellation);
                using var stream = control.GetStream();
                var request = Encoding.ASCII.GetBytes(
                    "GET /control HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(request, cancellation);
                var buffer = new byte[1024];
                while (await stream.ReadAsync(buffer, cancellation) > 0)
                {
                }
            }

            Assert.Equal(1, Volatile.Read(ref requests));
            var entity = "<?xml version=\"1.0\"?>\n"
                + "<!DOCTYPE alive [<!ENTITY secret SYSTEM \"" + baseUrl + "/entity\">]>\n"
                + "<alive product=\"1\" timestamp=\"1\" subscribed=\"1\">&secret;</alive>\n";
            var dtd = "<?xml version=\"1.0\"?>\n"
                + "<!DOCTYPE alive SYSTEM \"" + baseUrl + "/dtd\">\n"
                + "<alive product=\"1\" timestamp=\"1\" subscribed=\"1\"/>\n";
            foreach (var xml in new[] { entity, dtd })
            {
                try
                {
                    FeedDecoder.Decode(Bytes(xml));
                }
                catch (DecodeException)
                {
                    // refusing is fine; fetching is not
                }
            }
        }
        finally
        {
            await stopping.CancelAsync();
            listener.Stop();
            await server;
        }

        Assert.Equal(1, Volatile.Read(ref requests));
    }

    [Theory]
    [InlineData("rollback_bet_cancel")]
    [InlineData("rollback_bet_settlement")]
    public void TheTextOfARollbackMarketIsSkippedHoweverManyPiecesItHas(string root)
    {
        const string piece = "<![CDATA[xxxxxxxxxxxx]]>";
        var body = Bytes("<" + root + "><market id=\"7\" specifiers=\"map=1\">"
            + string.Concat(Enumerable.Repeat(piece, (OneMebibyte - 300) / piece.Length))
            + "</market><market id=\"8\"/></" + root + ">");
        FeedDecoder.Prepare();

        var before = GC.GetAllocatedBytesForCurrentThread();
        var decoded = FeedDecoder.Decode(body);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // joined piece by piece it is 21 GB
        Assert.InRange(allocated, 0, 64L * OneMebibyte);
        var markets = decoded is rollback_bet_cancel cancel
            ? cancel.market.Select(m => (m.id, m.specifiers, m.Value))
            : ((rollback_bet_settlement)decoded).market.Select(m => (m.id, m.specifiers, m.Value));
        Assert.Equal([(7, "map=1", null), (8, null, null)], markets);
    }

    [Theory]
    [InlineData("<alive product=\"{0}\"/>")]
    [InlineData("<{0}/>")]
    [InlineData("<alive xmlns=\"{0}\"/>")]
    [InlineData("<alive><{0}></x></alive>")]
    [InlineData("<alive>&{0};</alive>")]
    [InlineData("<alive xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xsi:type=\"{0}\"/>")]
    public void TheReasonOfARefusalStaysShortWhateverItQuotes(string shape)
    {
        var body = Bytes(shape.Replace("{0}", new string('Z', 500_000), StringComparison.Ordinal));

        var refused = Assert.Throws<DecodeException>(() => FeedDecoder.Decode(body));

        Assert.Equal(Quoted.MaxTextLength, refused.Message.Length);
        Assert.EndsWith("…", refused.Message, StringComparison.Ordinal);
        Assert.InRange(refused.ToString().Length, 1, 10_000);
    }

    [Fact]
    public void AReasonIsCutOnlyPastTheLimitAndNotInsideACharacter()
    {
        const string text = "root element  is not a feed message";
        string Reason(string root)
            => Assert.Throws<DecodeException>(() => FeedDecoder.Decode(Bytes("<" + root + "/>"))).Message;

        var fits = new string('a', Quoted.MaxTextLength - text.Length);
        Assert.Equal("root element " + fits + " is not a feed message", Reason(fits));
        Assert.Equal("root element " + fits + "a is not a feed messa…", Reason(fits + "a"));

        // U+1D49C is a pair of characters; one of the two offsets puts the cut between them
        foreach (var start in new[] { "", "a" })
        {
            var body = Bytes("<alive product=\"" + start + string.Concat(Enumerable.Repeat("\U0001D49C", 400)) + "\"/>");
            var refused = Assert.Throws<DecodeException>(() => FeedDecoder.Decode(body));
            Assert.InRange(refused.Message.Length, Quoted.MaxTextLength - 1, Quoted.MaxTextLength);
            new UTF8Encoding(false, throwOnInvalidBytes: true).GetBytes(refused.Message);
        }
    }

    [Fact]
    public void AReasonThatFitsKeepsItsCause()
    {
        var refused = Assert.Throws<DecodeException>(() => FeedDecoder.Decode(Bytes("<alive product=\"one\"/>")));

        Assert.Contains("'one'", refused.Message, StringComparison.Ordinal);
        Assert.NotNull(refused.InnerException);
        Exception innermost = refused;
        while (innermost.InnerException is not null)
            innermost = innermost.InnerException;
        Assert.Equal("message is not a well-formed feed message: " + innermost.Message, refused.Message);
    }

    [Theory]
    [InlineData("<alive xmlns=\"urn:&#10;x\" product=\"1\" timestamp=\"1\" subscribed=\"1\"/>", "urn:?x")]
    [InlineData("<alive product=\"1&#10;2\" timestamp=\"1\" subscribed=\"1\"/>", "1?2")]
    [InlineData("<alive product=\"1&#13;2\" timestamp=\"1\" subscribed=\"1\"/>", "1?2")]
    [InlineData("<alive product=\"1&#x2028;2\" timestamp=\"1\" subscribed=\"1\"/>", "1?2")]
    public void AShortReasonQuotesNoControlCharacter(string xml, string quoted)
    {
        var refused = Assert.Throws<DecodeException>(() => FeedDecoder.Decode(Bytes(xml)));

        Assert.Contains(quoted, refused.Message, StringComparison.Ordinal);
        Assert.True(refused.Message.Length < Quoted.MaxTextLength);
        for (Exception? each = refused; each is not null; each = each.InnerException)
        {
            Assert.All(each.Message, c => Assert.False(
                char.IsControl(c) || c == '\u2028' || c == '\u2029',
                $"U+{(int)c:X4} in {each.GetType().Name}: {each.Message}"));
        }
    }

    [Fact]
    public void AnInternalEntityIsNotExpanded()
    {
        // harmless if expanded - "1" - so a parser that expands it decodes the message and this fails
        var xml = """
            <?xml version="1.0"?>
            <!DOCTYPE alive [<!ENTITY one "1">]>
            <alive product="1" timestamp="1" subscribed="&one;"/>
            """;
        Assert.Throws<DecodeException>(() => FeedDecoder.Decode(Bytes(xml)));
    }

    [Fact]
    public void AScoreboardFarWiderThanTheSchemasStillDecodes()
    {
        var added = new StringBuilder();
        for (var i = 0; i < 150; i++)
            added.Append(" new_stat_").Append(i).Append("=\"").Append(i).Append('"');
        var wide = Fixtures.Read("feed/odds_change/odds_change_soccer_scoreboard.xml")
            .Replace("<scoreboard ", "<scoreboard" + added + " ", StringComparison.Ordinal);
        Assert.Contains("<scoreboard new_stat_0=\"0\"", wide, StringComparison.Ordinal);
        Assert.Contains("new_stat_149=\"149\"", wide, StringComparison.Ordinal);
        var change = (odds_change)FeedDecoder.Decode(Bytes(wide));
        var scoreboard = change.sport_event_status!.scoreboard!;
        Assert.Equal(1, scoreboard.home_goals);
        Assert.Equal(65, scoreboard.time);
    }

    [Fact]
    public void ABodyThatIsNotWellFormedIsRefused()
    {
        var failure = Assert.Throws<DecodeException>(
            () => FeedDecoder.Decode(Bytes("<alive product=\"1\"")));
        Assert.Contains("not a well-formed feed message", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MalformedContentAfterTheMessageIsRefused()
    {
        var failure = Assert.Throws<DecodeException>(
            () => FeedDecoder.Decode(Bytes(Alive + "<unclosed")));
        Assert.Contains("not a well-formed feed message", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADocumentThatIsNotAFeedMessageIsRefused()
    {
        var failure = Assert.Throws<DecodeException>(
            () => FeedDecoder.Decode(Bytes("<producers response_code=\"OK\"/>")));
        Assert.Contains("producers", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnAttributeTheClassesDoNotKnowIsSkippedAndOnlyStrictDecodingFailsOnIt()
    {
        var xml = "<alive product=\"1\" timestamp=\"1777832981632\" subscribed=\"1\" brand_new=\"x\"/>";
        var body = Bytes(xml);
        Assert.Equal(1, ((alive)FeedDecoder.Decode(body)).subscribed);
        var problems = StrictProblems<alive>(body);
        Assert.Contains(problems, problem => problem.Contains("brand_new", StringComparison.Ordinal));
    }

    [Fact]
    public void AnElementTheClassesDoNotKnowIsSkippedAndOnlyStrictDecodingFailsOnIt()
    {
        var xml = """
            <alive product="1" timestamp="1777832981632" subscribed="1">
              <brand_new_element/>
            </alive>
            """;
        var body = Bytes(xml);
        Assert.Equal(1, ((alive)FeedDecoder.Decode(body)).subscribed);
        var problems = StrictProblems<alive>(body);
        Assert.Contains(problems, problem => problem.Contains("brand_new_element", StringComparison.Ordinal));
    }

    [Fact]
    public void AnEnumValueThisSdkDoesNotKnowReadsAsUnknownAndKeepsItsNumber()
    {
        var xml = """
            <odds_change product="2" event_id="od:match:1" timestamp="1">
              <odds><market id="1" status="-9"/></odds>
            </odds_change>
            """;
        var body = Bytes(xml);
        var market = ((odds_change)FeedDecoder.Decode(body)).odds!.market[0];
        Assert.Equal(-9, market.status);
        Assert.True(market.statusSpecified);
        Assert.NotEmpty(StrictProblems<odds_change>(body));
    }

    [Fact]
    public void ARequiredEnumAMessageLacksReadsAsAbsentNotAsAValue()
    {
        // a settlement outcome without its result must not read as LOST, nor a status as NOT_STARTED
        var settlement = (bet_settlement)FeedDecoder.Decode(Bytes("""
            <bet_settlement product="2" event_id="od:match:1" timestamp="1">
              <outcomes><market id="1"><outcome id="1"/></market></outcomes>
            </bet_settlement>
            """));
        var outcome = settlement.outcomes!.market[0].outcome[0];
        Assert.False(outcome.resultSpecified);
        Assert.Equal(0, outcome.result);
        var change = (odds_change)FeedDecoder.Decode(Bytes("""
            <odds_change product="2" event_id="od:match:1" timestamp="1"><sport_event_status/></odds_change>
            """));
        Assert.False(change.sport_event_status!.statusSpecified);
        Assert.Equal(0, change.sport_event_status.status);
    }

    [Fact]
    public void EveryEnumAccessorReadsWhatTheFixtureCarries()
    {
        var feed = FixturesDir;
        var betStop = (bet_stop)FeedDecoder.Decode(
            File.ReadAllBytes(Path.Combine(feed, "bet_stop/bet_stop_all_groups.xml")));
        Assert.Equal(-1, betStop.market_status);
        Assert.True(betStop.market_statusSpecified);
        var fixtureChange = (fixture_change)FeedDecoder.Decode(
            File.ReadAllBytes(Path.Combine(feed, "fixture_change/fixture_change.xml")));
        Assert.Equal(1, fixtureChange.change_type);
        Assert.True(fixtureChange.change_typeSpecified);
        var settlement = (bet_settlement)FeedDecoder.Decode(
            File.ReadAllBytes(Path.Combine(feed, "bet_settlement/bet_settlement.xml")));
        var outcomes = settlement.outcomes!.market[0].outcome;
        Assert.Equal(2, outcomes.Count);
        Assert.Equal(1, outcomes[0].result);
        Assert.Equal(0, outcomes[1].result);
        Assert.All(outcomes, outcome => Assert.True(outcome.resultSpecified));
        var odds = (odds_change)FeedDecoder.Decode(
            File.ReadAllBytes(Path.Combine(feed, "odds_change/odds_change_markets_only.xml")));
        var market = odds.odds!.market[0];
        Assert.Equal(1, market.favourite);
        Assert.True(market.favouriteSpecified);
        // this market has no specifiers: absent, as the generated class keeps it
        Assert.Null(market.specifiers);
        Assert.Equal(1, market.outcome[0].active);
        Assert.True(market.outcome[0].activeSpecified);
        var closed = (odds_change)FeedDecoder.Decode(
            File.ReadAllBytes(Path.Combine(feed, "odds_change/odds_change_closed_with_winner.xml")));
        Assert.Equal(4, closed.sport_event_status!.status);
        Assert.True(closed.sport_event_status.statusSpecified);
    }

    [Theory]
    [InlineData("<!DOCTYPE alive>")]
    [InlineData("<!DOCTYPE alive [<!ENTITY unused \"x\">]>")]
    [InlineData("<!DOCTYPE alive SYSTEM \"https://api.invalid/alive.dtd\">")]
    public void ADocumentTypeIsRefusedEvenWhenNothingUsesIt(string doctype)
    {
        var failure = Assert.Throws<DecodeException>(
            () => FeedDecoder.Decode(Bytes(doctype + Alive)));
        Assert.Contains("DTD", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AbsentValuesReadAsDefaultAndTheSpecifiedFlagSaysWhetherTheyWereThere()
    {
        var alive = (alive)FeedDecoder.Decode(Bytes("<alive/>"));
        Assert.Equal(0, alive.product);
        Assert.Equal(0L, alive.timestamp);
        Assert.Equal(0, alive.subscribed);

        var absent = (bet_stop)FeedDecoder.Decode(
            Bytes("<bet_stop product=\"2\" event_id=\"od:match:1\" timestamp=\"1\"/>"));
        Assert.Equal(0L, absent.request_id);
        Assert.False(absent.request_idSpecified);
        Assert.Equal(0, absent.market_status);
        Assert.False(absent.market_statusSpecified);

        var present = (bet_stop)FeedDecoder.Decode(
            Bytes("<bet_stop product=\"2\" event_id=\"od:match:1\" timestamp=\"1\" request_id=\"0\" market_status=\"0\"/>"));
        Assert.Equal(0L, present.request_id);
        Assert.True(present.request_idSpecified);
        Assert.Equal(0, present.market_status);
        Assert.True(present.market_statusSpecified);

        var missingStatus = (odds_change)FeedDecoder.Decode(Bytes(
            "<odds_change product=\"2\" event_id=\"od:match:1\" timestamp=\"1\"><sport_event_status/></odds_change>"));
        Assert.Equal(0, missingStatus.sport_event_status!.status);
        Assert.False(missingStatus.sport_event_status.statusSpecified);

        var presentStatus = (odds_change)FeedDecoder.Decode(Bytes(
            "<odds_change product=\"2\" event_id=\"od:match:1\" timestamp=\"1\"><sport_event_status status=\"0\"/></odds_change>"));
        Assert.Equal(0, presentStatus.sport_event_status!.status);
        Assert.True(presentStatus.sport_event_status.statusSpecified);
    }

    [Fact]
    public void AnEmptyMessageIsRefused()
    {
        var failure = Assert.Throws<DecodeException>(() => FeedDecoder.Decode(Array.Empty<byte>()));
        Assert.Contains("not a well-formed feed message", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ANumberThatCannotBeReadIsRefusedWithTheCause()
    {
        var failure = Assert.Throws<DecodeException>(
            () => FeedDecoder.Decode(Bytes("<alive product=\"not-a-number\" timestamp=\"1\" subscribed=\"1\"/>")));
        Assert.Contains("not a well-formed feed message", failure.Message, StringComparison.Ordinal);
        Assert.Contains("not-a-number", failure.Message, StringComparison.Ordinal);
        Assert.NotNull(failure.InnerException);
    }

    [Fact]
    public void AWrongRootIsRefusedNamingIt()
    {
        var failure = Assert.Throws<DecodeException>(
            () => FeedDecoder.Decode(Bytes("<producers response_code=\"OK\"/>")));
        Assert.Contains("producers", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<alive xmlns=\"urn:other\" product=\"1\" timestamp=\"1\" subscribed=\"1\"/>")]
    [InlineData("<x:alive xmlns:x=\"urn:other\" product=\"1\" timestamp=\"1\" subscribed=\"1\"/>")]
    public void ARootInANamespaceIsRefusedNamingIt(string xml)
    {
        var failure = Assert.Throws<DecodeException>(() => FeedDecoder.Decode(Bytes(xml)));
        Assert.Contains("root element alive is in namespace", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ANilRootIsRefusedAsAMalformedMessageIs()
    {
        var xml = """
            <alive xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" xsi:nil="true"/>
            """;
        var failure = Assert.Throws<DecodeException>(() => FeedDecoder.Decode(Bytes(xml)));
        Assert.Contains("nil root element alive", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ASecondRootIsRefused()
    {
        var failure = Assert.Throws<DecodeException>(() => FeedDecoder.Decode(Bytes(Alive + "<alive/>")));
        Assert.Contains("not a well-formed feed message", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADeclaredEncodingOtherThanUtf8IsRead()
    {
        var xml = "<?xml version=\"1.0\" encoding=\"ISO-8859-1\"?>"
            + "<odds_change product=\"2\" event_id=\"od:match:\u00e9\" timestamp=\"1\"/>";
        var change = (odds_change)FeedDecoder.Decode(Encoding.Latin1.GetBytes(xml));
        Assert.Equal("od:match:\u00e9", change.event_id);
    }

    [Theory]
    [InlineData("utf-8")]
    [InlineData("utf-16")]
    public void AByteOrderMarkIsRead(string encodingName)
    {
        var encoding = Encoding.GetEncoding(encodingName);
        var body = encoding.GetPreamble().Concat(encoding.GetBytes(Alive)).ToArray();
        var alive = (alive)FeedDecoder.Decode(body);
        Assert.Equal(1, alive.product);
        Assert.Equal(1777832981632L, alive.timestamp);
        Assert.Equal(1, alive.subscribed);
    }

    [Fact]
    public void InvalidUtf8IsRefused()
    {
        static byte[] Body(params byte[] inTheId) =>
        [
            .. Encoding.UTF8.GetBytes("<odds_change product=\"1\" timestamp=\"1\" event_id=\"od:match:"),
            .. inTheId,
            .. Encoding.UTF8.GetBytes("\"/>"),
        ];

        Assert.Equal("od:match:\u00e9", ((odds_change)FeedDecoder.Decode(Body(0xC3, 0xA9))).event_id);
        var failure = Assert.Throws<DecodeException>(() => FeedDecoder.Decode(Body(0xFF)));
        Assert.Contains("not a well-formed feed message", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryFixtureDecodesToItsClass()
    {
        var decoded = new List<string>();
        foreach (var (directory, type) in Classes)
        {
            var files = XmlFixtures.XmlFiles(Path.Combine(FixturesDir, directory));
            Assert.NotEmpty(files);
            foreach (var fixture in files)
            {
                var name = directory + "/" + Path.GetFileName(fixture);
                var message = FeedDecoder.Decode(File.ReadAllBytes(fixture));
                Assert.True(type.IsInstanceOfType(message), name + " decoded to " + message.GetType().Name);
                decoded.Add(name);
            }
        }

        Assert.Equal(19, decoded.Count);
    }

    [Fact]
    public void TheFirstUseFromManyThreadsCreatesTheSerializersOnceAndDecodes()
    {
        var created = 0;
        var serializers = new FeedSerializers(() =>
        {
            Interlocked.Increment(ref created);
            return FeedSerializers.CreateAll();
        });
        var roots = Classes.Keys.ToArray();
        const int threads = 16;
        using var start = new Barrier(threads);
        var seen = new XmlSerializer[threads][];
        var decoded = new object[threads];
        var workers = Enumerable.Range(0, threads).Select(thread => new Thread(() =>
        {
            start.SignalAndWait();
            if (thread % 2 == 0)
                serializers.Prepare();
            decoded[thread] = FeedDecoder.Decode(Bytes(Alive), serializers);
            seen[thread] = [.. roots.Select(serializers.For)];
        })).ToList();
        foreach (var worker in workers)
            worker.Start();
        foreach (var worker in workers)
            worker.Join();

        Assert.Equal(1, created);
        Assert.All(decoded, message => Assert.Equal(1777832981632L, Assert.IsType<alive>(message).timestamp));
        Assert.Equal(roots.Length, seen[0].Distinct().Count());
        Assert.All(seen, each => Assert.Equal(seen[0], each));
    }

    [Fact]
    public void WithoutMemoryTheOneMessageIsRefusedAndTheNextOneDecodes()
    {
        var calls = 0;
        var serializers = new FeedSerializers(() =>
        {
#pragma warning disable CA2201
            if (++calls == 1)
                throw new OutOfMemoryException("a text of its own");
#pragma warning restore CA2201
            return FeedSerializers.CreateAll();
        });

        var refused = Assert.Throws<DecodeException>(() => FeedDecoder.Decode(Bytes(Alive), serializers));
        Assert.Equal("message could not be decoded: System.OutOfMemoryException", refused.Message);
        Assert.IsType<alive>(FeedDecoder.Decode(Bytes(Alive), serializers));
        Assert.IsType<alive>(FeedDecoder.Decode(Bytes(Alive), serializers));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void ABodyOfOneMebibyteWithTheDeepestNestingThatFitsIsSkippedAndDecodes()
    {
        const string close = "</alive>";
        var depth = (OneMebibyte - Root.Length - close.Length) / 7;
        var padding = OneMebibyte - Root.Length - close.Length - depth * 7;
        var body = new string(' ', padding)
            + Root
            + string.Concat(Enumerable.Repeat("<x>", depth))
            + string.Concat(Enumerable.Repeat("</x>", depth))
            + close;
        Assert.Equal(OneMebibyte, Encoding.UTF8.GetByteCount(body));
        Assert.True(depth > 100_000);

        var alive = (alive)FeedDecoder.Decode(Encoding.UTF8.GetBytes(body));
        Assert.Equal(1, alive.product);
        Assert.Equal(1L, alive.timestamp);
        Assert.Equal(1, alive.subscribed);
    }

    [Fact]
    public void ABodyOfOneMebibyteWithAsManyDistinctElementNamesAsFitIsSkippedAndDecodes()
    {
        const string close = "</alive>";
        var content = new StringBuilder();
        var count = 0;
        while (true)
        {
            var element = "<s" + count + "/>";
            if (Root.Length + content.Length + element.Length + close.Length > OneMebibyte)
                break;
            content.Append(element);
            count++;
        }

        var padding = OneMebibyte - Root.Length - content.Length - close.Length;
        var body = new string(' ', padding) + Root + content + close;
        Assert.Equal(OneMebibyte, Encoding.UTF8.GetByteCount(body));
        Assert.True(count > 50_000);

        var alive = (alive)FeedDecoder.Decode(Encoding.UTF8.GetBytes(body));
        Assert.Equal(1, alive.product);
        Assert.Equal(1L, alive.timestamp);
        Assert.Equal(1, alive.subscribed);
    }

    [Fact]
    public void ABodyOfOneMebibyteWithAsManyAttributesOnOneElementAsFitIsSkippedAndDecodes()
    {
        const string close = "</alive>";
        var open = new StringBuilder("<x");
        var count = 0;
        while (true)
        {
            var attribute = " a" + count + "=\"1\"";
            if (Root.Length + open.Length + attribute.Length + 2 + close.Length > OneMebibyte)
                break;
            open.Append(attribute);
            count++;
        }

        open.Append("/>");
        var padding = OneMebibyte - Root.Length - open.Length - close.Length;
        var body = new string(' ', padding) + Root + open + close;
        Assert.Equal(OneMebibyte, Encoding.UTF8.GetByteCount(body));
        Assert.True(count > 50_000);

        var alive = (alive)FeedDecoder.Decode(Encoding.UTF8.GetBytes(body));
        Assert.Equal(1, alive.product);
        Assert.Equal(1L, alive.timestamp);
        Assert.Equal(1, alive.subscribed);
    }

    private static byte[] Bytes(string xml) => Encoding.UTF8.GetBytes(xml);

    private static List<string> StrictProblems<T>(byte[] body)
    {
        var unknown = new List<string>();
        var invalid = new List<string>();
        using var stream = new MemoryStream(body);
        XmlFixtures.Deserialize(stream, new XmlSerializer(typeof(T)), Schema.Value, unknown, invalid);
        return unknown.Concat(invalid).ToList();
    }
}
