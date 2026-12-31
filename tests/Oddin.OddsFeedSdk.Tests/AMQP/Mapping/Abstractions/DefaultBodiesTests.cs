using System.Globalization;
using Oddin.OddsFeedSdk.AMQP.Mapping.Abstractions;
using Oddin.OddsFeedSdk.API.Entities.Abstractions;
using Oddin.OddsFeedSdk.Common;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.AMQP.Mapping.Abstractions;

public class DefaultBodiesTests
{
    [Fact]
    public void NextBetstopDateIsNullForNullAndForAValue()
    {
        Assert.Null(((IMarketMetadata)new Metadata(null)).NextBetstopDate);

        var metadata = new Metadata(1234567890L);
        Assert.Equal(1234567890L, metadata.NextBetstop);
        Assert.Null(((IMarketMetadata)metadata).NextBetstopDate);
    }

    [Fact]
    public void AdditionalProbabilitiesIsNull()
    {
        Assert.Null(((IOutcomeProbabilities)new OutcomeProbabilities()).AdditionalProbabilities);
    }

    [Fact]
    public void ShortNameIsNull()
    {
        Assert.Null(((ICompetitor)new Competitor()).ShortName);
    }

    private sealed class Metadata : IMarketMetadata
    {
        public Metadata(long? nextBetstop) => NextBetstop = nextBetstop;

        public long? NextBetstop { get; }
    }

    private sealed class OutcomeProbabilities : IOutcomeProbabilities
    {
        public string Id => "id";

        public long RefId => 0;

        public bool? Active => null;

        public double? Probabilities => null;

        public string? GetName(CultureInfo culture) => null;
    }

#pragma warning disable CS0618 // The test implements the obsolete members of 1.1.39.
    private sealed class Competitor : ICompetitor
    {
        public URN Id => new("od:competitor:1");

        public URN? RefId => null;

        public IReadOnlyDictionary<CultureInfo, string> Names => new Dictionary<CultureInfo, string>();

        public IReadOnlyDictionary<CultureInfo, string> Countries => new Dictionary<CultureInfo, string>();

        public IReadOnlyDictionary<CultureInfo, string> Abbreviations => new Dictionary<CultureInfo, string>();

        public bool? IsVirtual => null;

        public string? CountryCode => null;

        public string? Underage => null;

        public string? IconPath => null;

        public string? GetName(CultureInfo culture) => null;

        public string? GetCountry(CultureInfo culture) => null;

        public string? GetAbbreviation(CultureInfo culture) => null;

        public Task<ISport?> GetSportAsync() => Task.FromResult<ISport?>(null);

        public IEnumerable<ISport>? GetSports() => null;

        public IEnumerable<IPlayer> GetPlayers() => [];
    }
#pragma warning restore CS0618
}
