using System.Collections.Immutable;
using System.Globalization;
using Oddin.OddsFeedSdk.API.Entities;
using Oddin.OddsFeedSdk.Managers.Recovery;

namespace Oddin.OddsFeedSdk.Internal.Producers;

/// <summary>
/// The producers of the producer list, and the state the feed keeps for each. The list is fixed at
/// startup; the state of each producer changes by whole records, so a reader sees one moment,
/// never half of a change.
/// </summary>
internal sealed class Producers
{
    /// <summary>Hears of a change of a producer's enabled state.</summary>
    internal delegate Action StateListener(long producerId, bool enabled);

    private readonly Entry[] _producers;
    private readonly Dictionary<long, Entry> _byId;
    private readonly TimeProvider _clock;

    /// <summary>
    /// Held by <see cref="SetProducerState"/> from before its change until the listener has heard of it,
    /// so the epochs are drawn in the order the changes are written and the listener hears the changes
    /// of a producer in the order they were made.
    /// </summary>
    private readonly Lock _stateChangeLock = new();

    /// <summary>
    /// Raised each time any producer is enabled or disabled, once the change is written: the enable
    /// epochs are drawn from it.
    /// </summary>
    private long _stateChanges;

    /// <summary>Who hears of each change of a producer's enabled state: the recovery, once it runs.</summary>
    private StateListener _stateListener = (_, _) => () => { };

    /// <summary>Held by a recovery start's check and write, and by <see cref="Opened"/>, so none lands after it.</summary>
    private readonly Lock _recoveryStarts = new();

    /// <summary>Whether the feed has begun to open, and so reads, or has read, the recovery starts.</summary>
    private bool _opened;

    /// <summary>With the clock the producers' delays and the recovery window are read by.</summary>
    internal Producers(IEnumerable<ProducerDescription> list, TimeProvider clock)
    {
        _clock = clock;
        var order = new List<long>();
        var byId = new Dictionary<long, Entry>();
        foreach (var producer in list)
        {
            Required(producer.Name, producer, "name");
            Required(producer.Description, producer, "description");
            Required(producer.ApiUrl, producer, "api_url");
            var scope = Required(producer.Scopes, producer, "scope");
            if (!byId.ContainsKey(producer.Id))
            {
                order.Add(producer.Id);
            }

            byId[producer.Id] = new Entry(producer, Scopes(scope));
        }

        _byId = byId;
        _producers = order.Select(id => byId[id]).ToArray();
        Descriptions = _producers.Select(entry => entry.Description).ToArray();
    }

    /// <summary>A test's hook, run once a change of a producer's state is written, before the count of changes is raised.</summary>
    internal Action AfterStateWritten { get; set; } = () => { };

    /// <summary>A test's hook, run in an open once it found a producer available and enabled, before the producers open.</summary>
    internal Action AfterOpenChecked { get; set; } = () => { };

    /// <summary>Every producer of the list, in its order, for the recovery machine, which must not hold a view.</summary>
    internal IReadOnlyList<ProducerDescription> Descriptions { get; }

    /// <summary>An attribute the schema requires; without it the list fails the startup.</summary>
    private static string Required(string? value, ProducerDescription producer, string attribute)
    {
        if (value is null)
        {
            throw new InvalidOperationException(string.Create(
                CultureInfo.InvariantCulture,
                $"Failed to init odds feed: the producer list answered producer {producer.Id} without {attribute}"));
        }

        return value;
    }

    /// <summary>The scopes in the list's <c>prematch|live</c>.</summary>
    internal static ImmutableHashSet<ProducerScope> Scopes(string? listed)
        => OrderedScopes(listed).ToImmutableHashSet();

    /// <summary>
    /// The scopes in the list's <c>prematch|live</c>, in the order listed and without duplicates.
    /// </summary>
    internal static ImmutableArray<ProducerScope> OrderedScopes(string? listed)
    {
        var scopes = ImmutableArray.CreateBuilder<ProducerScope>();
        if (listed is not null)
        {
            foreach (var scope in listed.Split('|'))
            {
                var parsed = scope.Trim().ToLowerInvariant() switch
                {
                    "prematch" => (ProducerScope?)ProducerScope.Prematch,
                    "live" => ProducerScope.Live,
                    _ => null
                };
                if (parsed is { } value && scopes.IndexOf(value) < 0)
                {
                    scopes.Add(value);
                }
            }
        }

        return scopes.ToImmutable();
    }

    /// <summary>Every producer of the list, in its order; a new map each time.</summary>
    internal Dictionary<long, ProducerView> GetAvailableProducers()
    {
        var all = new Dictionary<long, ProducerView>();
        foreach (var entry in _producers)
        {
            all[entry.Description.Id] = new ProducerView(entry.State, _clock);
        }

        return all;
    }

    /// <summary>The producers the list has as active.</summary>
    internal Dictionary<long, ProducerView> GetActiveProducers()
    {
        var active = new Dictionary<long, ProducerView>();
        foreach (var entry in _producers)
        {
            if (entry.State.Read().Description.Active)
            {
                active[entry.Description.Id] = new ProducerView(entry.State, _clock);
            }
        }

        return active;
    }

    /// <summary>The producers the list has as active that serve the scope, in its order; a new map each time.</summary>
    internal Dictionary<long, ProducerView> GetActiveProducersInScope(ProducerScope scope)
    {
        var inScope = new Dictionary<long, ProducerView>();
        foreach (var entry in _producers)
        {
            var now = entry.State.Read();
            if (now.Description.Active && now.Scopes.Contains(scope))
            {
                inScope[entry.Description.Id] = new ProducerView(entry.State, _clock);
            }
        }

        return inScope;
    }

    /// <summary>As the recovery last told it; a new message each time, with the producer as it is now.</summary>
    internal ProducerStatus? GetProducerStatus(long id)
    {
        if (!_byId.TryGetValue(id, out var entry))
        {
            return null;
        }

        var last = entry.Told.Read();
        if (last is null)
        {
            return null;
        }

        return new ProducerStatus(
            new ProducerView(entry.State, _clock),
            new MessageTimestamp(last.At, last.At, last.At, last.At),
            last.Down,
            last.Delayed,
            last.Reason);
    }

    /// <summary>The status the recovery tells the client of the producer, as it tells it.</summary>
    internal void StatusTold(long id, bool down, bool delayed, ProducerStatusReason reason, long at)
    {
        if (_byId.TryGetValue(id, out var entry))
        {
            entry.Told.Write(new Told(down, delayed, reason, at));
        }
    }

    /// <summary>The producer, or null when the list does not have it.</summary>
    internal ProducerView? GetProducer(long id)
        => _byId.TryGetValue(id, out var entry)
            ? new ProducerView(entry.State, _clock)
            : null;

    /// <summary>The state of the producer, or null when the list does not have it.</summary>
    internal ProducerStateHolder? GetState(long id)
        => _byId.TryGetValue(id, out var entry) ? entry.State : null;

    /// <summary>
    /// Enables or disables the producer. A change is told to the listener as it is about to be made,
    /// before anyone can read it, and once it is made, in the order the changes were made, also when
    /// two threads change one producer at once; a call that changes nothing tells nothing.
    /// </summary>
    internal void SetProducerState(long id, bool enabled)
    {
        if (!_byId.TryGetValue(id, out var entry))
        {
            return;
        }

        lock (_stateChangeLock)
        {
            // only this changes the enabled state, under the lock, so the state read here is the one changed
            if (entry.State.Read().Enabled != enabled)
            {
                // before the change: what the listener reads now, the clock say, comes before any message a
                // dispatcher drops for it
                var made = _stateListener(id, enabled);
                // the changes are made one at a time, so the count is the next and the epoch before is the one it has
                var epoch = Volatile.Read(ref _stateChanges) + 1;
                entry.State.Update(current => current.WithEnabled(enabled, epoch));
                AfterStateWritten();
                Volatile.Write(ref _stateChanges, epoch);
                made();
            }
        }
    }

    /// <summary>
    /// Who hears of each change of a producer's enabled state from now on, in place of whoever did. It is
    /// called on the client's thread that makes the change, under a lock that orders the changes, so it must
    /// neither block nor change a producer's state from here: first as the change is about to be made, when nothing reads it
    /// yet, and then, through what that call returned, once it is made; the <see cref="EnableEpoch"/> it
    /// reads then is the change's. A change is heard by the listener before or after this, never by both nor
    /// by neither.
    /// </summary>
    internal void Listen(StateListener listener)
    {
        lock (_stateChangeLock)
        {
            _stateListener = listener;
        }
    }

    /// <summary>
    /// The producer's enable epoch: raised each time the producer is enabled or disabled, to the number of
    /// times any producer has been so far (<see cref="StateChanges"/>); 0 before the first and for a producer
    /// the list does not have. It is written with the state, so a reader that takes it with the state, or
    /// before, sees an epoch that is no newer than the state it then reads.
    /// </summary>
    internal long EnableEpoch(long id)
        => _byId.TryGetValue(id, out var entry) ? entry.State.Read().EnableEpoch : 0;

    /// <summary>
    /// How many times any producer has been enabled or disabled: read as something arrives, it tells later
    /// which enable epoch of its producer it arrived in (<see cref="EnableEpochAt"/>).
    /// </summary>
    internal long StateChanges() => Volatile.Read(ref _stateChanges);

    /// <summary>
    /// The producer's enable epoch as of an earlier reading of <see cref="StateChanges"/>: the epoch it has now
    /// when it has not been enabled or disabled since, else <paramref name="stateChanges"/> itself, lower than
    /// the epoch it has now and than any it gets later, so what arrived then counts in none of them;
    /// <see cref="EnabledIn"/> tells whether the producer was enabled then. A change under way at the reading
    /// counts as after it, as the count is raised only once the change is written: the earlier epoch is the
    /// cautious one.
    /// </summary>
    internal long EnableEpochAt(long id, long stateChanges) => Math.Min(EnableEpoch(id), stateChanges);

    /// <summary>
    /// Whether the producer may have been enabled when <see cref="StateChanges"/> was <paramref name="epoch"/>:
    /// the state it had then for the last three changes, <see cref="EnabledIn"/> for the last two, and, with
    /// two changes made since, the state it has now, which they restored. True for an epoch before that, with
    /// three or more made since, where it is not known: the cautious answer for whoever asks whether an alive
    /// that came then tells the producer stopped sending, which a gap opened for nothing costs a repeat to be
    /// wrong about, and one not opened skips what the producer sent. False for a producer the list does not
    /// have.
    /// </summary>
    internal bool MayHaveBeenEnabledAt(long id, long epoch)
    {
        if (!_byId.TryGetValue(id, out var entry))
        {
            return false;
        }

        var now = entry.State.Read();
        if (epoch >= now.EnableEpoch)
        {
            return now.Enabled;
        }

        if (epoch >= now.PreviousEnableEpoch)
        {
            return !now.Enabled;
        }

        return epoch < now.EarlierEnableEpoch || now.Enabled;
    }

    /// <summary>
    /// Whether the producer was enabled in <paramref name="epoch"/>, an enable epoch it had or one
    /// <see cref="EnableEpochAt"/> gave: in the epoch it has now or the one before, the state it had then. In an
    /// earlier one, with the producer enabled or disabled twice or more since, false: a disable came after it,
    /// so what arrived then tells nothing of the producer as it is now. False for a producer the list does not
    /// have.
    /// </summary>
    internal bool EnabledIn(long id, long epoch)
    {
        if (!_byId.TryGetValue(id, out var entry))
        {
            return false;
        }

        var now = entry.State.Read();
        if (epoch >= now.EnableEpoch)
        {
            return now.Enabled;
        }

        return epoch >= now.PreviousEnableEpoch && !now.Enabled;
    }

    /// <summary>
    /// Whether the producer is enabled with <paramref name="epoch"/> its enable epoch still: the state and the
    /// epoch from one reading, so a disable and an enable between two separate readings of them cannot pass for
    /// no change. False for a producer the list does not have.
    /// </summary>
    internal bool EnabledStillIn(long id, long epoch)
    {
        if (!_byId.TryGetValue(id, out var entry))
        {
            return false;
        }

        var now = entry.State.Read();
        return now.EnableEpoch == epoch && now.Enabled;
    }

    /// <summary>
    /// Whether something that arrived in <paramref name="epoch"/>, one <see cref="EnableEpochAt"/> gave, came
    /// after a change of the producer later than <paramref name="heard"/>, the enable epoch of the last change
    /// the listener's side has handled. Of the changes since then the last two are looked at; what arrived
    /// before an older one is in no epoch <see cref="EnabledIn"/> counts. False for a producer the list does
    /// not have.
    /// </summary>
    internal bool ArrivedAfterUnheardChange(long id, long epoch, long heard)
    {
        if (!_byId.TryGetValue(id, out var entry))
        {
            return false;
        }

        var now = entry.State.Read();
        return (now.EnableEpoch > heard && now.EnableEpoch <= epoch)
            || (now.PreviousEnableEpoch > heard && now.PreviousEnableEpoch <= epoch);
    }

    /// <summary>
    /// Where recovery of this producer starts, epoch millis, 0 for a full snapshot. After
    /// <see cref="Opened"/> it throws and changes nothing, as in 1.1; before that a start further back
    /// than the producer's stateful recovery window is refused with its message, and records that the
    /// producer's first recovery must be a full snapshot.
    /// </summary>
    internal void SetProducerRecoveryFromTimestamp(long producerId, long timestamp)
    {
        SetRecoveryStart(
            producerId,
            timestamp,
            unknownWindow: null,
            zeroIsFullSnapshot: true,
            (window, _) => TooOldStart(producerId, timestamp, window));
    }

    /// <summary>The exception of a recovery start refused as too old, as in 1.1.</summary>
    private static ArgumentException TooOldStart(long producerId, long timestamp, int window)
        => new(string.Create(
            CultureInfo.InvariantCulture,
            $"Last received message timestamp can not be more than '{window}' minutes ago, producerId:{producerId} timestamp:{timestamp} (max recovery = '{window}' minutes ago)"));

    /// <summary>
    /// Checks the recovery start of the producer and writes it as one step: throws when the feed has
    /// begun to open, or when the start is too old for the producer's stateful recovery window, and
    /// records that the producer's first recovery must be a full snapshot when a start of a producer
    /// with a window is refused as too old. A start at or before 1970 is refused whatever the window
    /// is, because 0 means no start and the difference of a negative one could overflow. A producer the list
    /// does not have is checked against <paramref name="unknownWindow"/> and its start is not written;
    /// with <paramref name="unknownWindow"/> null it is left out. <paramref name="tooOld"/> makes the
    /// exception for a start that is too old, given the window and the clock's now, both read under the
    /// lock.
    /// </summary>
    internal void SetRecoveryStart(
        long producerId,
        long timestamp,
        int? unknownWindow,
        bool zeroIsFullSnapshot,
        Func<int, DateTimeOffset, Exception> tooOld)
    {
        lock (_recoveryStarts)
        {
            if (_opened)
            {
                throw new InvalidOperationException("Producers cannot be changed after the feed was opened!");
            }

            var known = _byId.TryGetValue(producerId, out var entry);
            if (!known && unknownWindow is null)
            {
                return;
            }

            var window = known
                ? entry!.State.Read().Description.StatefulRecoveryWindowInMinutes
                : unknownWindow!.Value;
            if (timestamp != 0 || !zeroIsFullSnapshot)
            {
                var now = _clock.GetUtcNow();
                // a start at or before 1970 is refused whatever the window is, because 0 means no start
                // and the difference of a negative one could overflow; for the rest both are at least 0,
                // so the difference cannot overflow, as it would for one near long.MinValue
                if (timestamp <= 0
                    || now.ToUnixTimeMilliseconds() - timestamp > (long)window * 60_000)
                {
                    if (known && timestamp > 0 && window > 0)
                    {
                        // refused as too old for a producer with a window: its first recovery must be a full
                        // snapshot, whether the client then passes 0 or nothing
                        entry!.State.Update(s => s with { FullSnapshotAtStart = true });
                    }

                    throw tooOld(window, now);
                }
            }

            if (known)
            {
                entry!.State.Update(s => s with
                {
                    RecoveryFrom = timestamp,
                    FullSnapshotAtStart = timestamp == 0 && s.FullSnapshotAtStart
                });
            }
        }
    }

    /// <summary>Throws when the feed has begun to open, and so reads, or has read, the recovery starts.</summary>
    internal void ThrowIfOpened()
    {
        lock (_recoveryStarts)
        {
            if (_opened)
            {
                throw new InvalidOperationException("Producers cannot be changed after the feed was opened!");
            }
        }
    }

    /// <summary>
    /// Disables the producer as one step with the check that the feed has not begun to open: a disable
    /// either lands before the open or throws. A producer the list does not have is left out.
    /// </summary>
    internal void DisableProducer(long producerId)
    {
        lock (_recoveryStarts)
        {
            if (_opened)
            {
                throw new InvalidOperationException("Producers cannot be changed after the feed was opened!");
            }

            SetProducerState(producerId, false);
        }
    }

    /// <summary>
    /// Opens the producers when at least one is both available and enabled: from now on no recovery
    /// start or disable lands. The check and the opening are one step. Calling it again is fine.
    /// In 1.1.39, <c>ProducerManager.Lock</c> also refused to open when a producer's nonzero
    /// <c>LastProcessedMessageGenTimestamp</c> was older than its recovery window. That happened only
    /// when a closed feed was opened again. In 2.0 a feed opens once and only a message of a running
    /// session sets the value, so it is 0 here, provided that the feed calls this before it starts its
    /// sessions.
    /// </summary>
    internal void Open()
    {
        lock (_recoveryStarts)
        {
            foreach (var entry in _producers)
            {
                var now = entry.State.Read();
                if (now.Description.Active && now.Enabled)
                {
                    AfterOpenChecked();
                    _opened = true;
                    return;
                }
            }

            throw new InvalidOperationException("No producer available or all are disabled.");
        }
    }

    /// <summary>
    /// The feed has begun to open, and reads the recovery starts: <see cref="SetProducerRecoveryFromTimestamp"/>
    /// changes nothing from now on. Returns once a set under way has landed, so the feed reads it.
    /// </summary>
    internal void Opened()
    {
        lock (_recoveryStarts)
        {
            _opened = true;
        }
    }

    /// <summary>Where the client asked recovery of the producer to start, epoch millis, 0 for a full snapshot.</summary>
    internal long RecoveryFrom(long id)
        => _byId.TryGetValue(id, out var entry) ? entry.State.Read().RecoveryFrom : 0;

    /// <summary>Whether the client's recovery start was refused as too old for the producer's stateful recovery window.</summary>
    internal bool FullSnapshotAtStart(long id)
        => _byId.TryGetValue(id, out var entry) && entry.State.Read().FullSnapshotAtStart;

    /// <summary>The producer's first recovery delivered the full snapshot it owed at start.</summary>
    internal void ClearFullSnapshotAtStart(long id)
        => Update(id, state => state with { FullSnapshotAtStart = false });

    internal bool IsProducerEnabled(long id)
        => _byId.TryGetValue(id, out var entry) && entry.State.Read().Enabled;

    internal bool IsProducerDown(long id)
        => !_byId.TryGetValue(id, out var entry) || entry.State.Read().Down;

    /// <summary>Whether the producer list has this producer.</summary>
    internal bool IsKnown(long id) => _byId.ContainsKey(id);

    internal void SetDown(long id, bool down)
        => Update(id, state => state with { Down = down });

    /// <summary>When the last message from the producer arrived, epoch millis: the latest one set, never an earlier.</summary>
    internal void SetLastMessageTimestamp(long id, long timestamp)
    {
        if (timestamp <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timestamp),
                string.Create(CultureInfo.InvariantCulture, $"a message timestamp is positive, was {timestamp}"));
        }

        Update(id, state => state with
        {
            LastMessageTimestamp = Math.Max(state.LastMessageTimestamp, timestamp)
        });
    }

    internal void SetLastProcessedMessageGenTimestamp(long id, long timestamp)
        => Update(id, state => state with { LastProcessedMessageGenTimestamp = timestamp });

    /// <summary>Where a recovery of the producer would have to start now for no session to miss anything.</summary>
    internal void SetResumePoint(long id, long timestamp)
    {
        if (timestamp < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(timestamp),
                string.Create(CultureInfo.InvariantCulture, $"a resume point is 0 or more, was {timestamp}"));
        }

        Update(id, state => state with { ResumePoint = timestamp });
    }

    internal void SetRecoveryInfo(long id, Recovery recovery)
        => Update(id, state => state with { RecoveryInfo = recovery });

    private void Update(long id, Func<ProducerState, ProducerState> change)
    {
        if (_byId.TryGetValue(id, out var entry))
        {
            entry.State.Update(change);
        }
    }

    private sealed record Told(bool Down, bool Delayed, ProducerStatusReason Reason, long At);

    private sealed class ToldHolder
    {
        private Told? _told;

        internal Told? Read() => Volatile.Read(ref _told);

        internal void Write(Told value) => Volatile.Write(ref _told, value);
    }

    private sealed class Entry
    {
        internal Entry(ProducerDescription description, ImmutableHashSet<ProducerScope> scopes)
        {
            Description = description;
            State = new ProducerStateHolder(new ProducerState(
                description,
                scopes,
                description.Active,
                0,
                0,
                0,
                true,
                0,
                0,
                ProducerState.NoResumePoint,
                0,
                false,
                null));
            Told = new ToldHolder();
        }

        internal ProducerDescription Description { get; }

        internal ProducerStateHolder State { get; }

        internal ToldHolder Told { get; }
    }
}
