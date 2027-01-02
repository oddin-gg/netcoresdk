using Oddin.OddsFeedSdk.Internal.Amqp;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Amqp;

/// <summary>What the transport's close report says did not end, with a part whose end is not known.</summary>
public class TransportCloseReportTest
{
    [Theory]
    [InlineData(true, true, true, true, null)]
    [InlineData(true, false, true, false, "the library's close")]
    [InlineData(true, true, false, false, "the library's dispose")]
    [InlineData(true, false, false, false, "the library's close, the library's dispose")]
    [InlineData(true, false, null, false, "the library's close")]
    [InlineData(true, null, false, false, "the library's dispose")]
    [InlineData(true, null, null, false, "")]
    [InlineData(false, null, null, false, "the transport's loop")]
    [InlineData(false, false, null, false, "the transport's loop, the library's close")]
    [InlineData(false, null, false, false, "the transport's loop, the library's dispose")]
    [InlineData(false, true, true, false, "the transport's loop")]
    public void TheReportNamesOnlyThePartsKnownNotToHaveEnded(
        bool loopEnded,
        bool? closeEnded,
        bool? disposeEnded,
        bool allEnded,
        string? notEnded)
    {
        var report = new TransportCloseReport(loopEnded, closeEnded, disposeEnded);

        Assert.Equal(allEnded, report.AllEnded);
        Assert.Equal(notEnded, report.NotEnded);
    }

    [Fact]
    public void TheUnderWayReportNamesOnlyTheLoop()
    {
        Assert.Equal(new TransportCloseReport(false, null, null), TransportCloseReport.UnderWay);
        Assert.False(TransportCloseReport.UnderWay.AllEnded);
        Assert.Equal("the transport's loop", TransportCloseReport.UnderWay.NotEnded);
        Assert.True(TransportCloseReport.Ended.AllEnded);
        Assert.Null(TransportCloseReport.Ended.NotEnded);
    }
}
