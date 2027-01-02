using System.Globalization;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Messages;

namespace Oddin.OddsFeedSdk.Internal.Dispatch;

/// <summary>
/// The eager entity preload: told the routing key of each delivery a session's queue takes, on the
/// broker client's consumer thread, it hands a load of the match the key names to the side-loads, so
/// the match is warm by the time the session's callback reads it. Here it only reads the key and
/// queues; the load runs on a side-load worker, never on the consumer thread or a session's, and
/// nothing waits for it: the delivery is in the session's queue already.
/// </summary>
internal sealed class MessagePreload
{
    private const string FixtureChange = "fixture_change";

    private readonly Action<URN, IReadOnlyList<CultureInfo>> _preload;
    private readonly IReadOnlyList<CultureInfo> _locales;

    /// <param name="preload">what queues the loads of a match in some locales without waiting: the match caches' preload</param>
    /// <param name="locales">the locales the match is loaded in: the default first</param>
    internal MessagePreload(Action<URN, IReadOnlyList<CultureInfo>> preload, IReadOnlyList<CultureInfo> locales)
    {
        ArgumentNullException.ThrowIfNull(preload);
        ArgumentNullException.ThrowIfNull(locales);
        _preload = preload;
        var copy = new CultureInfo[locales.Count];
        for (int i = 0; i < copy.Length; i++)
        {
            copy[i] = locales[i] ?? throw new ArgumentNullException(nameof(locales));
        }

        _locales = copy;
    }

    /// <summary>
    /// For the feed: the default locale, then the preload locales, each once. The caches keep each
    /// locale apart, as 0.0.x did, so <c>en_US</c> and <c>en</c> are both loaded: a callback reads
    /// the locale it asks for warm.
    /// </summary>
    internal static MessagePreload Of(
        Action<URN, IReadOnlyList<CultureInfo>> preload,
        CultureInfo defaultLocale,
        IEnumerable<CultureInfo> preloadLocales)
    {
        ArgumentNullException.ThrowIfNull(defaultLocale);
        ArgumentNullException.ThrowIfNull(preloadLocales);
        var locales = new List<CultureInfo>();
        var seen = new HashSet<CultureInfo>();
        if (seen.Add(defaultLocale))
        {
            locales.Add(defaultLocale);
        }

        foreach (CultureInfo locale in preloadLocales)
        {
            if (locale is null)
            {
                throw new ArgumentNullException(nameof(preloadLocales));
            }

            if (seen.Add(locale))
            {
                locales.Add(locale);
            }
        }

        return new MessagePreload(preload, locales);
    }

    /// <summary>The locales the match is loaded in; for a test.</summary>
    internal IReadOnlyList<CultureInfo> Locales => _locales;

    internal void Accept(string routingKey)
    {
        ArgumentNullException.ThrowIfNull(routingKey);
        if (string.Equals(MessageType(routingKey), FixtureChange, StringComparison.Ordinal))
        {
            // the session invalidates the match before the callback, which would throw the load away
            return;
        }

        URN? eventId = Routes.Parse(routingKey).EventId;
        // a tournament's message has nothing the match caches load; a system message names no event
        if (eventId is not null && eventId.Type == URN.TypeMatch)
        {
            _preload(eventId, _locales);
        }
    }

    /// <summary>The routing key's fourth part, the message type, or null for a key with fewer parts.</summary>
    private static string? MessageType(string routingKey)
    {
        int start = 0;
        for (int part = 0; part < 3; part++)
        {
            start = routingKey.IndexOf('.', start) + 1;
            if (start == 0)
            {
                return null;
            }
        }

        int end = routingKey.IndexOf('.', start);
        return end < 0 ? routingKey[start..] : routingKey[start..end];
    }
}
