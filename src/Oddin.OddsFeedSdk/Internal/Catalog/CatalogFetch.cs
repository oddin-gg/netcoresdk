using System.Net;
using Oddin.OddsFeedSdk.Exceptions;

namespace Oddin.OddsFeedSdk.Internal.Catalog;

/// <summary>
/// What the description catalogs' fetches share: the unsupported language turned into a failed
/// fetch, the HTTP status in a chain of exceptions, and the refusal of an empty list.
/// </summary>
internal static class CatalogFetch
{
    /// <summary>
    /// Runs a client read and turns an unsupported language into a failed fetch: the client throws
    /// <see cref="InvalidOperationException"/> before it sends anything. A closed client's
    /// <see cref="ObjectDisposedException"/> and a cancellation pass as they are.
    /// </summary>
    internal static async Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(read);
        try
        {
            return await read(token).ConfigureAwait(false);
        }
        catch (InvalidOperationException e) when (e is not ObjectDisposedException)
        {
            throw new CommunicationException(e.Message, null, e);
        }
    }

    /// <summary>
    /// The response code of the first <see cref="CommunicationException"/> in the chain that has
    /// one, or null: a read refused while its key backs off carries the failure inside.
    /// </summary>
    internal static HttpStatusCode? StatusOf(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is CommunicationException { ResponseCode: var code } && code != 0)
                return code;
        }

        return null;
    }

    /// <summary>
    /// Refuses an empty list that would replace one with items in it: it counts as a failed fetch.
    /// </summary>
    internal static void RefuseEmpty(int count, int previousCount, string message)
    {
        if (count == 0 && previousCount > 0)
            throw new CommunicationException(message, null, null);
    }
}
