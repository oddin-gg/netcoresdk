using System.Globalization;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Rest;

/// <summary>
/// What the transport makes of a Retry-After header: seconds, the API's Unix time, an HTTP date,
/// or nothing it can use.
/// </summary>
public class RestTransportRetryAfterTests
{
    /// <summary>Half a second past a whole one, so that the wait to a Unix time shows what the half does.</summary>
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeMilliseconds(1_796_000_000_500L);

    private const long Year = 31_536_000L;

    [Fact]
    public void TheLongestWaitIsOneYearOfSeconds()
    {
        Assert.Equal(31_536_000L, Oddin.OddsFeedSdk.Internal.Rest.RetryAfter.LongestWaitSeconds);
        Assert.Equal(31_536_000L, (long)RetryAfter("31536000")!.Value.TotalSeconds);
        Assert.Equal(TimeSpan.Zero, RetryAfter("31536001"));
    }

    [Fact]
    public void SecondsAreTakenAsTheyAre()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), RetryAfter("5"));
        Assert.Equal(TimeSpan.Zero, RetryAfter("0"));
        Assert.Equal(TimeSpan.FromSeconds(7), RetryAfter(" 7 "));
    }

    [Fact]
    public void TheHeaderNameIsNotCaseSensitive()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), Oddin.OddsFeedSdk.Internal.Rest.RetryAfter.Read(Header("retry-after", "5"), Now));
        Assert.Equal(TimeSpan.FromSeconds(5), Oddin.OddsFeedSdk.Internal.Rest.RetryAfter.Read(Header("RETRY-AFTER", "5"), Now));
    }

    [Fact]
    public void WithoutTheHeaderThereIsNothing()
    {
        Assert.Null(Oddin.OddsFeedSdk.Internal.Rest.RetryAfter.Read(new HttpResponseMessage().Headers, Now));
        Assert.Null(Oddin.OddsFeedSdk.Internal.Rest.RetryAfter.Read(Header("Retry-Later", "5"), Now));
    }

    [Fact]
    public void AUnixTimeAheadIsTheTimeUntilIt()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(2500), RetryAfter("1796000003"));
        Assert.Equal(TimeSpan.FromMilliseconds(2500), RetryAfter(" 1796000003 "));
        Assert.Equal(
            TimeSpan.FromMilliseconds(3_599_500),
            RetryAfter((Now.ToUnixTimeSeconds() + 3600).ToString(CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void AUnixTimeNotAheadIsNoWaitAtAll()
    {
        Assert.Equal(TimeSpan.Zero, RetryAfter(Now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
        Assert.Equal(
            TimeSpan.Zero,
            RetryAfter((Now.ToUnixTimeSeconds() - 60).ToString(CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void ANumberAYearOrLessIsSecondsToWaitAndAMoreIsAUnixTime()
    {
        Assert.Equal(TimeSpan.FromSeconds(Year - 1), RetryAfter((Year - 1).ToString(CultureInfo.InvariantCulture)));
        Assert.Equal(TimeSpan.FromSeconds(Year), RetryAfter(Year.ToString(CultureInfo.InvariantCulture)));
        Assert.Equal(TimeSpan.Zero, RetryAfter((Year + 1).ToString(CultureInfo.InvariantCulture)));
        var farAhead = (Now.ToUnixTimeSeconds() + Year + 1).ToString(CultureInfo.InvariantCulture);
        Assert.Equal(TimeSpan.FromSeconds(Year + 1).Subtract(TimeSpan.FromMilliseconds(500)), RetryAfter(farAhead));
    }

    [Fact]
    public void ATimeBeyondWhatAnInstantHoldsIsAWaitNotAFailure()
    {
        var wait = RetryAfter(long.MaxValue.ToString(CultureInfo.InvariantCulture));
        Assert.NotNull(wait);
        Assert.True(wait > TimeSpan.FromDays(365L * 1000));
    }

    [Fact]
    public void ADateAheadIsTheTimeUntilIt()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(2500), RetryAfter(HttpDateAt(3)));
    }

    [Fact]
    public void ADateMayNameItsZoneAsAnOffset()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(2500), RetryAfter(HttpDateAt(3).Replace("GMT", "+0000", StringComparison.Ordinal)));
        Assert.Equal(TimeSpan.FromMilliseconds(2500), RetryAfter("  " + HttpDateAt(3) + "  "));
    }

    [Fact]
    public void ADateInThePastIsNoWaitAtAll()
    {
        Assert.Equal(TimeSpan.Zero, RetryAfter("Sun, 06 Nov 1994 08:49:37 GMT"));
        Assert.Equal(TimeSpan.Zero, RetryAfter(HttpDateAt(-60)));
    }

    /// <summary>What is not a number or an RFC 1123 date is not an answer: the backoff decides alone.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("soon")]
    [InlineData("-1")]
    [InlineData("-1796000003")]
    [InlineData("1.5")]
    [InlineData("99999999999999999999")]
    [InlineData("Sunday, 06-Nov-94 08:49:37 GMT")]
    [InlineData("Sun Nov  6 08:49:37 1994")]
    [InlineData("Mon, 06 Nov 1994 08:49:37 GMT")]
    public void WhatIsNeitherANumberNorADateIsNothing(string value)
    {
        Assert.Null(RetryAfter(value));
    }

    private static TimeSpan? RetryAfter(string value) => Oddin.OddsFeedSdk.Internal.Rest.RetryAfter.Read(value, Now);

    /// <summary>An RFC 1123 date, <paramref name="seconds"/> from the fixed clock; whole seconds, as the format has.</summary>
    private static string HttpDateAt(long seconds)
    {
        var whole = DateTimeOffset.FromUnixTimeSeconds(Now.ToUnixTimeSeconds()).AddSeconds(seconds);
        return whole.ToUniversalTime().ToString("r", CultureInfo.InvariantCulture);
    }

    private static System.Net.Http.Headers.HttpResponseHeaders Header(string name, string value)
    {
        var response = new HttpResponseMessage();
        response.Headers.TryAddWithoutValidation(name, value);
        return response.Headers;
    }
}
