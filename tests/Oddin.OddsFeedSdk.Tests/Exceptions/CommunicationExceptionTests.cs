using System.Net;
using Oddin.OddsFeedSdk.Exceptions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Exceptions;

/// <summary>The exception of 1.1.39: its constructors, its fields and its text.</summary>
public class CommunicationExceptionTests
{
    [Fact]
    public void TheApiErrorTakesThePlaceOfTheMessage()
    {
        var cause = new IOException("404");
        var failure = new CommunicationException(
            "ERROR. Invalid market ID. - Not Found",
            "https://api.invalid/v1/sports/en/sport_events/od:match:1/summary",
            HttpStatusCode.NotFound,
            "<response/>",
            cause);
        Assert.Equal("ERROR. Invalid market ID. - Not Found", failure.Message);
        Assert.Same(cause, failure.InnerException);
        Assert.Equal(HttpStatusCode.NotFound, failure.ResponseCode);
        Assert.Equal("<response/>", failure.Response);
        Assert.Equal("https://api.invalid/v1/sports/en/sport_events/od:match:1/summary", failure.Url);

        var withoutCause = new CommunicationException(
            "ERROR. Invalid market ID. - Not Found",
            "https://api.invalid/v1/sports/en/sport_events/od:match:1/summary",
            HttpStatusCode.NotFound,
            null);
        Assert.Equal("ERROR. Invalid market ID. - Not Found", withoutCause.Message);
        Assert.Null(withoutCause.InnerException);
    }

    [Fact]
    public void WithoutAnApiErrorTheMessageIsKept()
    {
        var cause = new IOException("timeout");
        var failure = new CommunicationException("request failed", "https://api.invalid/v1/x", cause);
        Assert.Equal("request failed", failure.Message);
        Assert.Same(cause, failure.InnerException);
        Assert.Equal("https://api.invalid/v1/x", failure.Url);

        var plain = new CommunicationException("request failed");
        Assert.Equal("request failed", plain.Message);
        Assert.Null(plain.InnerException);
        Assert.Null(plain.Url);

        var noCause = new CommunicationException("request failed", "https://api.invalid/v1/x", null);
        Assert.Equal("request failed", noCause.Message);
        Assert.Null(noCause.InnerException);
    }

    [Fact]
    public void TheExceptionOfOneOneThirtyNineWithEachConstructor()
    {
        var sdk = new SdkException("sdk");
        Assert.Equal("sdk", sdk.Message);
        Assert.Null(sdk.InnerException);
        var inner = new InvalidOperationException("inner");
        var sdkWithCause = new SdkException("sdk", inner);
        Assert.Equal("sdk", sdkWithCause.Message);
        Assert.Same(inner, sdkWithCause.InnerException);

        var one = new CommunicationException("one");
        Assert.Equal("one", one.Message);
        Assert.Null(one.Url);
        Assert.Equal((HttpStatusCode)0, one.ResponseCode);
        Assert.Null(one.Response);
        Assert.Null(one.InnerException);
        Assert.Equal("Url=|ResponseCode=0|Response=", one.ToString());

        var two = new CommunicationException("two", "https://api.invalid/v1/x", inner);
        Assert.Equal("two", two.Message);
        Assert.Equal("https://api.invalid/v1/x", two.Url);
        Assert.Equal((HttpStatusCode)0, two.ResponseCode);
        Assert.Null(two.Response);
        Assert.Same(inner, two.InnerException);
        Assert.Equal("Url=https://api.invalid/v1/x|ResponseCode=0|Response=", two.ToString());

        var three = new CommunicationException("three", "https://api.invalid/v1/x", HttpStatusCode.BadGateway, inner);
        Assert.Equal("three", three.Message);
        Assert.Equal("https://api.invalid/v1/x", three.Url);
        Assert.Equal(HttpStatusCode.BadGateway, three.ResponseCode);
        Assert.Null(three.Response);
        Assert.Same(inner, three.InnerException);
        Assert.Equal("Url=https://api.invalid/v1/x|ResponseCode=BadGateway|Response=", three.ToString());

        var four = new CommunicationException("four", "https://api.invalid/v1/x", HttpStatusCode.NotFound, "body", inner);
        Assert.Equal("four", four.Message);
        Assert.Equal("https://api.invalid/v1/x", four.Url);
        Assert.Equal(HttpStatusCode.NotFound, four.ResponseCode);
        Assert.Equal("body", four.Response);
        Assert.Same(inner, four.InnerException);
        Assert.Equal("Url=https://api.invalid/v1/x|ResponseCode=NotFound|Response=body", four.ToString());
    }
}
