using Oddin.OddsFeedSdk.Configuration.Abstractions;
using Oddin.OddsFeedSdk.Managers.Abstractions;
using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Internal.Entity;

// TZ and TimeZoneInfo's cached data are process-wide, and other tests read the local time zone, so the test
// that changes them runs in a collection of its own that does not run in parallel with any other collection.
[CollectionDefinition("MatchDay", DisableParallelization = true)]
public class MatchDayCollectionDefinition
{
}

[Collection("MatchDay")]
public class MatchDayTest
{
    [Fact]
    public async Task AMatchDayIsTheCalendarDayAsWrittenWhateverTheKindOfTheTime()
    {
        string? previousZone = Environment.GetEnvironmentVariable("TZ");
        bool zoned = !OperatingSystem.IsWindows();
        try
        {
            if (zoned)
            {
                Environment.SetEnvironmentVariable("TZ", "Pacific/Kiritimati");
                TimeZoneInfo.ClearCachedData();
                Assert.Equal(
                    TimeSpan.FromHours(14),
                    TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 8, 26, 12, 0, 0, DateTimeKind.Utc)));
            }

            await using var world = await EntityWorld.StartAsync();
            ISportDataProvider provider = world.Provider(ExceptionHandlingStrategy.THROW);
            var times = new[]
            {
                new DateTime(2026, 8, 26, 12, 0, 0, DateTimeKind.Utc),
                new DateTime(2026, 8, 26, 23, 30, 0, DateTimeKind.Utc),
                new DateTime(2026, 8, 26, 0, 30, 0, DateTimeKind.Local),
                new DateTime(2026, 8, 26, 0, 30, 0, DateTimeKind.Unspecified),
                new DateTime(2026, 8, 26, 23, 30, 0, DateTimeKind.Unspecified),
            };
            foreach (DateTime time in times)
            {
                Assert.Equal(2, provider.GetMatchesFor(time)!.Count());
            }

            var requests = world.Requests();
            Assert.Equal(5, requests.Count);
            Assert.All(
                requests,
                request => Assert.Equal("/v1/sports/en/schedules/2026-08-26/schedule", request.Path));
        }
        finally
        {
            if (zoned)
            {
                Environment.SetEnvironmentVariable("TZ", previousZone);
                TimeZoneInfo.ClearCachedData();
            }
        }
    }
}
