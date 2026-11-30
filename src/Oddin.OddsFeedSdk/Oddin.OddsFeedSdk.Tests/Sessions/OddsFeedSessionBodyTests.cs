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
        AssertReportedAsReceived(run, truncated);
    }

    [Fact]
    public void GzipBodyDecodingToMoreThanTheCapRaisesTheUnparsableEvent()
    {
        var body = GzipPadded(MessageBodyDecoder.MaxDecodedBytes + 1);

        var run = Deliver(body, "gzip", DecodeFailureKey);

        Assert.Empty(run.ProducerLookups);
        Assert.Empty(run.Raw);
        AssertReportedAsReceived(run, body);
    }

    // The event carries the bytes as received (still compressed), read back through the same
    // UTF-8 accessor, and the message type, producer and event id of the delivery's routing key.
    private static void AssertReportedAsReceived(Run run, byte[] received)
    {
        var unparsable = Assert.Single(run.Unparsable);

        Assert.Equal(Encoding.UTF8.GetString(received), unparsable.GetRawMessage());
        Assert.Equal(MessageType.ODDS_CHANGE, unparsable.MessageType);
        Assert.Equal(TopicParsingHelper.GetProducer(DecodeFailureKey), unparsable.Producer);
        Assert.Equal(TopicParsingHelper.GetEventId(DecodeFailureKey), unparsable.EventId);
        Assert.False(string.IsNullOrEmpty(unparsable.EventId));

        Assert.Contains(TestSdkLogger.Logger.Entries,
            e => e.Level == LogLevel.Warning && e.Message.Contains(DecodeFailureKey) && e.Message.Contains("gzip"));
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

    private static Run Deliver(byte[] body, string contentEncoding, string routingKey = RoutingKey)
    {
        var producers = new RecordingProducerManager();
        var session = new OddsFeedSession(
            null,
            new StubConfiguration(),
            new StubMapper(),
            MessageInterest.AllMessages,
            producers,
            null,
            null,
            null,
            null,
            null,
            null);
        var run = new Run(producers);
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

        public Run(RecordingProducerManager producers) => _producers = producers;

        public List<RawMessageEventArgs> Raw { get; } = new();

        public List<UnparsableMessageEventArgs> Unparsable { get; } = new();

        public IReadOnlyList<int> ProducerLookups => _producers.Lookups;
    }

    private sealed class RecordingProducerManager : IProducerManager
    {
        public List<int> Lookups { get; } = new();

        public IReadOnlyCollection<IProducer> Producers => Array.Empty<IProducer>();

        public IProducer Get(int id)
        {
            Lookups.Add(id);
            return null;
        }

        public IProducer Get(string name) => null;

        public void DisableProducer(int id) { }

        public bool Exists(int id) => false;

        public bool Exists(string name) => false;

        public void AddTimestampBeforeDisconnect(int id, DateTime timestamp) { }

        public void RemoveTimestampBeforeDisconnect(int id) { }

        public void Lock() { }
    }

    private sealed class StubMapper : IFeedMessageMapper
    {
        public IOddsChange<T> MapOddsChange<T>(odds_change message, IEnumerable<CultureInfo> cultures, byte[] rawMessage)
            where T : ISportEvent => throw new NotSupportedException();

        public IBetStop<T> MapBetStop<T>(bet_stop message, IEnumerable<CultureInfo> cultures, byte[] rawMessage)
            where T : ISportEvent => throw new NotSupportedException();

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
