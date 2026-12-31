using System.Globalization;
using Microsoft.Extensions.Configuration;
using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Xunit;
using ConfigurationBuilder = Microsoft.Extensions.Configuration.ConfigurationBuilder;
using SdkConfigurationBuilder = Oddin.OddsFeedSdk.Configuration.Abstractions.IConfigurationBuilder;

namespace Oddin.OddsFeedSdk.Tests.Configuration;

public class FeedConfigurationBuilderExtensionsTest
{
    [Fact]
    public void SetOptionsCallsAddUp()
    {
        var built = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetOptions(o => o with { AmqpPrefetch = 300 })
            .SetOptions(o => o with { MaxMessageSize = o.AmqpPrefetch + 1 })
            .Build();
        var options = ((IFeedOptionsConfiguration)built).Options;
        Assert.Equal(300, options.AmqpPrefetch);
        Assert.Equal(301, options.MaxMessageSize);
    }

    [Fact]
    public void SetOptionsNullFunctionOrNullResultLeavesTheBuilderUnchanged()
    {
        var builder = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectProduction()
            .SetOptions(o => o with { AmqpPrefetch = 300 });
        Assert.Throws<ArgumentNullException>(() => builder.SetOptions(null!));
        Assert.Throws<ArgumentException>(() => builder.SetOptions(_ => null!));
        var built = builder.Build();
        Assert.Equal(300, ((IFeedOptionsConfiguration)built).Options.AmqpPrefetch);
        Assert.Equal(200, new FeedOptions().AmqpPrefetch);
    }

    [Fact]
    public void SetOptionsWorksOnTheReplayBuilder()
    {
        var built = Feed.GetConfigurationBuilder()
            .SetAccessToken("token")
            .SelectReplay()
            .SetOptions(o => o with { AmqpPrefetch = 300 })
            .Build();
        Assert.Equal(300, ((IFeedOptionsConfiguration)built).Options.AmqpPrefetch);
    }

    [Fact]
    public void ABuilderWithoutTheInterfaceGivesNotSupportedExceptionNamingIt()
    {
        var builder = new FakeBuilder();
        var setOptions = Assert.Throws<NotSupportedException>(() =>
            builder.SetOptions(o => o with { AmqpPrefetch = 300 }));
        Assert.Contains("IFeedOptionsBuilder", setOptions.Message);
        var configuration = new ConfigurationBuilder().Build();
        var load = Assert.Throws<NotSupportedException>(() => builder.LoadFromConfiguration(configuration));
        Assert.Contains("IFeedOptionsBuilder", load.Message);
    }

    [Fact]
    public void SetAccessTokenFromConfigurationCallsThePublicSetAccessToken()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Oddin:AccessToken"] = "token" })
            .Build();
        var setter = new FakeTokenSetter();
        var environment = setter.SetAccessTokenFromConfiguration(configuration);
        Assert.Equal("token", setter.Token);
        Assert.NotNull(environment);
    }

    private sealed class FakeBuilder : IConfigurationBuilderBase<FakeBuilder>
    {
        public FakeBuilder LoadFromConfigFile() => this;

        public FakeBuilder SetDefaultLocale(CultureInfo culture) => this;

        public FakeBuilder SetExceptionHandlingStrategy(ExceptionHandlingStrategy strategy) => this;

        public FakeBuilder SetNodeId(int nodeId) => this;

        public FakeBuilder SetHttpClientTimeout(int httpClientTimeout) => this;

        public FakeBuilder SetInitialSnapshotTimeInMinutes(int initialSnapshotTimeInMinutes) => this;

        public IFeedConfiguration Build() => new TestFeedConfiguration();
    }

    private sealed class FakeTokenSetter : ITokenSetter
    {
        internal string? Token { get; private set; }

        public IEnvironmentSelector SetAccessToken(string accessToken)
        {
            Token = accessToken;
            return new FakeEnvironmentSelector();
        }

        public IEnvironmentSelector SetAccessTokenFromConfigFile() => new FakeEnvironmentSelector();
    }

    private sealed class FakeEnvironmentSelector : IEnvironmentSelector
    {
        public SdkConfigurationBuilder SelectIntegration(string region = Region.DEFAULT) => throw new NotSupportedException();

        public SdkConfigurationBuilder SelectProduction(string region = Region.DEFAULT) => throw new NotSupportedException();

        public SdkConfigurationBuilder SelectTest(string region = Region.DEFAULT) => throw new NotSupportedException();

        public IReplayConfigurationBuilder SelectReplay() => throw new NotSupportedException();

        public SdkConfigurationBuilder SelectEnvironment(string host, string apiHost, int port = SdkDefaults.DefaultPort) =>
            throw new NotSupportedException();
    }
}
