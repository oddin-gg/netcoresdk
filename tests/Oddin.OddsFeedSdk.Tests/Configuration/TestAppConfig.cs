using System.Configuration;
using Oddin.OddsFeedSdk.Configuration;

namespace Oddin.OddsFeedSdk.Tests.Configuration;

/// <summary>A mapped exe configuration file of the test's own, read through the internal provider interface.</summary>
internal sealed class TempAppConfig : IDisposable
{
    private readonly string _directory;

    internal TempAppConfig(string attributes = "AccessToken=\"token\"", bool includeSection = true)
    {
        _directory = Path.Combine(Path.GetTempPath(), "oddin-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "test.exe.config");
        var sectionDeclaration = includeSection
            ? "  <configSections>\n" +
              "    <section name=\"Oddin\" type=\"Oddin.OddsFeedSdk.Configuration.AppConfigurationSection, Oddin.OddsFeedSdk\"/>\n" +
              "  </configSections>\n"
            : "";
        var section = includeSection ? $"  <Oddin {attributes} />\n" : "";
        Content =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
            "<configuration>\n" +
            sectionDeclaration +
            section +
            "</configuration>\n";
        File.WriteAllText(path, Content);
        Provider = new FileProvider(path);
    }

    internal string Content { get; }

    internal IAppConfigurationSectionProvider Provider { get; }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class FileProvider : IAppConfigurationSectionProvider
    {
        private readonly string _path;

        internal FileProvider(string path) => _path = path;

        public AppConfigurationSection Get()
        {
            var map = new ExeConfigurationFileMap { ExeConfigFilename = _path };
            var configuration = ConfigurationManager.OpenMappedExeConfiguration(map, ConfigurationUserLevel.None);
            var section = configuration.GetSection("Oddin") as AppConfigurationSection;
            if (section is null)
                throw new InvalidOperationException("Unable to load section Oddin from configuration");
            return section;
        }
    }
}
