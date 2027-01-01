using System.IO.Compression;
using System.Text;
using Oddin.OddsFeedSdk.AMQP.EventArguments;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Dispatch.EventArguments;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Sessions;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>
/// A gzip body as the session dispatcher reads it: decoded like its plain twin, compared without case
/// and spaces, refused with its reason or as an oversized body, and acknowledged either way.
/// </summary>
public class SessionDispatcherBodiesTest : IAsyncLifetime
{
    private readonly SessionDispatchWorld _world = new();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await _world.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private static string Xml => Fixtures.Read(SessionDispatchWorld.OddsChange);

    private static string Key => FeedMessages.RoutingKey(Xml);

    [Fact]
    public void AGzipBodyArrivesDecodedLikeItsPlainTwin()
    {
        string xml = Xml;
        byte[] plain = Encoding.UTF8.GetBytes(xml);
        string key = Key;
        long now = _world.Clock.WallMillis();
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);

        _world.Handle(dispatcher, xml);
        dispatcher.Handle(_world.Delivery(Gzip(plain), key, "gzip"));

        Assert.Equal(
            ["OnOddsChange", "OnOddsChange"],
            _world.Listener.Messages.Select(received => received.Callback));
        var twin = (IEventMessage<ISportEvent>)_world.Listener.Messages[0].Message!;
        var decoded = (IEventMessage<ISportEvent>)_world.Listener.Messages[1].Message!;
        Assert.Equal(plain, twin.RawMessage);
        Assert.Equal(plain, decoded.RawMessage);
        Assert.Equal(now - 500, decoded.Timestamps.Sent);
        Assert.Equal(twin.Timestamps.Sent, decoded.Timestamps.Sent);
        Assert.Equal(_world.Listener.RawCalls[0], _world.Listener.RawCalls[1]);
        Assert.Equal(xml, _world.Listener.RawBodies[0]);
        Assert.Equal(xml, _world.Listener.RawBodies[1]);
        Assert.Empty(_world.Listener.Unparsable);
        Assert.False(_world.HasFailure);
        Assert.Equal(0, dispatcher.SdkFailures);
        Assert.Equal(0, dispatcher.CallbackFailures);
        Assert.Equal(new ulong[] { 1, 2 }, _world.Deliveries.Acked);
        Assert.Equal(2, dispatcher.Handled);
        Assert.Equal(0, dispatcher.Unparsable);
        Assert.Equal(0, dispatcher.Oversized);
    }

    [Theory]
    [InlineData("GZIP")]
    [InlineData(" gzip ")]
    [InlineData("Gzip")]
    [InlineData("\tgzip")]
    public void TheGzipContentEncodingIsComparedWithoutCaseAndSpaces(string contentEncoding)
    {
        string xml = Xml;
        byte[] plain = Encoding.UTF8.GetBytes(xml);
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);

        dispatcher.Handle(_world.Delivery(Gzip(plain), Key, contentEncoding));

        var received = Assert.Single(_world.Listener.Messages);
        Assert.Equal(plain, ((IEventMessage<ISportEvent>)received.Message!).RawMessage);
        Assert.Empty(_world.Listener.Unparsable);
        Assert.False(_world.HasFailure);
        Assert.Equal(0, dispatcher.SdkFailures);
        Assert.Equal(0, dispatcher.CallbackFailures);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Equal(1, dispatcher.Handled);
    }

    [Theory]
    [InlineData("deflate")]
    [InlineData("br")]
    [InlineData("identity")]
    [InlineData("gzip, br")]
    public async Task AnotherContentEncodingIsThePlainBodyHandedOnAsItIs(string contentEncoding)
    {
        string xml = Xml;
        byte[] compressed = Gzip(Encoding.UTF8.GetBytes(xml));
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);

        dispatcher.Handle(_world.Delivery(compressed, Key, contentEncoding));

        UnparsableMessageEventArgs unparsable = Assert.Single(_world.Listener.Unparsable);
        Assert.Equal(Encoding.UTF8.GetString(compressed), unparsable.GetRawMessage());
        Assert.NotEqual(xml, unparsable.GetRawMessage());
        Assert.Equal(Encoding.UTF8.GetString(compressed), Assert.Single(_world.Listener.RawBodies));
        Assert.Empty(_world.Listener.Messages);
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("decode", failure.Callback);
        Assert.False(failure.IsClientCode);
        Assert.StartsWith(
            "message is not a well-formed feed message",
            failure.Exception.Message,
            StringComparison.Ordinal);
        Assert.Equal(0, dispatcher.Oversized);
        Assert.Equal(1, dispatcher.Unparsable);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Equal(1, dispatcher.Handled);
    }

    [Fact]
    public async Task ATruncatedGzipBodyArrivesWithoutABodyAndWithItsReason()
    {
        string xml = Xml;
        byte[] plain = Encoding.UTF8.GetBytes(xml);
        byte[] compressed = Gzip(plain);
        byte[] truncated = compressed[..(compressed.Length / 2)];
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);

        dispatcher.Handle(_world.Delivery(truncated, Key, "gzip"));

        UnparsableMessageEventArgs unparsable = Assert.Single(_world.Listener.Unparsable);
        Assert.Null(unparsable.GetRawMessage());
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("decode", failure.Callback);
        Assert.False(failure.IsClientCode);
        Assert.StartsWith("a gzip body that cannot be decoded", failure.Exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, dispatcher.Oversized);
        Assert.Equal(1, dispatcher.Unparsable);
        Assert.Empty(_world.Listener.Messages);
        Assert.Single(_world.Deliveries.Acked);

        dispatcher.Handle(_world.Delivery(compressed, Key, "gzip"));
        var received = Assert.Single(_world.Listener.Messages);
        Assert.Equal(plain, ((IEventMessage<ISportEvent>)received.Message!).RawMessage);
        Assert.Single(_world.Listener.Unparsable);
        Assert.Equal(new ulong[] { 1, 2 }, _world.Deliveries.Acked);
        Assert.Equal(2, dispatcher.Handled);
    }

    [Fact]
    public async Task AGzipBodyThatDecodesToMoreThanTheMaximumSizeArrivesWithoutABodyAndAtTheMaximumItDecodes()
    {
        string xml = Xml;
        byte[] plain = Encoding.UTF8.GetBytes(xml);
        byte[] compressed = Gzip(plain);
        Assert.True(
            compressed.Length < plain.Length - 1,
            "small enough to pass the check of the body as it arrives");
        string key = Key;

        SessionDispatcher over = _world.Dispatcher(MessageInterest.AllMessages, maxMessageSize: plain.Length - 1);
        over.Handle(_world.Delivery(compressed, key, "gzip"));
        UnparsableMessageEventArgs unparsable = Assert.Single(_world.Listener.Unparsable);
        Assert.Null(unparsable.GetRawMessage());
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("decode", failure.Callback);
        Assert.False(failure.IsClientCode);
        Assert.Contains(
            "more than the maximum message size of " + (plain.Length - 1),
            failure.Exception.Message,
            StringComparison.Ordinal);
        Assert.DoesNotContain(xml, failure.Exception.Message, StringComparison.Ordinal);
        Assert.Equal(0, over.Oversized);
        Assert.Equal(1, over.Unparsable);
        Assert.Empty(_world.Listener.Messages);
        Assert.Single(_world.Deliveries.Acked);

        SessionDispatcher at = _world.Dispatcher(MessageInterest.AllMessages, maxMessageSize: plain.Length);
        at.Handle(_world.Delivery(compressed, key, "gzip"));
        var received = Assert.Single(_world.Listener.Messages);
        Assert.Equal(plain, ((IEventMessage<ISportEvent>)received.Message!).RawMessage);
        Assert.Single(_world.Listener.Unparsable);
        Assert.Equal(new ulong[] { 1, 2 }, _world.Deliveries.Acked);
        Assert.Equal(1, at.Handled);
    }

    [Fact]
    public async Task AGzipBodyOfManyEmptyMembersIsRefusedAcknowledgedAndTheNextDeliveryArrives()
    {
        string xml = Xml;
        byte[] plain = Encoding.UTF8.GetBytes(xml);
        byte[] member = Gzip(Array.Empty<byte>());
        // as many as fit under the default maximum message size
        var body = new byte[(1 << 20) / member.Length * member.Length];
        for (int at = 0; at < body.Length; at += member.Length)
            Array.Copy(member, 0, body, at, member.Length);
        SessionDispatcher dispatcher = _world.Dispatcher(MessageInterest.AllMessages);
        string key = Key;

        dispatcher.Handle(_world.Delivery(body, key, "gzip"));
        dispatcher.Handle(_world.Delivery(Gzip(plain), key, "gzip"));

        UnparsableMessageEventArgs unparsable = Assert.Single(_world.Listener.Unparsable);
        Assert.Null(unparsable.GetRawMessage());
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("decode", failure.Callback);
        Assert.False(failure.IsClientCode);
        Assert.StartsWith(
            "a gzip body that cannot be decoded: it has more than one member",
            failure.Exception.Message,
            StringComparison.Ordinal);
        Assert.Equal(0, dispatcher.Oversized);
        Assert.Equal(1, dispatcher.Unparsable);
        var received = Assert.Single(_world.Listener.Messages);
        Assert.Equal(plain, ((IEventMessage<ISportEvent>)received.Message!).RawMessage);
        Assert.Equal(new ulong[] { 1, 2 }, _world.Deliveries.Acked);
        Assert.Equal(2, dispatcher.Handled);
    }

    [Fact]
    public async Task AGzipBodyOverTheMaximumSizeAsItArrivesIsRefusedBeforeItIsDecoded()
    {
        string xml = Xml;
        byte[] compressed = Gzip(Encoding.UTF8.GetBytes(xml));
        SessionDispatcher dispatcher = _world.Dispatcher(
            MessageInterest.AllMessages,
            maxMessageSize: compressed.Length - 1);

        dispatcher.Handle(_world.Delivery(compressed, Key, "gzip"));

        UnparsableMessageEventArgs unparsable = Assert.Single(_world.Listener.Unparsable);
        Assert.Null(unparsable.GetRawMessage());
        CallbackFailureEventArgs failure = await _world.NextFailureAsync();
        Assert.Equal("decode", failure.Callback);
        Assert.False(failure.IsClientCode);
        Assert.StartsWith(
            "a message of " + compressed.Length + " bytes, over the maximum message size",
            failure.Exception.Message,
            StringComparison.Ordinal);
        Assert.DoesNotContain("gzip", failure.Exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, dispatcher.Oversized);
        Assert.Equal(1, dispatcher.Unparsable);
        Assert.Empty(_world.Listener.Messages);
        Assert.Single(_world.Deliveries.Acked);
        Assert.Equal(1, dispatcher.Handled);
    }

    private static byte[] Gzip(byte[] plain)
    {
        if (plain.Length == 0)
            return (byte[])EmptyMember.Clone();
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(plain, 0, plain.Length);
        return output.ToArray();
    }

    // A complete member of an empty payload, written out so the tests do not depend on what the encoder
    // of the running framework writes for empty input: the 10-byte header, an empty final fixed-Huffman
    // block (03 00), then the CRC-32 and the size, both zero.
    private static readonly byte[] EmptyMember =
    {
        0x1F, 0x8B, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF,
        0x03, 0x00,
        0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00
    };
}
