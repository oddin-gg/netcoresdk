using Xunit;

namespace Oddin.OddsFeedSdk.Tests.Configuration;

// SdkDefaults are static and mutable, and other tests assert the default values of 20 and 360, so the test that
// changes them runs in a collection of its own that does not run in parallel with any other collection.
[CollectionDefinition("SdkDefaults", DisableParallelization = true)]
public class SdkDefaultsCollectionDefinition
{
}

[Collection("SdkDefaults")]
public class SdkDefaultsTest
{
    [Fact]
    public void MaxInactivitySecondsAndMaxRecoveryExecutionMinutesAreReadAtBuild()
    {
        var inactivity = SdkDefaults.MaxInactivitySeconds;
        var recovery = SdkDefaults.MaxRecoveryExecutionMinutes;
        var normalBuilder = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectProduction();
        var replayBuilder = Feed.GetConfigurationBuilder().SetAccessToken("token").SelectReplay();
        try
        {
            SdkDefaults.MaxInactivitySeconds = 25;
            SdkDefaults.MaxRecoveryExecutionMinutes = 480;

            var normal = normalBuilder.Build();
            Assert.Equal(25, normal.MaxInactivitySeconds);
            Assert.Equal(480, normal.MaxRecoveryExecutionMinutes);

            var replay = replayBuilder.Build();
            Assert.Equal(25, replay.MaxInactivitySeconds);
            Assert.Equal(480, replay.MaxRecoveryExecutionMinutes);
        }
        finally
        {
            SdkDefaults.MaxInactivitySeconds = inactivity;
            SdkDefaults.MaxRecoveryExecutionMinutes = recovery;
        }
    }
}
