using System.Globalization;
using Oddin.OddsFeedSdk.Common;

namespace Oddin.OddsFeedSdk.Internal.Dispatch;

/// <summary>
/// The eager entity preload: reads the match a routing key names and queues a load of it in the
/// feed's locales.
/// </summary>
internal sealed class MessagePreload
{
    internal MessagePreload(Action<URN, IReadOnlyList<CultureInfo>> preload, IReadOnlyList<CultureInfo> locales) =>
        throw new NotImplementedException();

    internal static MessagePreload Of(
        Action<URN, IReadOnlyList<CultureInfo>> preload,
        CultureInfo defaultLocale,
        IEnumerable<CultureInfo> preloadLocales) => throw new NotImplementedException();

    internal IReadOnlyList<CultureInfo> Locales => throw new NotImplementedException();

    internal void Accept(string routingKey) => throw new NotImplementedException();
}
