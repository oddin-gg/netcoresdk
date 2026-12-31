using Oddin.OddsFeedSdk.Common;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Common;

public class TimestampTest
{
    [Fact]
    public void ConvertsToEpochMilliseconds()
    {
        var dateTime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);

        Assert.Equal(1577934245000L, dateTime.ToEpochTimeMilliseconds());
    }

    [Fact]
    public void ConvertsFromEpochMilliseconds()
    {
        var dateTime = 1577934245000L.FromEpochTimeMilliseconds();

        Assert.Equal(new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc), dateTime);
        Assert.Equal(DateTimeKind.Utc, dateTime.Kind);
    }

    [Fact]
    public void ConvertsThereAndBack()
    {
        var dateTime = new DateTime(2021, 6, 15, 12, 30, 45, 123, DateTimeKind.Utc);

        Assert.Equal(dateTime, dateTime.ToEpochTimeMilliseconds().FromEpochTimeMilliseconds());
    }

    [Fact]
    public void FromSecondsMultipliesByAThousand()
    {
        Assert.Equal(0L, Timestamp.FromSeconds(0));
        Assert.Equal(1000L, Timestamp.FromSeconds(1));
        Assert.Equal(-2000L, Timestamp.FromSeconds(-2));
        Assert.Equal(3_000_000_000L, Timestamp.FromSeconds(3_000_000));
    }

    [Fact]
    public void FromMinutesMultipliesBySixtySeconds()
    {
        Assert.Equal(0L, Timestamp.FromMinutes(0));
        Assert.Equal(60000L, Timestamp.FromMinutes(1));
        Assert.Equal(120000L, Timestamp.FromMinutes(2));
        Assert.Equal(2_400_000_000L, Timestamp.FromMinutes(40_000));
        Assert.Equal(128_849_018_820_000L, Timestamp.FromMinutes(int.MaxValue));
    }

    [Fact]
    public void NowIsEpochMilliseconds()
    {
        Assert.InRange(Timestamp.Now(), 1577836800000L, 4102444800000L);
    }
}
