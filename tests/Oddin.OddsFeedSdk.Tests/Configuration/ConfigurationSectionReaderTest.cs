using System.Globalization;
using Microsoft.Extensions.Configuration;
using Oddin.OddsFeedSdk.Configuration;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Xunit;
using ConfigurationBuilder = Microsoft.Extensions.Configuration.ConfigurationBuilder;

namespace Oddin.OddsFeedSdk.Tests.Configuration;

public class ConfigurationSectionReaderTest
{
    [Fact]
    public void DefaultLocaleIsTrimmedAndBlankCountsAsEnglish()
    {
        Assert.Equal(CultureInfo.GetCultureInfo("de"), Read(("Oddin:DefaultLocale", " de ")).DefaultLocale);
        Assert.Equal(CultureInfo.GetCultureInfo("en"), Read(("Oddin:DefaultLocale", "   ")).DefaultLocale);
    }

    [Fact]
    public void ExceptionHandlingStrategyIsTrimmedAndBlankCountsAsThrow()
    {
        Assert.Equal(ExceptionHandlingStrategy.CATCH,
            Read(("Oddin:ExceptionHandlingStrategy", " catch ")).ExceptionHandlingStrategy);
        Assert.Equal(ExceptionHandlingStrategy.THROW,
            Read(("Oddin:ExceptionHandlingStrategy", "   ")).ExceptionHandlingStrategy);
    }

    [Fact]
    public void DefaultLocaleMustBeAPredefinedLanguageTag()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => Read(("Oddin:DefaultLocale", "xx-XX")));
        Assert.Contains("DefaultLocale", exception.Message);
        Assert.Contains("xx-XX", exception.Message);
    }

    private static LoadedConfiguration Read((string Key, string? Value) entry)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [entry.Key] = entry.Value })
            .Build();
        return ConfigurationSectionReader.Read(configuration.GetSection("Oddin"), "Oddin");
    }
}
