using Oddin.OddsFeedSdk.Internal.Cache;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Cache;

/// <summary>
/// The caches depend on nothing that fetches or waits: no loader, no REST client, no broker. Read
/// from the compiled types, every name and signature they refer to - so a cache that called a
/// loader, even through a lambda or a field type, fails the test. The structural form of the rule
/// that caches never call loaders; the deadlock tests are the second net.
/// </summary>
public class CacheDependencyTest
{
    private const string CacheNamespace = "Oddin.OddsFeedSdk.Internal.Cache";

    [Fact]
    public void TheCachesDependOnNoLoaderRestClientOrBroker()
    {
        var cacheTypes = typeof(EntityCache<>).Assembly.GetTypes()
            .Where(type => type.Namespace == CacheNamespace
                || type.Namespace?.StartsWith(CacheNamespace + ".", StringComparison.Ordinal) == true)
            .ToList();
        var result = CacheDependencyReader.Read(cacheTypes);

        Assert.Contains(typeof(EntityCache<>).FullName!, result.Checked);
        Assert.True(result.Violations.Count == 0, string.Join(" | ", result.Violations.Distinct()));
    }

    [Fact]
    public void TheReaderFindsAForbiddenUseInALambda()
    {
        var result = CacheDependencyReader.Read([typeof(OffendingCacheDependency)]);

        Assert.Contains(
            result.Violations,
            violation => violation.Contains("System.Net.Http.HttpClient", StringComparison.Ordinal));
    }

    private sealed class OffendingCacheDependency
    {
        internal static Action Make() => () =>
        {
            using var client = new HttpClient();
        };
    }
}
