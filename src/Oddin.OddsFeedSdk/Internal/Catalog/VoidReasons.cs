using System.Collections.ObjectModel;
using Oddin.OddsFeedSdk.API.Models;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Loader;
using Oddin.OddsFeedSdk.Internal.Rest;

namespace Oddin.OddsFeedSdk.Internal.Catalog;

/// <summary>
/// The void reasons: one list, in no locale, fetched whole, refreshed after the refresh age and
/// served while a refresh runs and for as long as refreshes fail; see
/// <see cref="Catalog{TKey,TValue}"/>. A refresh replaces the list; an id missing from it fetches the
/// list again when it is a minute old. Safe for concurrent use.
/// </summary>
internal sealed class VoidReasons
{
    /// <summary>How old the list gets before a read refreshes it.</summary>
    internal static readonly TimeSpan RefreshAge = TimeSpan.FromHours(1);

    private readonly ApiClient _client;
    private readonly Catalog<Whole, Listed> _list;

    /// <param name="client">the REST client the fetches use</param>
    /// <param name="timeout">the HTTP client timeout, each fetch's deadline</param>
    /// <param name="clock">the feed's clock</param>
    internal VoidReasons(ApiClient client, TimeSpan timeout, FeedClock clock)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(clock);
        _client = client;
        _list = new Catalog<Whole, Listed>(
            "void reasons",
            1,
            RefreshAge,
            FetchListAsync,
            timeout,
            clock,
            () => client.IsClosed);
    }

    /// <summary>Every void reason, by id, as 0.0.x listed them.</summary>
    internal ValueTask<IReadOnlyList<VoidReason>> AllAsync(
        Deadline? within = null,
        CancellationToken cancellation = default)
    {
        ValueTask<Listed> getting = _list.GetAsync(Whole.List, within, cancellation);
        if (getting.IsCompletedSuccessfully)
        {
#pragma warning disable VSTHRD103 // The value task has completed.
            return new ValueTask<IReadOnlyList<VoidReason>>(getting.Result.Reasons);
#pragma warning restore VSTHRD103
        }

        return new ValueTask<IReadOnlyList<VoidReason>>(AllAfterGetAsync(getting));
    }

    /// <summary>The void reason <paramref name="id"/>, or null when the list does not have it.</summary>
    internal ValueTask<VoidReason?> ReasonAsync(
        int id,
        Deadline? within = null,
        CancellationToken cancellation = default) =>
        _list.FindAsync(
            Whole.List,
            id,
            static (listed, wanted) => listed.ById.TryGetValue(wanted, out VoidReason? reason) ? reason : null,
            within,
            cancellation);

    /// <summary>The list fetched now, whatever is held; what was held stays when the fetch fails.</summary>
    internal async ValueTask<IReadOnlyList<VoidReason>> ReloadAsync(CancellationToken cancellation = default)
    {
        Listed listed = await _list.ReloadAsync(Whole.List, cancellation).ConfigureAwait(false);
        return listed.Reasons;
    }

    /// <summary>Fetches the list unless it is held, for no reader: a failure backs off no read.</summary>
    internal Task PreloadAsync(CancellationToken cancellation = default) =>
        _list.PreloadAsync(Whole.List, cancellation);

    /// <summary>Drops the list.</summary>
    internal void Clear() => _list.Clear();

    internal CatalogHealth Health() => _list.Health();

    /// <summary>For tests: what runs a background refresh in place of the catalog itself.</summary>
    internal Action<Func<Task>>? RunRefresh
    {
        set
        {
            _list.RunRefresh = value;
        }
    }

    private static async Task<IReadOnlyList<VoidReason>> AllAfterGetAsync(ValueTask<Listed> getting) =>
        (await getting.ConfigureAwait(false)).Reasons;

    /// <summary>The list; an empty one does not replace one with reasons in it, and counts as failed.</summary>
    private async Task<Listed> FetchListAsync(Whole whole, Listed? previous, LoadScope scope)
    {
        void_reasons answer = await CatalogFetch.ReadAsync(
            token => _client.GetMarketVoidReasonsCoreAsync(token),
            scope.Token).ConfigureAwait(false);
        var reasons = new List<VoidReason>();
        foreach (var reason in answer.void_reason)
        {
            var names = new List<string>();
            foreach (var param in reason.param)
            {
                if (param.name is not null)
                    names.Add(param.name);
            }

            reasons.Add(new VoidReason(
                reason.id,
                reason.name ?? "",
                reason.description ?? "",
                reason.template,
                names));
        }

        // what is held now: a preload or a reload may have filled it since this fetch began
        int held = (_list.Peek(whole) ?? previous)?.Reasons.Count ?? 0;
        CatalogFetch.RefuseEmpty(
            reasons.Count,
            held,
            "void reasons: an empty list does not replace one of " + held);
        // two with one id stay in the order they were sent, as Java's sort leaves them
        VoidReason[] sorted = [.. reasons.OrderBy(static reason => reason.Id)];
        var byId = new Dictionary<int, VoidReason>();
        foreach (VoidReason reason in sorted)
            byId[reason.Id] = reason;
        return new Listed(Array.AsReadOnly(sorted), new ReadOnlyDictionary<int, VoidReason>(byId));
    }

    /// <summary>The one key of the one list.</summary>
    private enum Whole
    {
        List,
    }

    /// <summary>The list by id, and in id order.</summary>
    private sealed record Listed(IReadOnlyList<VoidReason> Reasons, IReadOnlyDictionary<int, VoidReason> ById);
}
