using System.Globalization;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Dispatch;

/// <summary>The eager preload reads the match a routing key names, and asks for it in the feed's locales.</summary>
public class MessagePreloadTest
{
    private static readonly CultureInfo En = CultureInfo.GetCultureInfo("en");
    private static readonly CultureInfo De = CultureInfo.GetCultureInfo("de");
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr");
    private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

    private readonly List<string> _asked = new();

    [Fact]
    public void AMatchsMessageAsksForTheMatchInEachLocale()
    {
        var preload = new MessagePreload(
            (id, locales) => _asked.Add(id + " " + FormatLocales(locales)),
            new[] { En });
        preload.Accept("hi.pre.-.odds_change.1.od:match.198314.-");
        preload.Accept("lo.-.live.bet_settlement.2.od:match.7");
        Assert.Collection(
            _asked,
            first => Assert.Equal("od:match:198314 [en]", first),
            second => Assert.Equal("od:match:7 [en]", second));
    }

    [Fact]
    public void ATournamentsOrASystemMessageAsksForNothing()
    {
        var preload = new MessagePreload((id, locales) => _asked.Add(id.ToString()), new[] { En });
        preload.Accept("hi.pre.-.fixture_change.1.od:tournament.1.-");
        preload.Accept("-.-.-.alive.-.-.-.-");
        preload.Accept("-.-.-.snapshot_complete.-.-.-.7");
        preload.Accept("not a routing key");
        Assert.Empty(_asked);
    }

    [Fact]
    public void AFixtureChangeAsksForNothing()
    {
        var preload = new MessagePreload((id, locales) => _asked.Add(id.ToString()), new[] { En });
        // the session invalidates the match before the callback
        preload.Accept("hi.pre.-.fixture_change.1.od:match.198314.-");
        preload.Accept("hi.pre");
        Assert.Empty(_asked);
        preload.Accept("hi.pre.-.bet_stop.1.od:match.198314.-");
        Assert.Equal("od:match:198314", Assert.Single(_asked));
    }

    /// <summary>The caches keep each locale apart: a callback reading en finds it warm only if en was loaded.</summary>
    [Fact]
    public void APreloadLocaleOfTheDefaultLocalesLanguageIsLoadedToo()
    {
        MessagePreload preload = MessagePreload.Of((id, locales) => { }, Us, new[] { En, Fr, Us });
        Assert.Equal(new[] { Us, En, Fr }, preload.Locales); // each locale once, the default first
    }

    /// <summary>A tournament's message, other than a fixture change, gets past that check to the type's.</summary>
    [Fact]
    public void ATournamentsOddsChangeOrSettlementAsksForNothing()
    {
        var preload = new MessagePreload((id, locales) => _asked.Add(id.ToString()), new[] { En });
        preload.Accept("hi.pre.-.odds_change.1.od:tournament.1.-");
        preload.Accept("lo.-.live.bet_settlement.2.od:tournament.5");
        preload.Accept("hi.-.live.bet_stop.2.od:tournament.5.-");
        Assert.Empty(_asked);
    }

    [Fact]
    public void TheLocalesAreTheDefaultFirstThenThePreloadLocalesEachOnce()
    {
        Assert.Equal(
            new[] { De, En, Fr },
            MessagePreload.Of((id, locales) => { }, De, new[] { En, De, Fr }).Locales);
        Assert.Equal(
            new[] { En },
            MessagePreload.Of((id, locales) => { }, En, Array.Empty<CultureInfo>()).Locales);
    }

    private static string FormatLocales(IReadOnlyList<CultureInfo> locales) =>
        "[" + string.Join(", ", locales.Select(locale => locale.Name)) + "]";
}
