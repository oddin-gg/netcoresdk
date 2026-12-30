using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.Internal.Producers;
using Xunit;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;
using RecoveryType = Oddin.OddsFeedSdk.Internal.Producers.Recovery;

namespace Oddin.OddsFeedSdk.Tests.Internal.Producers;

public class ProducersTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ReadsTheListInItsOrder()
    {
        var producers = new ProducersType(new[]
        {
            Description(1, "pre", "prematch", true),
            Description(2, "live", "live", true)
        }, new FixedTimeProvider(Now));

        var all = producers.GetAvailableProducers();
        Assert.Equal(new List<long> { 1, 2 }, all.Keys);
        Assert.Equal("pre", all[1].GetName());
        Assert.Equal("live", all[2].GetName());
        Assert.Equal(new List<long> { 1, 2 }, producers.GetActiveProducers().Keys);
        Assert.Equal(new List<long> { 1 }, producers.GetActiveProducersInScope(ProducerScope.Prematch).Keys);
        Assert.Equal(new List<long> { 2 }, producers.GetActiveProducersInScope(ProducerScope.Live).Keys);
        Assert.True(producers.IsKnown(1));
        Assert.False(producers.IsKnown(3));
        Assert.Null(producers.GetProducer(3));
        Assert.NotNull(producers.GetProducer(1));
    }

    [Fact]
    public void InactiveProducersAreOnlyInTheAvailableList()
    {
        var producers = new ProducersType(new[]
        {
            Description(1, "pre", "prematch", false),
            Description(2, "live", "live", true)
        }, new FixedTimeProvider(Now));

        Assert.Equal(new List<long> { 1, 2 }, producers.GetAvailableProducers().Keys);
        Assert.Equal(new List<long> { 2 }, producers.GetActiveProducers().Keys);
        Assert.Empty(producers.GetActiveProducersInScope(ProducerScope.Prematch));
        Assert.Equal(new List<long> { 2 }, producers.GetActiveProducersInScope(ProducerScope.Live).Keys);
    }

    [Fact]
    public void AProducerInBothScopesIsInEither()
    {
        var producers = new ProducersType(new[]
        {
            Description(1, "both", "prematch|live", true)
        }, new FixedTimeProvider(Now));

        Assert.Equal(new List<long> { 1 }, producers.GetActiveProducersInScope(ProducerScope.Prematch).Keys);
        Assert.Equal(new List<long> { 1 }, producers.GetActiveProducersInScope(ProducerScope.Live).Keys);
    }

    [Theory]
    [InlineData("prematch", new[] { ProducerScope.Prematch })]
    [InlineData("live", new[] { ProducerScope.Live })]
    [InlineData(" PREMATCH | live ", new[] { ProducerScope.Prematch, ProducerScope.Live })]
    [InlineData("other|prematch", new[] { ProducerScope.Prematch })]
    [InlineData("", new ProducerScope[0])]
    [InlineData(null, new ProducerScope[0])]
    public void ParsesScopes(string? listed, ProducerScope[] expected)
    {
        Assert.Equal(expected.OrderBy(scope => scope), ProducersType.Scopes(listed).OrderBy(scope => scope));
    }

    [Theory]
    [InlineData("name")]
    [InlineData("description")]
    [InlineData("api_url")]
    [InlineData("scope")]
    public void RejectsAMissingRequiredAttribute(string attribute)
    {
        var producer = attribute switch
        {
            "name" => new ProducerDescription(1, null!, "pre feed", "https://api.example.invalid/v1/pre", true, "prematch", 0),
            "description" => new ProducerDescription(1, "pre", null!, "https://api.example.invalid/v1/pre", true, "prematch", 0),
            "api_url" => new ProducerDescription(1, "pre", "pre feed", null!, true, "prematch", 0),
            _ => new ProducerDescription(1, "pre", "pre feed", "https://api.example.invalid/v1/pre", true, null!, 0)
        };

        var thrown = Assert.Throws<InvalidOperationException>(() => new ProducersType(new[] { producer }, new FixedTimeProvider(Now)));
        Assert.Contains($"producer 1 without {attribute}", thrown.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADuplicateIdKeepsTheLastDescription()
    {
        var producers = new ProducersType(new[]
        {
            Description(1, "first", "prematch", true),
            Description(1, "second", "live", true)
        }, new FixedTimeProvider(Now));

        var all = producers.GetAvailableProducers();
        Assert.Single(all);
        Assert.Equal("second", all[1].GetName());
    }

    [Fact]
    public void ListenStoresTheListener()
    {
        var producers = new ProducersType(new[] { Description(1, "pre", "prematch", true) }, new FixedTimeProvider(Now));
        ProducersType.StateListener listener = (_, _) => () => { };

        producers.Listen(listener);

        Assert.Same(listener, producers._stateListener);
    }

    [Fact]
    public void ProducerViewReadsTheInitialState()
    {
        var producers = new ProducersType(new[]
        {
            new ProducerDescription(1, "pre", "pre feed", "https://api.example.invalid/v1/pre", true, "prematch", 60)
        }, new FixedTimeProvider(Now));

        var view = producers.GetProducer(1)!;
        Assert.Equal(1, view.GetId());
        Assert.Equal("pre", view.GetName());
        Assert.Equal("pre feed", view.GetDescription());
        Assert.Equal("https://api.example.invalid/v1/pre", view.GetApiUrl());
        Assert.True(view.IsAvailable());
        Assert.True(view.IsEnabled());
        Assert.True(view.IsFlaggedDown());
        Assert.Equal(0, view.GetLastMessageTimestamp());
        Assert.Equal(0, view.GetLastProcessedMessageGenTimestamp());
        Assert.Equal(Now.ToUnixTimeMilliseconds(), view.GetProcessingQueDelay());
        Assert.Null(view.GetTimestampForRecovery());
        Assert.Equal(60, view.GetStatefulRecoveryWindowInMinutes());
        Assert.Null(view.GetRecoveryInfo());
        Assert.Equal(ProducerScope.Prematch, Assert.Single(view.GetProducerScopes()));
        Assert.Equal("1-pre", view.ToString());
    }

    [Fact]
    public void MembersNotWrittenYetThrowNotImplemented()
    {
        var producers = new ProducersType(new[] { Description(1, "pre", "prematch", true) }, new FixedTimeProvider(Now));

        Assert.Throws<NotImplementedException>(() => producers.GetProducerStatus(1));
        Assert.Throws<NotImplementedException>(() => producers.StatusTold(1, true, false, Oddin.OddsFeedSdk.Managers.Recovery.ProducerStatusReason.DownOther, 0));
        Assert.Throws<NotImplementedException>(() => producers.SetProducerState(1, false));
        Assert.Throws<NotImplementedException>(() => producers.EnableEpoch(1));
        Assert.Throws<NotImplementedException>(() => producers.StateChanges());
        Assert.Throws<NotImplementedException>(() => producers.EnableEpochAt(1, 0));
        Assert.Throws<NotImplementedException>(() => producers.MayHaveBeenEnabledAt(1, 0));
        Assert.Throws<NotImplementedException>(() => producers.EnabledIn(1, 0));
        Assert.Throws<NotImplementedException>(() => producers.EnabledStillIn(1, 0));
        Assert.Throws<NotImplementedException>(() => producers.ArrivedAfterUnheardChange(1, 0, 0));
        Assert.Throws<NotImplementedException>(() => producers.SetProducerRecoveryFromTimestamp(1, 0));
        Assert.Throws<NotImplementedException>(() => producers.Opened());
        Assert.Throws<NotImplementedException>(() => producers.RecoveryFrom(1));
        Assert.Throws<NotImplementedException>(() => producers.FullSnapshotAtStart(1));
        Assert.Throws<NotImplementedException>(() => producers.ClearFullSnapshotAtStart(1));
        Assert.Throws<NotImplementedException>(() => producers.IsProducerEnabled(1));
        Assert.Throws<NotImplementedException>(() => producers.IsProducerDown(1));
        Assert.Throws<NotImplementedException>(() => producers.SetDown(1, true));
        Assert.Throws<NotImplementedException>(() => producers.SetLastMessageTimestamp(1, 1));
        Assert.Throws<NotImplementedException>(() => producers.SetLastProcessedMessageGenTimestamp(1, 1));
        Assert.Throws<NotImplementedException>(() => producers.SetResumePoint(1, 1));
        Assert.Throws<NotImplementedException>(() => producers.SetRecoveryInfo(1, new RecoveryType(0, 0, 0, null, true)));
    }

    private static ProducerDescription Description(long id, string name, string scopes, bool active)
        => new(id, name, name + " feed", "https://api.example.invalid/v1/" + name, active, scopes, 0);

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _now;

        internal FixedTimeProvider(DateTimeOffset now) => _now = now;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
