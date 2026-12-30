using Oddin.OddsFeedSdk.TestFakes;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Fakes;

public class FakeFeedStampTest
{
    private const long Now = 1_800_000_000_000L;
    private const string Alive = "<alive product=\"1\" timestamp=\"5\" subscribed=\"1\"/>";

    [Fact]
    public void WithoutSkewAMessageIsStampedWithNow()
    {
        Assert.Contains("timestamp=\"" + Now + "\"", FeedMessages.Stamped(Alive, Now, TimeSpan.Zero));
    }

    [Fact]
    public void AProducerAheadStampsAfterNow()
    {
        Assert.Contains(
            "timestamp=\"" + (Now + 30_000) + "\"",
            FeedMessages.Stamped(Alive, Now, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void AProducerBehindStampsBeforeNow()
    {
        Assert.Contains(
            "timestamp=\"" + (Now - 600_000) + "\"",
            FeedMessages.Stamped(Alive, Now, TimeSpan.FromMinutes(-10)));
    }

    [Fact]
    public void OnlyTheRootTimestampMoves()
    {
        var message = "<odds_change product=\"2\" event_id=\"od:match:1\" timestamp=\"5\">"
            + "<odds timestamp=\"6\"/></odds_change>";
        Assert.Equal(
            "<odds_change product=\"2\" event_id=\"od:match:1\" timestamp=\"" + (Now - 30_000)
                + "\"><odds timestamp=\"6\"/></odds_change>",
            FeedMessages.Stamped(message, Now, TimeSpan.FromSeconds(-30)));
    }

    [Fact]
    public void ATimestampOfAChildAloneIsLeftAlone()
    {
        var message = "<odds_change product=\"2\" event_id=\"od:match:1\"><odds timestamp=\"6\"/></odds_change>";
        Assert.Equal(message, FeedMessages.Stamped(message, Now, TimeSpan.Zero));
    }

    [Fact]
    public void TheRootIsFoundBehindADeclarationAndAComment()
    {
        const string head = "<?xml version=\"1.0\"?>\n<!-- <a timestamp=\"1\"> -->\n";
        Assert.Equal(
            head + "<alive timestamp = '" + Now + "'/>",
            FeedMessages.Stamped(head + "<alive timestamp = '5'/>", Now, TimeSpan.Zero));
    }

    [Fact]
    public void AMessageWithoutATimestampIsLeftAlone()
    {
        var message = "<bet_stop product=\"1\" event_id=\"od:match:7\"/>";
        Assert.Equal(message, FeedMessages.Stamped(message, Now, TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void ACommentBeforeTheRootDoesNotSwallowTheRoot()
    {
        const string message = "<!--a--><alive><!--b--><x timestamp=\"6\"/></alive>";
        Assert.Equal(message, FeedMessages.Stamped(message, Now, TimeSpan.Zero));
    }

    [Fact]
    public void AProcessingInstructionBeforeTheRootDoesNotSwallowTheRoot()
    {
        const string message = "<?a?><alive><?b?><x timestamp=\"6\"/></alive>";
        Assert.Equal(message, FeedMessages.Stamped(message, Now, TimeSpan.Zero));
    }
}
