using System.Globalization;
using Oddin.OddsFeedSdk.Internal.Cache;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Cache;

public class FieldTest
{
    [Fact]
    public void AFieldOfANonNullableValueTypeIsRefused()
    {
        var shared = Assert.Throws<ArgumentException>(() => Field<DateTime>.Shared("start"));
        Assert.Contains("nullable", shared.Message);
        Assert.Contains("Field<DateTime?>", shared.Message);
        Assert.Throws<ArgumentException>(() => Field<int>.Localized("count"));
    }

    [Fact]
    public void ANullableValueTypeFieldAndAReferenceTypeFieldAreAccepted()
    {
        var start = Field<DateTime?>.Shared("start");
        var name = Field<string>.Localized("name");
        Assert.Equal("start", start.Name);
        Assert.False(start.IsLocalized);
        Assert.Equal("name", name.Name);
        Assert.True(name.IsLocalized);
        Assert.Equal("name", name.ToString());
    }

    [Fact]
    public void ALocalizedFieldNeedsALocaleAndASharedFieldIgnoresIt()
    {
        var name = Field<string>.Localized("name");
        var start = Field<DateTime?>.Shared("start");
        var locale = CultureInfo.GetCultureInfo("en");
        Assert.Throws<ArgumentException>(() => name.Slot(null));
        Assert.Equal(new Slot(name, locale), name.Slot(locale));
        Assert.Equal(new Slot(start, null), start.Slot(locale));
        Assert.Equal(new Slot(start, null), start.Slot(null));
    }

    [Fact]
    public void AnEndpointThatAlwaysSendsWhatItIsNotAuthoritativeForIsRefused()
    {
        var name = Field<string>.Localized("name");
        var icon = Field<string>.Shared("icon");
        var error = Assert.Throws<ArgumentException>(() => new Endpoint("odd", [name], [icon]));
        Assert.Contains("always sends icon", error.Message);
    }

    [Fact]
    public void AnEndpointCopiesItsSets()
    {
        var name = Field<string>.Localized("name");
        var authoritative = new List<Field> { name };
        var alwaysSent = new List<Field> { name };
        var endpoint = new Endpoint("profile", authoritative, alwaysSent);
        authoritative.Clear();
        alwaysSent.Clear();
        Assert.Contains(name, endpoint.AuthoritativeFor);
        Assert.Contains(name, endpoint.AlwaysSent);
        Assert.Equal("profile", endpoint.ToString());
    }
}
