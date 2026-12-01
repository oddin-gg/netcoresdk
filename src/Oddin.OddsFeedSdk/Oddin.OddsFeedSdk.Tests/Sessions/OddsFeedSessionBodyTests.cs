using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using System.Reflection;
using System.Text;
using Oddin.OddsFeedSdk.AMQP.EventArguments;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.AMQP;
using Oddin.OddsFeedSdk.AMQP.Messages;
using Oddin.OddsFeedSdk.API;
using Oddin.OddsFeedSdk.API.Abstractions;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.Managers.Recovery;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using Oddin.OddsFeedSdk.Sessions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Sessions;

// Drives the session's delivery handler without a broker. The producer manager stub knows no
// producer, so a body that parses stops at the producer filter; the stub records that it got there.
[Collection(SerialOutputCollection.Name)]
public class OddsFeedSessionBodyTests
{
    private const string RoutingKey = "hi.pre.-.alive.-.-.-.-";
    private const string DecodeFailureKey = "hi.pre.-.odds_change.1.od:match.123.-";
    private const string AliveXml = "<alive product=\"7\" timestamp=\"1700000000000\" subscribed=\"1\"/>";

    [Fact]
    public void PlainBodyIsParsedAndRaisesNoUnparsableEvent()
    {
        var run = Deliver(Encoding.UTF8.GetBytes(AliveXml), null);

        Assert.Equal(new[] { 7 }, run.ProducerLookups);
        Assert.Empty(run.Unparsable);
        Assert.Equal(AliveXml, Assert.Single(run.Raw).GetRawMessage());
    }

    [Fact]
    public void GzipBodyIsHandledLikeItsPlainTwin()
    {
        var plain = Deliver(Encoding.UTF8.GetBytes(AliveXml), null);
        var gzip = Deliver(Gzip(AliveXml), "gzip");

        Assert.Equal(plain.ProducerLookups, gzip.ProducerLookups);
        Assert.Empty(gzip.Unparsable);
        Assert.Equal(AliveXml, Assert.Single(gzip.Raw).GetRawMessage());
    }

    [Theory]
    [InlineData("GZIP")]
    [InlineData("  Gzip ")]
    public void ContentEncodingIsMatchedIgnoringCaseAndWhitespace(string contentEncoding)
    {
        var run = Deliver(Gzip(AliveXml), contentEncoding);

        Assert.Equal(new[] { 7 }, run.ProducerLookups);
        Assert.Empty(run.Unparsable);
        Assert.Equal(AliveXml, Assert.Single(run.Raw).GetRawMessage());
    }

    [Fact]
    public void TruncatedGzipBodyRaisesTheUnparsableEvent()
    {
        var gzip = Gzip(AliveXml);
        var truncated = gzip[..(gzip.Length - 3)]; // inside the trailer: the XML itself is complete

        var run = Deliver(truncated, "gzip", DecodeFailureKey);

        Assert.Empty(run.ProducerLookups);
        Assert.Empty(run.Raw);
        AssertReportedAsReceived(run, truncated, MessageBodyDecoder.CutBody);
    }

    [Fact]
    public void GzipBodyDecodingToMoreThanTheCapRaisesTheUnparsableEvent()
    {
        var body = GzipPadded(MessageBodyDecoder.MaxDecodedBytes + 1);

        var run = Deliver(body, "gzip", DecodeFailureKey);

        Assert.Empty(run.ProducerLookups);
        Assert.Empty(run.Raw);
        AssertReportedAsReceived(run, body, MessageBodyDecoder.OverTheCap);
    }

    [Fact]
    public void GzipBodyWithTwoMembersRaisesTheUnparsableEventAndLogsWhy()
    {
        var body = Gzip(AliveXml).Concat(Gzip(AliveXml)).ToArray();

        var run = Deliver(body, "gzip", DecodeFailureKey);

        Assert.Empty(run.Raw);
        AssertReportedAsReceived(run, body, MessageBodyDecoder.BytesAfterTheMember);
    }

    [Fact]
    public void GzipBodyWithAWrongTrailerRaisesTheUnparsableEventAndLogsWhy()
    {
        var body = Gzip(AliveXml);
        body[^6] ^= 0xFF;

        var run = Deliver(body, "gzip", DecodeFailureKey);

        Assert.Empty(run.Raw);
        AssertReportedAsReceived(run, body, MessageBodyDecoder.TrailerMismatch);
    }

    [Fact]
    public void GzipBodyWithACutHeaderRaisesTheUnparsableEventAndLogsWhy()
    {
        var body = Gzip(AliveXml)[..6];

        var run = Deliver(body, "gzip", DecodeFailureKey);

        Assert.Empty(run.Raw);
        AssertReportedAsReceived(run, body, MessageBodyDecoder.BadHeader);
    }

    // A complete member of an empty payload is a valid gzip body: it decodes to zero bytes, which then go
    // the way an empty plain body goes.
    [Fact]
    public void GzipMemberOfAnEmptyPayloadIsHandledLikeAnEmptyPlainBody()
    {
        var plain = Deliver(Array.Empty<byte>(), null);
        var gzip = Deliver(Oddin.OddsFeedSdk.Tests.Common.MessageBodyDecoderTests.EmptyMember, "gzip");

        Assert.Empty(gzip.ProducerLookups);
        Assert.Equal(plain.Raw.Count, gzip.Raw.Count);
        Assert.Equal("", Assert.Single(gzip.Raw).GetRawMessage());
        Assert.Equal("", Assert.Single(gzip.Unparsable).GetRawMessage());
        Assert.Empty(TestSdkLogger.Logger.Entries.Where(e => e.Level == LogLevel.Warning));
    }

    // The event carries the bytes as received (still compressed), read back through the same
    // UTF-8 accessor, and the message type, producer and event id of the delivery's routing key.
    private static void AssertReportedAsReceived(Run run, byte[] received, string reason)
    {
        var unparsable = Assert.Single(run.Unparsable);

        Assert.Equal(Encoding.UTF8.GetString(received), unparsable.GetRawMessage());
        Assert.Equal(MessageType.ODDS_CHANGE, unparsable.MessageType);
        Assert.Equal(TopicParsingHelper.GetProducer(DecodeFailureKey), unparsable.Producer);
        Assert.Equal(TopicParsingHelper.GetEventId(DecodeFailureKey), unparsable.EventId);
        Assert.False(string.IsNullOrEmpty(unparsable.EventId));

        var warning = Assert.Single(TestSdkLogger.Logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains(DecodeFailureKey, warning.Message);
        Assert.Contains("gzip", warning.Message);

        // the line says why the body was refused, in one line and without any of its bytes
        Assert.Contains(reason, warning.Message);
        foreach (var other in AllReasons.Where(r => r != reason))
            Assert.DoesNotContain(other, warning.Message);
        Assert.DoesNotContain('\n', warning.Message);
        Assert.DoesNotContain('\r', warning.Message);
        Assert.DoesNotContain(Convert.ToBase64String(received), warning.Message);
        Assert.True(warning.Message.Length < 300, $"{warning.Message.Length} characters");
    }

    private static readonly string[] AllReasons =
    {
        MessageBodyDecoder.BadHeader, MessageBodyDecoder.CorruptData, MessageBodyDecoder.CutBody,
        MessageBodyDecoder.BytesAfterTheMember, MessageBodyDecoder.OverTheCap, MessageBodyDecoder.TrailerMismatch
    };

    private const string BetStopKey = "hi.pre.-.bet_stop.42.-.123.-";

    private const string BetStopXml =
        "<bet_stop product=\"7\" event_id=\"od:match:123\" timestamp=\"1700000000000\" groups=\"all\" market_status=\"1\"/>";

    [Fact]
    public void TypedPathReceivesTheDecodedBodyOfAGzipDeliveryAsItsPlainTwinDoes()
    {
        var plain = Deliver(Encoding.UTF8.GetBytes(BetStopXml), null, BetStopKey, true);
        var gzip = Deliver(Gzip(BetStopXml), "gzip", BetStopKey, true);

        var expected = Assert.Single(plain.Mapper.BetStopRawMessages);
        Assert.Equal(Encoding.UTF8.GetBytes(BetStopXml), expected);
        Assert.Equal(expected, Assert.Single(gzip.Mapper.BetStopRawMessages));
        Assert.Empty(gzip.Unparsable);
    }

    [Fact]
    public void GzipBodyWithMalformedXmlReportsTheDecodedTextToBothEvents()
    {
        const string text = "this is not xml at all";

        var run = Deliver(Gzip(text), "gzip");

        Assert.Equal(text, Assert.Single(run.Raw).GetRawMessage());
        Assert.Equal(text, Assert.Single(run.Unparsable).GetRawMessage());
        Assert.Empty(run.ProducerLookups);
    }

    [Fact]
    public void RoutingKeyWithLineBreaksIsLoggedOnOneLine()
    {
        const string key = "hi.pre.-.odds_change.1.od:match.1\r\nforged log line\u0007.-";
        TestSdkLogger.Logger.Clear();

        Deliver(Gzip(AliveXml)[..10], "gzip", key);

        var warning = Assert.Single(TestSdkLogger.Logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.DoesNotContain('\r', warning.Message);
        Assert.DoesNotContain('\n', warning.Message);
        Assert.Contains("od:match.1??forged log line?.-", warning.Message);
    }

    [Theory]
    [InlineData('\u2028')]
    [InlineData('\u2029')]
    public void RoutingKeyWithUnicodeSeparatorsIsLoggedWithoutThem(char separator)
    {
        var key = "hi.pre.-.odds_change.1.od:match.1" + separator + "forged.-";
        TestSdkLogger.Logger.Clear();

        Deliver(Gzip(AliveXml)[..10], "gzip", key);

        var warning = Assert.Single(TestSdkLogger.Logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.DoesNotContain(separator, warning.Message);
        Assert.Contains("od:match.1?forged.-", warning.Message);
    }

    [Fact]
    public void GzipBodyWithAnInvalidDeflateBlockRaisesTheUnparsableEvent()
    {
        var body = Gzip(AliveXml);
        body[10] = 0x07; // final block of the reserved type 3: the inflater throws

        var run = Deliver(body, "gzip", DecodeFailureKey);

        Assert.Empty(run.ProducerLookups);
        Assert.Empty(run.Raw);
        AssertReportedAsReceived(run, body, MessageBodyDecoder.CorruptData);
    }

    [Fact]
    public void GzipBodyWithACorruptedDeflateStreamRaisesTheUnparsableEvent()
    {
        var body = Gzip(string.Concat(Enumerable.Range(0, 400).Select(i => $"<odds id=\"{i * 7919 % 1000}\"/>")));
        body[10 + (body.Length - 18) / 2] ^= 0xFF;

        var run = Deliver(body, "gzip", DecodeFailureKey);

        // a flipped byte either breaks the deflate structure or inflates to other bytes that the trailer exposes
        Assert.False(MessageBodyDecoder.TryDecode(body, "gzip", out _, out var reason));
        Assert.Contains(reason, new[] { MessageBodyDecoder.CorruptData, MessageBodyDecoder.TrailerMismatch });

        Assert.Empty(run.ProducerLookups);
        AssertReportedAsReceived(run, body, reason);
    }

    [Fact]
    public void LongRoutingKeyIsCutInTheLog()
    {
        var key = "hi.pre.-.odds_change.1.od:match.1." + new string('x', 5000);
        TestSdkLogger.Logger.Clear();

        Deliver(Gzip(AliveXml)[..10], "gzip", key);

        var warning = Assert.Single(TestSdkLogger.Logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.True(warning.Message.Length < 600, $"{warning.Message.Length} characters");
        Assert.DoesNotContain(new string('x', 300), warning.Message);
    }

    [Fact]
    public void BodyWithAnUnknownEncodingTakesThePlainPath()
    {
        var run = Deliver(Encoding.UTF8.GetBytes(AliveXml), "br");

        Assert.Equal(new[] { 7 }, run.ProducerLookups);
        Assert.Empty(run.Unparsable);
    }

    [Fact]
    public void GzipBytesWithoutTheGzipEncodingTakeThePlainPathAndAreUnparsable()
    {
        var run = Deliver(Gzip(AliveXml), null);

        Assert.Empty(run.ProducerLookups);
        Assert.Single(run.Unparsable);
    }

    [Theory]
    [InlineData("this is not xml at all")]
    [InlineData("")]
    [InlineData("<alive product=\"7\"")]
    [InlineData("<alive product=\"not a number\" timestamp=\"1\" subscribed=\"1\"/>")]
    [InlineData("<unknown/>")]
    public void PlainBodyThatCannotBeParsedRaisesTheUnparsableEvent(string body)
    {
        var run = Deliver(Encoding.UTF8.GetBytes(body), null);

        Assert.Empty(run.ProducerLookups);
        Assert.Equal(body, Assert.Single(run.Unparsable).GetRawMessage());
    }

    private static Run Deliver(byte[] body, string contentEncoding, string routingKey = RoutingKey,
        bool producerIsEnabled = false)
    {
        TestSdkLogger.Logger.Clear(); // the entries seen afterwards are this delivery's
        var producers = new RecordingProducerManager();
        var mapper = new RecordingMapper();
        var configuration = new StubConfiguration();
        RecoveryManager recovery = null;
        CacheManager cache = null;
        if (producerIsEnabled)
        {
            // Enough of the real collaborators for a message that passes the producer filter to reach the mapper.
            producers.Known = new Producer(new ProducerData(7, "producer", "producer", true, "http://localhost",
                "live|prematch", 10));
            recovery = new RecoveryManager(configuration, producers, DispatchProxy.Create<IApiClient, NoApiClient>(),
                new FixedRequestIds());
            cache = new CacheManager(null, null, null, null, null, null, null, null, null);
        }

        var session = new OddsFeedSession(
            null,
            configuration,
            mapper,
            MessageInterest.AllMessages,
            producers,
            recovery,
            cache,
            null,
            null,
            null,
            null);
        var run = new Run(producers, mapper);
        session.OnRawFeedMessageReceived += (_, e) => run.Raw.Add(e);
        session.OnUnparsableMessageReceived += (_, e) => run.Unparsable.Add(e);

        var properties = PropertiesProxy.Create(contentEncoding);

        session.OnReceived(null, new BasicDeliverEventArgs("tag", 1, false, "exchange", routingKey, properties, body));
        return run;
    }

    private static byte[] Gzip(string text) => TestGzip.Compress(Encoding.UTF8.GetBytes(text));

    // Valid XML that decodes to exactly the given length: trailing whitespace is allowed after the root.
    private static byte[] GzipPadded(int length) =>
        TestGzip.Compress(Encoding.UTF8.GetBytes(AliveXml.PadRight(length)));

    // The broker client's BasicProperties class is not public: answer every property with its
    // default and ContentEncoding with the value under test.
    private class PropertiesProxy : DispatchProxy
    {
        private string _contentEncoding;

        internal static IBasicProperties Create(string contentEncoding)
        {
            var proxy = Create<IBasicProperties, PropertiesProxy>();
            ((PropertiesProxy)(object)proxy)._contentEncoding = contentEncoding;
            return proxy;
        }

        protected override object Invoke(MethodInfo targetMethod, object[] args) =>
            targetMethod.Name switch
            {
                "get_ContentEncoding" => _contentEncoding,
                "IsContentEncodingPresent" => _contentEncoding != null,
                _ => targetMethod.ReturnType.IsValueType && targetMethod.ReturnType != typeof(void)
                    ? Activator.CreateInstance(targetMethod.ReturnType)
                    : null
            };
    }

    private sealed class Run
    {
        private readonly RecordingProducerManager _producers;

        public Run(RecordingProducerManager producers, RecordingMapper mapper)
        {
            _producers = producers;
            Mapper = mapper;
        }

        public RecordingMapper Mapper { get; }

        public List<RawMessageEventArgs> Raw { get; } = new();

        public List<UnparsableMessageEventArgs> Unparsable { get; } = new();

        public IReadOnlyList<int> ProducerLookups => _producers.Lookups;
    }

    private sealed class RecordingProducerManager : IProducerManager
    {
        public List<int> Lookups { get; } = new();

        public IProducer Known { get; set; }

        public IReadOnlyCollection<IProducer> Producers => Array.Empty<IProducer>();

        public IProducer Get(int id)
        {
            Lookups.Add(id);
            return Known;
        }

        public IProducer Get(string name) => null;

        public void DisableProducer(int id) { }

        public bool Exists(int id) => false;

        public bool Exists(string name) => false;

        public void AddTimestampBeforeDisconnect(int id, DateTime timestamp) { }

        public void RemoveTimestampBeforeDisconnect(int id) { }

        public void Lock() { }
    }

    private sealed class FixedRequestIds : IRequestIdFactory
    {
        public long GetNext() => 1;
    }

    // Answers every call with the default value; the typed path under test never calls the API.
    private class NoApiClient : DispatchProxy
    {
        protected override object Invoke(MethodInfo targetMethod, object[] args) => null;
    }

    private sealed class RecordingMapper : IFeedMessageMapper
    {
        public IOddsChange<T> MapOddsChange<T>(odds_change message, IEnumerable<CultureInfo> cultures, byte[] rawMessage)
            where T : ISportEvent => throw new NotSupportedException();

        public List<byte[]> BetStopRawMessages { get; } = new();

        public IBetStop<T> MapBetStop<T>(bet_stop message, IEnumerable<CultureInfo> cultures, byte[] rawMessage)
            where T : ISportEvent
        {
            BetStopRawMessages.Add(rawMessage);
            return null;
        }

        public IBetSettlement<T> MapBetSettlement<T>(bet_settlement message, IEnumerable<CultureInfo> cultures,
            byte[] rawMessage) where T : ISportEvent => throw new NotSupportedException();

        public IRollbackBetSettlement<T> MapRollbackBetSettlement<T>(rollback_bet_settlement message,
            IEnumerable<CultureInfo> cultures, byte[] rawMessage) where T : ISportEvent =>
            throw new NotSupportedException();

        public IRollbackBetCancel<T> MapRollbackBetCancel<T>(rollback_bet_cancel message,
            IEnumerable<CultureInfo> cultures, byte[] rawMessage) where T : ISportEvent =>
            throw new NotSupportedException();

        public IBetCancel<T> MapBetCancel<T>(bet_cancel message, IEnumerable<CultureInfo> cultures, byte[] rawMessage)
            where T : ISportEvent => throw new NotSupportedException();

        public IFixtureChange<T> MapFixtureChange<T>(fixture_change message, IEnumerable<CultureInfo> cultures,
            byte[] rawMessage) where T : ISportEvent => throw new NotSupportedException();
    }

    private sealed class StubConfiguration : IFeedConfiguration
    {
        public string AccessToken => "token";
        public CultureInfo DefaultLocale => new("en");
        public int MaxInactivitySeconds => 20;
        public int MaxRecoveryExecutionMinutes => 60;
        public int? NodeId => null;
        public ExceptionHandlingStrategy ExceptionHandlingStrategy => ExceptionHandlingStrategy.CATCH;
        public string Host => "localhost";
        public int Port => 5672;
        public bool UseSsl => false;
        public string ApiHost => "localhost";
        public bool UseApiSsl => false;
        public int HttpClientTimeout => 10;
        public int InitialSnapshotTimeInMinutes => 5;
    }
}
