using System.Globalization;

namespace Oddin.OddsFeedSdk.Configuration.Abstractions;

/// <summary>A feed's configuration; a builder makes one.</summary>
public interface IFeedConfiguration
{
    /// <summary>The access token: the API credential and the broker login.</summary>
    public string AccessToken { get; }

    /// <summary>The locale a getter without one reads in, and the one fixtures and feed messages are built in.</summary>
    public CultureInfo DefaultLocale { get; }

    /// <summary>
    /// How long a producer may go without an alive, and a session may process it late, before it counts as down.
    /// Must be more than 10.
    /// </summary>
    public int MaxInactivitySeconds { get; }

    /// <summary>
    /// How long a recovery may take before it counts as failed. A value under 360 counts as 360.
    /// </summary>
    public int MaxRecoveryExecutionMinutes { get; }

    /// <summary>The node id the recovery requests carry.</summary>
    public int? NodeId { get; }

    /// <summary>What a getter does when it cannot load what it returns.</summary>
    public ExceptionHandlingStrategy ExceptionHandlingStrategy { get; }

    /// <summary>The broker host.</summary>
    public string Host { get; }

    /// <summary>The broker port.</summary>
    public int Port { get; }

    /// <summary>The broker connection always uses TLS and ignores this value.</summary>
    public bool UseSsl { get; }

    /// <summary>The API host.</summary>
    public string ApiHost { get; }

    /// <summary>Whether the API connection uses TLS.</summary>
    public bool UseApiSsl { get; }

    /// <summary>The longest an API call takes, in seconds.</summary>
    public int HttpClientTimeout { get; }

    /// <summary>
    /// How far back a start with no resume point asks for, in minutes. Zero means not set, so the start asks for a
    /// full snapshot; a negative value is refused.
    /// </summary>
    public int InitialSnapshotTimeInMinutes { get; }
}
