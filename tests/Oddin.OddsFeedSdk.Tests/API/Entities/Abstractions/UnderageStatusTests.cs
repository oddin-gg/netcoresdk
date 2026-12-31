using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.API.Entities.Abstractions;

public class UnderageStatusTests
{
    public static IEnumerable<object[]> Members()
    {
        yield return [typeof(UnderageStatus), "Unknown", -1];
        yield return [typeof(UnderageStatus), "No", 0];
        yield return [typeof(UnderageStatus), "Yes", 1];
    }

    [Theory]
    [MemberData(nameof(Members))]
    public void EachMemberHasItsNumberOfOneOneThirtyNine(Type enumType, string name, int value)
    {
        var member = Enum.Parse(enumType, name);

        Assert.Equal(value, Convert.ToInt32(member, CultureInfo.InvariantCulture));
    }
}
