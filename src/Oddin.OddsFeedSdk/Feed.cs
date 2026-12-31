using System.Globalization;
using Oddin.OddsFeedSdk.Configuration;
using Oddin.OddsFeedSdk.Configuration.Abstractions;

namespace Oddin.OddsFeedSdk;

/// <summary>The feed's entry point.</summary>
public class Feed
{
    private protected Feed()
    {
    }

    /// <summary>The builder of a feed's configuration.</summary>
    public static ITokenSetter GetConfigurationBuilder() => new TokenSetter(new AppConfigurationSectionProvider());

    /// <summary>The languages the feed's messages are available in.</summary>
    public static IEnumerable<CultureInfo> AvailableLanguages()
    {
        var codes = new[] { "en", "br", "de", "es", "fi", "fr", "pl", "pt", "ru", "th", "vi", "zh" };
        return codes.Select(CultureInfo.GetCultureInfo);
    }
}
