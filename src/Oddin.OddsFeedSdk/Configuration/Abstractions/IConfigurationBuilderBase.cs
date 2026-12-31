using System.Globalization;

namespace Oddin.OddsFeedSdk.Configuration.Abstractions;

/// <summary>Builds a feed's configuration: an environment and an access token are required, the rest has defaults.</summary>
/// <typeparam name="T">The builder type returned by the fluent setters.</typeparam>
public interface IConfigurationBuilderBase<out T>
{
    /// <summary>
    /// Loads the settings from the <c>Oddin</c> section of the application configuration file, overwriting the
    /// settings set before. The default exception handling strategy is <see cref="ExceptionHandlingStrategy.THROW"/>
    /// when loaded from the file, and <see cref="ExceptionHandlingStrategy.CATCH"/> for a builder without one.
    /// A <c>DefaultLocale</c> that is there but blank leaves the locale set before.
    /// </summary>
    T LoadFromConfigFile();

    /// <summary>The locale a getter without one reads in, and the one fixtures and feed messages are built in. It must name
    /// a language; the invariant culture is refused.</summary>
    T SetDefaultLocale(CultureInfo culture);

    /// <summary>What a getter does when it cannot load what it returns.</summary>
    T SetExceptionHandlingStrategy(ExceptionHandlingStrategy strategy);

    /// <summary>The node id the recovery requests carry.</summary>
    T SetNodeId(int nodeId);

    /// <summary>The longest an API call takes, in seconds.</summary>
    T SetHttpClientTimeout(int httpClientTimeout);

    /// <summary>
    /// How far back a start with no resume point asks for, in minutes. Zero means not set, so the start asks for a
    /// full snapshot; a negative value is refused.
    /// </summary>
    T SetInitialSnapshotTimeInMinutes(int initialSnapshotTimeInMinutes);

    /// <summary>The configuration.</summary>
    IFeedConfiguration Build();
}

/// <summary>Builds a feed's configuration with the recovery settings.</summary>
/// <typeparam name="T">The builder type returned by the fluent setters.</typeparam>
public interface IRecoveryConfigurationBuilder<out T> : IConfigurationBuilderBase<T>
{
    /// <summary>
    /// How long a producer may go without an alive, and a session may process it late, before it counts as down.
    /// Must be more than 10.
    /// </summary>
    T SetMaxInactivitySeconds(int inactivitySeconds);

    /// <summary>
    /// How long a recovery may take before it counts as failed. A value under 360 counts as 360.
    /// </summary>
    T SetMaxRecoveryExecutionMinutes(int maxRecoveryExecutionMinutes);
}

/// <summary>Builds a feed's configuration.</summary>
public interface IConfigurationBuilder : IRecoveryConfigurationBuilder<IConfigurationBuilder>
{
}

/// <summary>Builds a replay feed's configuration.</summary>
public interface IReplayConfigurationBuilder : IConfigurationBuilderBase<IReplayConfigurationBuilder>
{
}
