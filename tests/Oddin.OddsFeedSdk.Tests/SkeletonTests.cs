using System.Globalization;
using System.Reflection;
using System.Runtime.Versioning;
using System.Text.Json;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests;

public class SkeletonTests
{
    [Fact]
    public void SdkAssemblyTargetsNet10()
    {
        var assembly = Assembly.Load("Oddin.OddsFeedSdk");
        var attribute = assembly.GetCustomAttribute<TargetFrameworkAttribute>();

        Assert.NotNull(attribute);
        Assert.Equal(".NETCoreApp,Version=v10.0", attribute.FrameworkName);
    }

    [Fact]
    public void RuntimeVersionMatchesExpected()
    {
        var expected = Environment.GetEnvironmentVariable("EXPECTED_RUNTIME_MAJOR");
        if (string.IsNullOrEmpty(expected))
        {
            Assert.True(Environment.Version.Major >= 10);
        }
        else
        {
            Assert.Equal(expected, Environment.Version.Major.ToString(CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public void JavaReferenceIsPinned()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "java-reference.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;

        Assert.Equal("https://github.com/oddin-gg/javasdk", root.GetProperty("repository").GetString());
        var commit = root.GetProperty("commit").GetString();
        Assert.NotNull(commit);
        Assert.Matches("^[0-9a-f]{40}$", commit);
        Assert.True(root.TryGetProperty("release", out _));
    }
}
