namespace Oddin.OddsFeedSdk.Sessions.Abstractions;

/// <summary>Builds a session of a feed.</summary>
public interface IOddsFeedSessionBuilder
{
    /// <summary>Sets what the session will take; the builder builds one session.</summary>
    /// <param name="messageInterest">What the session takes.</param>
    /// <returns>This builder, to build the session.</returns>
    ISessionBuilder SetMessageInterest(MessageInterest messageInterest);
}
