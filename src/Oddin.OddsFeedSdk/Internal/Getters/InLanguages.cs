using System.Globalization;
using System.Runtime.ExceptionServices;

namespace Oddin.OddsFeedSdk.Internal.Getters;

/// <summary>
/// One item read in several languages, the languages not held loading in parallel.
/// </summary>
internal static class InLanguages
{
    /// <summary>
    /// One item in each of the languages, in their order; all are started before the first is awaited.
    /// The languages not held load all at once, and all of them, so that the item is held in every
    /// language afterwards; a language that is held completes synchronously. When a language fails,
    /// every language is still awaited and no failure stays unobserved, and the read fails with the
    /// failure of the first language that failed, in their order: never an answer from part of the
    /// languages. That the caller cancelled or the client is closed comes before any other failure, so
    /// that it reaches the caller whatever the strategy makes of the other. When all have completed already, the result is there synchronously.
    /// </summary>
    internal static async ValueTask<IReadOnlyList<T?>> AllAsync<T>(
        IReadOnlyList<CultureInfo> languages,
        Func<CultureInfo, ValueTask<T?>> read)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(languages);
        ArgumentNullException.ThrowIfNull(read);
        var loads = new ValueTask<T?>[languages.Count];
#pragma warning disable CA2012 // Each is awaited once, below, after all have started.
        for (int index = 0; index < loads.Length; index++)
            loads[index] = Started(read, languages[index]);
#pragma warning restore CA2012

        var results = new T?[loads.Length];
        Exception? firstFailure = null;
        for (int index = 0; index < loads.Length; index++)
        {
            try
            {
                results[index] = await loads[index].ConfigureAwait(false);
            }
            catch (Exception failed)
            {
                if (firstFailure is null || (Strategy.Decides(firstFailure) && !Strategy.Decides(failed)))
                    firstFailure = failed;
            }
        }

        if (firstFailure is not null)
            ExceptionDispatchInfo.Capture(firstFailure).Throw();
        return results;
    }

    /// <summary>
    /// The read of one language; one that throws before it returns is a failed read, so that the other
    /// languages are started and awaited all the same.
    /// </summary>
    private static ValueTask<T?> Started<T>(Func<CultureInfo, ValueTask<T?>> read, CultureInfo language)
        where T : class
    {
        try
        {
            return read(language);
        }
        catch (Exception failed)
        {
            return ValueTask.FromException<T?>(failed);
        }
    }
}
