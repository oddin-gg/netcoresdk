using System.Xml;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Entity;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

public class ApiValuesTest
{
    [Fact]
    public void AnIdThatIsAUrnIsParsedAndAnythingElseIsNull()
    {
        Assert.Equal(new URN("od:match:198314"), ApiValues.Urn("od:match:198314"));
        Assert.Null(ApiValues.Urn(null));
        Assert.Null(ApiValues.Urn(string.Empty));
        Assert.Null(ApiValues.Urn("not an urn"));
        Assert.Null(ApiValues.Urn("od:match"));
        Assert.Null(ApiValues.Urn("od:match:0"));
        Assert.Null(ApiValues.Urn("od:match:-1"));
    }

    [Fact]
    public void AMissingValueIsNull()
    {
        Assert.Null(ApiValues.Time(default, false));
        Assert.Null(ApiValues.Time(new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc), false));
    }

    [Fact]
    public void ATimeWithoutAZoneIsUtcAsWritten()
    {
        var time = ApiValues.Time(new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Unspecified), true)!.Value;
        Assert.Equal(DateTimeKind.Utc, time.Kind);
        Assert.Equal(new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc), time);
    }

    [Fact]
    public void ATimeInUtcStaysUtc()
    {
        var utc = new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc);
        var time = ApiValues.Time(utc, true)!.Value;
        Assert.Equal(DateTimeKind.Utc, time.Kind);
        Assert.Equal(utc, time);
    }

    [Fact]
    public void ATimeWithAnOffsetIsConvertedToUtc()
    {
        var local = XmlConvert.ToDateTime("2026-08-26T18:00:00+02:00", XmlDateTimeSerializationMode.RoundtripKind);
        Assert.Equal(DateTimeKind.Local, local.Kind);
        var time = ApiValues.Time(local, true)!.Value;
        Assert.Equal(DateTimeKind.Utc, time.Kind);
        Assert.Equal(new DateTime(2026, 8, 26, 16, 0, 0, DateTimeKind.Utc), time);
    }

    [Fact]
    public void TheResultDoesNotDependOnTheMachinesZone()
    {
        // a value without a zone is UTC as written, whatever the machine's offset is; an offset in the
        // text names the same instant wherever the machine is
        var unspecified = new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Unspecified);
        Assert.Equal(
            new DateTime(2026, 8, 26, 18, 0, 0, DateTimeKind.Utc),
            ApiValues.Time(unspecified, true));
        var offset = XmlConvert.ToDateTime("2026-08-26T18:00:00+02:00", XmlDateTimeSerializationMode.RoundtripKind);
        Assert.Equal(
            new DateTime(2026, 8, 26, 16, 0, 0, DateTimeKind.Utc),
            ApiValues.Time(offset, true));
    }
}
