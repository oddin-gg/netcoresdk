using System.Text;

namespace Oddin.OddsFeedSdk.TestFakes;

/// <summary>The vendored fixtures, embedded in this library under their path below the fixtures directory.</summary>
public static class Fixtures
{
    private static readonly Dictionary<string, string> Resources = Load();

    public static string Read(string name)
    {
        if (!Resources.TryGetValue(name, out var value))
            throw new ArgumentException($"no fixture {name}", nameof(name));
        return value;
    }

    private static Dictionary<string, string> Load()
    {
        var assembly = typeof(Fixtures).Assembly;
        var resources = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var resource in assembly.GetManifestResourceNames())
        {
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            resources[resource.Replace('\\', '/')] = reader.ReadToEnd();
        }
        return resources;
    }
}
