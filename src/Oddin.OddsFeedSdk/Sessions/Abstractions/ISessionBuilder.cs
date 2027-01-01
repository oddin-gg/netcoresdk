namespace Oddin.OddsFeedSdk.Sessions.Abstractions;

/// <summary>Builds the session of a feed's builder.</summary>
public interface ISessionBuilder
{
    /// <summary>
    /// Builds the session. A builder builds one session; a session cannot be built once the feed is open.
    /// </summary>
    /// <returns>The session.</returns>
    IOddsFeedSession Build();
}
