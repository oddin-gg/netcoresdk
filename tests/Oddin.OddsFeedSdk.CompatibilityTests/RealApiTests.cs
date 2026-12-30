using Oddin.OddsFeedSdk.CompatibilityTests.Api;
using Xunit;

namespace Oddin.OddsFeedSdk.CompatibilityTests;

public class RealApiTests
{
    [Fact]
    public void RealFilesHaveNoProblemsAndBaselineHas199Types()
    {
        var baseline = RealApi.Baseline.Value;
        Assert.Equal(199, baseline.Types.Count);
        var result = ApiComparison.Run(baseline, RealApi.Current.Value, RealApi.NotYetThere.Value, RealApi.AcceptedDifferences.Value);
        if (result.Problems.Count > 0)
        {
            var message = string.Join(Environment.NewLine, result.Problems);
            if (result.ExpectedNotYetThere is not null)
            {
                var path = Path.Combine(AppContext.BaseDirectory, "not-yet-there.expected.txt");
                File.WriteAllText(path, result.ExpectedNotYetThere);
                message += Environment.NewLine + "The finished file is at " + path;
            }
            Assert.Fail(message);
        }
    }
}
