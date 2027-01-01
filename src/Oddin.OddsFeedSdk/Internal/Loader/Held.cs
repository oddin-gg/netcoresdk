using System.Diagnostics.CodeAnalysis;

namespace Oddin.OddsFeedSdk.Internal.Loader;

/// <summary>
/// What a caller needs of the cache now, or false when it still needs a fetch. It is asked while
/// the key's flight is being decided, so it must be quick and call neither the loader nor anything
/// that waits.
/// </summary>
/// <typeparam name="TValue">the type of the value the caller needs</typeparam>
/// <param name="value">the value the cache holds, when it holds one</param>
internal delegate bool Held<TValue>([MaybeNullWhen(false)] out TValue value);
