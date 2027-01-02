using System.Diagnostics;
using Oddin.OddsFeedSdk.Internal.Cache;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using Oddin.OddsFeedSdk.Tests.Internal.Cache;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Clock;

/// <summary>
/// What measures a duration between two local events in the caches, the live state, the loaders and
/// the catalogs reads the feed's clock, monotonic side, and no other: not the system's wall clock, not
/// a stopwatch of its own. Read from the compiled types, every member they refer to, so a cache that
/// reaches for a clock of its own - whose age a test, or a step of the wall clock, would then not move
/// with the feed's - fails the build.
/// </summary>
public class CacheClockDependencyTest
{
    private const string Internal = "Oddin.OddsFeedSdk.Internal.";

    /// <summary>The namespaces whose every class is checked, and the one class of another that keeps a cache.</summary>
    private static readonly string[] CheckedNamespaces =
    [
        Internal + "Cache",
        Internal + "Loader",
        Internal + "Entity",
        Internal + "Catalog",
    ];

    private static readonly Type[] CheckedClasses = [typeof(FixtureChanges)];

    private const string FeedClockType = Internal + "Clock.FeedClock";
    private const string CatalogFetch = Internal + "Catalog.Catalog`2+<FetchAsync>";
    private const string LoaderType = Internal + "Loader.Loader";
    private const string SideLoadsType = Internal + "Loader.SideLoads";

    /// <summary>Types whose every getter, method and constructor reads a clock of its own.</summary>
    private static readonly string[] ClockTypes =
    [
        "System.DateTime",
        "System.DateTimeOffset",
        "System.Diagnostics.Stopwatch",
        "System.Threading.PeriodicTimer",
        "System.Threading.Timer",
    ];

    /// <summary>Members of DateTime that convert a value's kind, not read a clock.</summary>
    private static readonly (string Type, string Name)[] DateTimeConversions =
    [
        ("System.DateTime", "get_Kind"),
        ("System.DateTime", "SpecifyKind"),
        ("System.DateTime", "ToUniversalTime"),
    ];

    /// <summary>Single members that read a clock of their own, make one, or read the feed clock's wall side.</summary>
    private static readonly (string Type, string Name)[] ClockMembers =
    [
        ("System.Environment", "get_TickCount"),
        ("System.Environment", "get_TickCount64"),
        ("System.Guid", "CreateVersion7"),
        ("Oddin.OddsFeedSdk.Common.Timestamp", "Now"),
        // a clock made by a class that extends it, whose timers are the system's
        ("System.TimeProvider", ".ctor"),
        ("System.TimeProvider", "get_System"),
        ("System.TimeProvider", "GetUtcNow"),
        ("System.TimeProvider", "GetLocalNow"),
        ("System.TimeProvider", "GetTimestamp"),
        ("System.TimeProvider", "GetElapsedTime"),
        (FeedClockType, "Of"),
        (FeedClockType, "Following"),
        (FeedClockType, "Wall"),
        (FeedClockType, "WallMillis"),
        (FeedClockType, "Stamp"),
    ];

    [Fact]
    public void TheCachesReadNoClockButTheFeedClocksMonotonicSide()
    {
        var assembly = typeof(EntityCache<>).Assembly;
        var allTypes = assembly.GetTypes();
        var roots = allTypes
            .Where(type => CheckedNamespaces.Any(ns =>
                type.Namespace == ns || type.Namespace?.StartsWith(ns + ".", StringComparison.Ordinal) == true))
            .Concat(CheckedClasses)
            .ToList();
        var result = CacheDependencyReader.Read(roots);

        Assert.Contains(Internal + "Cache.LiveState`1", result.Checked);
        Assert.Contains(Internal + "Cache.EntityCache`1", result.Checked);
        Assert.Contains(Internal + "Cache.Entry", result.Checked);
        Assert.Contains(Internal + "Loader.Loader`2", result.Checked);
        Assert.Contains(Internal + "Loader.SideLoads", result.Checked);
        Assert.Contains(Internal + "Entity.EnumLookup", result.Checked);
        Assert.Contains(Internal + "Catalog.Catalog`2", result.Checked);
        Assert.Contains(Internal + "Dispatch.FixtureChanges", result.Checked);

        var violations = new List<string>();
        foreach (var member in result.Members)
        {
            if (IsForbidden(member, out var why))
            {
                violations.Add(
                    $"{member.Origin} refers to {member.DeclaringType}::{member.Name}({member.Parameters}): {why}");
            }
        }

        Assert.True(violations.Count == 0, string.Join(" | ", violations.Distinct().Order()));
    }

    [Fact]
    public void TheReaderFindsEachKindOfForbiddenClockRead()
    {
        var samples = new (Type Type, string Expected)[]
        {
            (typeof(OffendingDateTime), "System.DateTime::get_Now"),
            (typeof(OffendingDateTimeOffset), "System.DateTimeOffset::get_UtcNow"),
            (typeof(OffendingStopwatch), "System.Diagnostics.Stopwatch::StartNew"),
            (typeof(OffendingTickCount), "System.Environment::get_TickCount"),
            (typeof(OffendingTickCount64), "System.Environment::get_TickCount64"),
            (typeof(OffendingTimeProviderSystem), "System.TimeProvider::get_System"),
            (typeof(OffendingTimeProviderGetUtcNow), "System.TimeProvider::GetUtcNow"),
            (typeof(OffendingTimeProviderGetLocalNow), "System.TimeProvider::GetLocalNow"),
            (typeof(OffendingTimeProviderGetTimestamp), "System.TimeProvider::GetTimestamp"),
            (typeof(OffendingTimeProviderGetElapsedTime), "System.TimeProvider::GetElapsedTime"),
            (typeof(OffendingTimeProviderOfItsOwn), "System.TimeProvider::.ctor"),
            (typeof(OffendingGuid), "System.Guid::CreateVersion7"),
            (typeof(OffendingTimestampNow), "Oddin.OddsFeedSdk.Common.Timestamp::Now"),
            (typeof(OffendingPeriodicTimer), "System.Threading.PeriodicTimer::.ctor"),
            (typeof(OffendingTimer), "System.Threading.Timer::.ctor"),
            (typeof(OffendingCancellationSourceTimeSpan), "System.Threading.CancellationTokenSource::.ctor"),
            (typeof(OffendingCancellationSourceInt), "System.Threading.CancellationTokenSource::.ctor"),
            (typeof(OffendingCancelAfter), "System.Threading.CancellationTokenSource::CancelAfter"),
            (typeof(OffendingTaskDelay), "System.Threading.Tasks.Task::Delay"),
            (typeof(OffendingWaitAsync), "System.Threading.Tasks.Task::WaitAsync"),
            (typeof(OffendingFeedClockWall), FeedClockType + "::Wall"),
            (typeof(OffendingFeedClockWallMillis), FeedClockType + "::WallMillis"),
            (typeof(OffendingFeedClockStamp), FeedClockType + "::Stamp"),
            (typeof(OffendingFeedClockOf), FeedClockType + "::Of"),
            (typeof(OffendingFeedClockFollowing), FeedClockType + "::Following"),
        };

        foreach (var (type, expected) in samples)
        {
            var result = CacheDependencyReader.Read([type]);
            var found = result.Members
                .Where(member => IsForbidden(member, out _))
                .Select(member => $"{member.DeclaringType}::{member.Name}")
                .ToList();
            Assert.True(
                found.Any(member => member == expected),
                $"{type.Name}: expected {expected}, found {string.Join(" | ", found)}");
        }
    }

    [Fact]
    public void TheReaderAllowsAWaitOnAGivenTimeProviderAndTheMonotonicSide()
    {
        var result = CacheDependencyReader.Read([typeof(AllowedClockUse)]);
        var forbidden = result.Members
            .Where(member => IsForbidden(member, out _))
            .Select(member => $"{member.DeclaringType}::{member.Name}({member.Parameters})")
            .ToList();
        Assert.True(forbidden.Count == 0, string.Join(" | ", forbidden));
    }

    private static bool IsForbidden(CacheDependencyMember member, out string why)
    {
        if (DateTimeConversions.Any(allowed => allowed.Type == member.DeclaringType && allowed.Name == member.Name))
        {
            why = string.Empty;
            return false;
        }

        if (ClockTypes.Contains(member.DeclaringType))
        {
            why = "reads a clock of its own";
            return true;
        }

        foreach (var (type, name) in ClockMembers)
        {
            if (member.DeclaringType != type || member.Name != name)
            {
                continue;
            }

            if (type == FeedClockType && name == "Wall" && IsTimerOwner(member.Origin))
            {
                why = string.Empty;
                return false;
            }

            // when a fetch failed, for the message of a read it refuses; no age is counted from it
            if (type == FeedClockType && name == "WallMillis" && member.Origin.StartsWith(CatalogFetch, StringComparison.Ordinal))
            {
                why = string.Empty;
                return false;
            }

            why = type == FeedClockType
                ? "makes a clock of its own, or reads the feed clock's wall side, which is for what the SDK publishes"
                : "reads a clock of its own";
            return true;
        }

        if (TakesTimeWithoutTimeProvider(member))
        {
            why = "waits on a clock of its own instead of the feed clock or a TimeProvider";
            return true;
        }

        why = string.Empty;
        return false;
    }

    private static bool TakesTimeWithoutTimeProvider(CacheDependencyMember member)
    {
        var takesTime = HasParameter(member, "System.TimeSpan") || HasParameter(member, "System.Int32");
        if (!takesTime || HasParameter(member, "System.TimeProvider"))
        {
            return false;
        }

        return member.DeclaringType switch
        {
            "System.Threading.CancellationTokenSource" => member.Name is ".ctor" or "CancelAfter",
            "System.Threading.Tasks.Task" => member.Name is "Delay" or "WaitAsync",
            "System.Threading.Tasks.Task`1" => member.Name is "WaitAsync",
            _ => false,
        };
    }

    private static bool HasParameter(CacheDependencyMember member, string type) =>
        member.Parameters.Split(',').Contains(type, StringComparer.Ordinal);

    private static bool IsTimerOwner(string origin) =>
        IsTypeOrNested(origin, LoaderType) || IsTypeOrNested(origin, SideLoadsType);

    private static bool IsTypeOrNested(string origin, string type) =>
        origin == type
        || origin.StartsWith(type + "`", StringComparison.Ordinal)
        || origin.StartsWith(type + "+", StringComparison.Ordinal);

#pragma warning disable RS0030 // The samples are exactly the clock reads the test forbids.
    private static class OffendingDateTime
    {
        internal static DateTime Read() => DateTime.Now;
    }

    private static class OffendingDateTimeOffset
    {
        internal static DateTimeOffset Read() => DateTimeOffset.UtcNow;
    }

    private static class OffendingStopwatch
    {
        internal static long Read()
        {
            var watch = Stopwatch.StartNew();
            return watch.ElapsedMilliseconds;
        }
    }

    private static class OffendingTickCount
    {
        internal static int Read() => Environment.TickCount;
    }

    private static class OffendingTickCount64
    {
        internal static long Read() => Environment.TickCount64;
    }

    private static class OffendingTimeProviderSystem
    {
        internal static TimeProvider Read() => TimeProvider.System;
    }

    private static class OffendingTimeProviderGetUtcNow
    {
        internal static DateTimeOffset Read(TimeProvider provider) => provider.GetUtcNow();
    }

    private static class OffendingTimeProviderGetLocalNow
    {
        internal static DateTimeOffset Read(TimeProvider provider) => provider.GetLocalNow();
    }

    private static class OffendingTimeProviderGetTimestamp
    {
        internal static long Read(TimeProvider provider) => provider.GetTimestamp();
    }

    private static class OffendingTimeProviderGetElapsedTime
    {
        internal static TimeSpan Read(TimeProvider provider, long start) => provider.GetElapsedTime(start);
    }

    private static class OffendingTimeProviderOfItsOwn
    {
        internal static Task Read() => Task.Delay(TimeSpan.FromSeconds(1), new OwnClock());

        private sealed class OwnClock : TimeProvider;
    }

    private static class OffendingGuid
    {
        internal static Guid Read() => Guid.CreateVersion7();
    }

    private static class OffendingTimestampNow
    {
        internal static long Read() => Oddin.OddsFeedSdk.Common.Timestamp.Now();
    }

    private static class OffendingPeriodicTimer
    {
        internal static void Read()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        }
    }

    private static class OffendingTimer
    {
        internal static void Read()
        {
            using var timer = new System.Threading.Timer(_ => { });
        }
    }

    private static class OffendingCancellationSourceTimeSpan
    {
        internal static void Read()
        {
            using var source = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        }
    }

    private static class OffendingCancellationSourceInt
    {
        internal static void Read()
        {
            using var source = new CancellationTokenSource(1_000);
        }
    }

    private static class OffendingCancelAfter
    {
        internal static void Read()
        {
            using var source = new CancellationTokenSource();
            source.CancelAfter(TimeSpan.FromSeconds(1));
        }
    }

    private static class OffendingTaskDelay
    {
        internal static Task Read() => Task.Delay(TimeSpan.FromSeconds(1));
    }

    private static class OffendingWaitAsync
    {
        internal static Task Read(Task task) => task.WaitAsync(TimeSpan.FromSeconds(1));
    }

    private static class OffendingFeedClockWall
    {
        internal static TimeProvider Read(FeedClock clock) => clock.Wall();
    }

    private static class OffendingFeedClockWallMillis
    {
        internal static long Read(FeedClock clock) => clock.WallMillis();
    }

    private static class OffendingFeedClockStamp
    {
        internal static long Read(FeedClock clock) => clock.Stamp().GetHashCode();
    }

    private static class OffendingFeedClockOf
    {
        internal static FeedClock Read(TimeProvider provider) => FeedClock.Of(provider);
    }

    private static class OffendingFeedClockFollowing
    {
        internal static FeedClock Read(TimeProvider provider) => FeedClock.Following(provider);
    }

    private static class AllowedClockUse
    {
        internal static Task Delay(TimeProvider provider) => Task.Delay(TimeSpan.FromSeconds(1), provider);

        internal static Task Wait(Task task, TimeProvider provider) =>
            task.WaitAsync(TimeSpan.FromSeconds(1), provider);

        internal static CancellationToken Token(TimeProvider provider)
        {
            using var source = new CancellationTokenSource(TimeSpan.FromSeconds(1), provider);
            return source.Token;
        }

        internal static long Mono(FeedClock clock) => clock.MonoNanos();
    }
#pragma warning restore RS0030
}
