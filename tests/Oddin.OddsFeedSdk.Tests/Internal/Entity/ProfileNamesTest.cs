using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Exceptions;
using Oddin.OddsFeedSdk.Internal.Entity;
using Oddin.OddsFeedSdk.TestFakes;
using Xunit;
using static Oddin.OddsFeedSdk.Tests.Internal.Entity.EntityTestData;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

/// <summary>The names of players and competitors read from the profile caches.</summary>
public class ProfileNamesTest
{
    [Fact]
    public async Task APlayersNameIsReadInItsCulture()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(PlayerEn, 200, Fixtures.Read("rest/player/player_profile.xml"));
        world.Api.Respond(
            PlayerDe,
            200,
            Fixtures.Read("rest/player/player_profile.xml")
                .Replace("name=\"Player One\"", "name=\"Spieler Eins\"", StringComparison.Ordinal));
        var names = new ProfileNames(world.Profiles);
        var token = TestContext.Current.CancellationToken;

        Assert.Equal("Player One", await names.PlayerAsync(Player, En, token));
        Assert.Equal("Spieler Eins", await names.PlayerAsync(Player, De, token));
        Assert.Single(world.Requests("GET", PlayerEn));
        Assert.Single(world.Requests("GET", PlayerDe));
    }

    [Fact]
    public async Task APlayersNameIsNullWhenTheProfileHasNone()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(
            PlayerEn,
            200,
            "<player_profile generated_at=\"2026-08-26T12:00:00\">"
            + "<player id=\"od:player:9001\" sport=\"od:sport:1\"/></player_profile>");
        var names = new ProfileNames(world.Profiles);

        Assert.Null(await names.PlayerAsync(Player, En, TestContext.Current.CancellationToken));
        Assert.Single(world.Requests("GET", PlayerEn));
    }

    [Fact]
    public async Task ACompetitorsNameIsReadInItsCulture()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(ProfileEn, 200, Profile);
        world.Api.Respond(ProfileDe, 200, German(Profile));
        var names = new ProfileNames(world.Profiles);
        var token = TestContext.Current.CancellationToken;

        Assert.Equal("Team Alpha", await names.CompetitorAsync(Competitor, En, token));
        Assert.Equal("Mannschaft Alpha", await names.CompetitorAsync(Competitor, De, token));
        Assert.Single(world.Requests("GET", ProfileEn));
        Assert.Single(world.Requests("GET", ProfileDe));
    }

    [Fact]
    public async Task ACompetitorsNameIsNullWhenTheProfileHasNone()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(
            ProfileEn,
            200,
            "<competitor_profile><competitor id=\"od:competitor:47214\" abbreviation=\"TA\""
            + " underage=\"-1\"/></competitor_profile>");
        var names = new ProfileNames(world.Profiles);

        Assert.Null(await names.CompetitorAsync(Competitor, En, TestContext.Current.CancellationToken));
        Assert.Single(world.Requests("GET", ProfileEn));
    }

    [Fact]
    public async Task AnApiFailureIsThrownAsItIsForBoth()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(PlayerEn, 404, Fixtures.Read("rest/error/not_found.xml"));
        world.Api.Respond(ProfileEn, 404, Fixtures.Read("rest/error/not_found.xml"));
        var names = new ProfileNames(world.Profiles);
        var token = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<CommunicationException>(() => names.PlayerAsync(Player, En, token).AsTask());
        await Assert.ThrowsAsync<CommunicationException>(() => names.CompetitorAsync(Competitor, En, token).AsTask());
    }

    [Fact]
    public async Task AnEntityTheApiDoesNotDescribeIsNotFoundForBoth()
    {
        const string playerUrl = "/v1/sports/en/players/od:player:1/profile";
        const string competitorUrl = "/v1/sports/en/competitors/od:competitor:1/profile";
        var player = new URN("od:player:1");
        var competitor = new URN("od:competitor:1");
        var token = TestContext.Current.CancellationToken;
        await using (var world = await EntityWorld.StartAsync())
        {
            // a clear while each of the two tries loads leaves the player undescribed in the cache
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string profile = Fixtures.Read("rest/player/player_profile.xml");
            world.Api.Respond(
                playerUrl,
                new Reply(200, profile).After(first.Task),
                new Reply(200, profile).After(second.Task));
            var names = new ProfileNames(world.Profiles);
            var reading = names.PlayerAsync(player, En, token).AsTask();
            await world.Api.AwaitRequestAsync("GET", playerUrl).OrHang("the first player profile request");
            world.Profiles.ClearPlayer(player);
            first.TrySetResult();
            await world.Api.AwaitRequestsAsync("GET", playerUrl, 2).OrHang("the second player profile request");
            world.Profiles.ClearPlayer(player);
            second.TrySetResult();

            var playerThrown = await Assert.ThrowsAsync<ItemNotFoundException>(() => reading.OrHang("the player's name"));
            Assert.Equal("player od:player:1", playerThrown.Id);
            Assert.Equal("player od:player:1 not found in en", playerThrown.Message);
            Assert.Null(playerThrown.InnerException);
        }

        await using (var world = await EntityWorld.StartAsync())
        {
            world.Api.Respond(competitorUrl, 200, "<competitor_profile><players/></competitor_profile>");
            var names = new ProfileNames(world.Profiles);
            var competitorThrown = await Assert.ThrowsAsync<ItemNotFoundException>(
                () => names.CompetitorAsync(competitor, En, token).AsTask());
            Assert.Equal("competitor od:competitor:1", competitorThrown.Id);
            Assert.Equal("competitor od:competitor:1 not found in en", competitorThrown.Message);
            Assert.Null(competitorThrown.InnerException);
        }
    }

    [Fact]
    public void ANullProfilesIsRefused()
    {
        Assert.Throws<ArgumentNullException>(() => new ProfileNames(null!));
    }

    [Fact]
    public async Task ANullCultureIsRefusedAtTheCallForBoth()
    {
        await using var world = await EntityWorld.StartAsync();
        var names = new ProfileNames(world.Profiles);
        var token = TestContext.Current.CancellationToken;

        Assert.Throws<ArgumentNullException>(() => Discard(names.PlayerAsync(Player, null!, token)));
        Assert.Throws<ArgumentNullException>(() => Discard(names.CompetitorAsync(Competitor, null!, token)));
        Assert.Empty(world.Requests());
    }

    [Fact]
    public async Task ACancelledCallerLeavesTheSharedLoadRunningForBoth()
    {
        await using var world = await EntityWorld.StartAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Api.Respond(PlayerEn, new Reply(200, Fixtures.Read("rest/player/player_profile.xml")).After(release.Task));
        world.Api.Respond(ProfileEn, new Reply(200, Profile).After(release.Task));
        var names = new ProfileNames(world.Profiles);
        using var playerCancellation = new CancellationTokenSource();
        using var competitorCancellation = new CancellationTokenSource();

        var playerRead = names.PlayerAsync(Player, En, playerCancellation.Token);
        var competitorRead = names.CompetitorAsync(Competitor, En, competitorCancellation.Token);
        await world.Api.AwaitRequestAsync("GET", PlayerEn).OrHang("the player's profile request");
        await world.Api.AwaitRequestAsync("GET", ProfileEn).OrHang("the competitor's profile request");
        await playerCancellation.CancelAsync();
        await competitorCancellation.CancelAsync();
        var playerThrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => playerRead.AsTask().OrHang("the cancelled player read"));
        Assert.Equal(playerCancellation.Token, playerThrown.CancellationToken);
        var competitorThrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => competitorRead.AsTask().OrHang("the cancelled competitor read"));
        Assert.Equal(competitorCancellation.Token, competitorThrown.CancellationToken);
        release.TrySetResult();

        Assert.Equal("Player One", await names.PlayerAsync(Player, En, TestContext.Current.CancellationToken));
        Assert.Equal("Team Alpha", await names.CompetitorAsync(Competitor, En, TestContext.Current.CancellationToken));
        Assert.Single(world.Requests("GET", PlayerEn));
        Assert.Single(world.Requests("GET", ProfileEn));
    }

    [Fact]
    public async Task AWarmReadCompletesSynchronouslyForBoth()
    {
        await using var world = await EntityWorld.StartAsync();
        world.Api.Respond(PlayerEn, 200, Fixtures.Read("rest/player/player_profile.xml"));
        world.Api.Respond(ProfileEn, 200, Profile);
        var names = new ProfileNames(world.Profiles);
        var token = TestContext.Current.CancellationToken;
        Assert.Equal("Player One", await names.PlayerAsync(Player, En, token));
        Assert.Equal("Team Alpha", await names.CompetitorAsync(Competitor, En, token));

        var playerWarm = names.PlayerAsync(Player, En, token);
        Assert.True(playerWarm.IsCompletedSuccessfully);
        Assert.Equal("Player One", await playerWarm);
        var competitorWarm = names.CompetitorAsync(Competitor, En, token);
        Assert.True(competitorWarm.IsCompletedSuccessfully);
        Assert.Equal("Team Alpha", await competitorWarm);
        Assert.Single(world.Requests("GET", PlayerEn));
        Assert.Single(world.Requests("GET", ProfileEn));
    }

    private static void Discard<T>(ValueTask<T> valueTask) => _ = valueTask.IsCompleted;
}
