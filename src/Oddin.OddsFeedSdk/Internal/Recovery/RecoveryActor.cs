using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Oddin.OddsFeedSdk.Common;
using Oddin.OddsFeedSdk.Internal.Amqp;
using Oddin.OddsFeedSdk.Internal.Clock;
using Oddin.OddsFeedSdk.Internal.Dispatch;
using ProducersType = Oddin.OddsFeedSdk.Internal.Producers.Producers;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

/// <summary>
/// The recovery actor: one thread that owns all producer and recovery state, and runs the
/// <see cref="RecoveryMachine"/> over the facts the rest of the feed posts. Nobody else touches that
/// state, so it needs no lock; whoever posts only puts a fact in a queue and returns, never waiting.
/// The AMQP consumer thread posts only a lost channel, without blocking; the dispatchers post the rest.
/// </summary>
/// <remarks>
/// <para>
/// Three queues. The essential facts - sessions opening and closing, the start, the connection,
/// the alives, snapshot completes, lost and reopened channels, the API's answers and finished resets,
/// and the client's enabling and disabling of a producer - are never dropped while the actor is open, since losing one would
/// leave the state wrong for good: an unsubscribed alive is the only word of a gap, and a disable the
/// only word of what the dispatchers drop until the enable. They keep their order. That queue has no
/// capacity of its own: what fills it is bounded by what the feed does and what the producers send of
/// their own pace, its sessions, its connections, its own requests and resets, an alive per producer
/// every few seconds, and by the client's own calls. The event recovery requests are bounded, and one
/// with no room is dropped, counted, and answered as not accepted. The samples - the messages and
/// alives a session finished, many and each worth little - are bounded the same way. The actor takes
/// the essential facts first, then the requests, then the samples, and the lesser queues yield as soon
/// as an essential fact waits, so nothing posted after an essential fact is handled before it, and a
/// flood of samples holds up nothing else. It looks at the time at least every
/// <see cref="RecoverySettings.Tick"/>, paced by the feed's monotonic clock: a wall clock set back
/// neither stops its ticks nor parks it for the step, so the watchdog never takes an idle actor for a
/// wedged one.
/// </para>
/// <para>
/// The requests go to REST workers, never run here, and their answers come back as facts. A caller's
/// task for an event recovery is completed on a thread of the pool, so nothing the caller chains to it
/// runs on the actor.
/// </para>
/// <para>
/// The safety net's reset runs on this thread: the transport's <see cref="ISessionTransport.Reset"/>
/// returns at once, and the actor keeps the session in a small list until its channel is open again,
/// looking at the list on every turn and sleeping at most <see cref="ReopenPollMillis"/> meanwhile. The
/// report goes through the essential queue. No task, timer or worker is left behind.
/// </para>
/// <para>Safe for concurrent use.</para>
/// </remarks>
[SuppressMessage(
    "Design",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "The signal's wait handle is never asked for, so there is nothing to release, and a disposed signal would throw in a loop still running or a late post.")]
internal sealed partial class RecoveryActor : IAliveFacts
{
    /// <summary>The capacity of the control queue.</summary>
    internal const int ControlCapacity = 10_000;

    /// <summary>The capacity of the samples' queue.</summary>
    internal const int SampleCapacity = 10_000;

    /// <summary>How many samples the actor takes before it looks at the other facts again.</summary>
    internal const int SamplesPerTurn = 1_000;

    /// <summary>How many event recovery requests it takes in a turn, so a stream of them holds up no tick.</summary>
    internal const int RequestsPerTurn = 1_000;

    /// <summary>How long the loop sleeps at most while a reset waits for its channel to open again.</summary>
    internal const int ReopenPollMillis = 100;

    /// <summary>
    /// How many request ids it asked for the actor remembers at most, in flight and ended together
    /// - a recovery or an event recovery that completed, failed or timed out. Past it, the oldest
    /// ended one is forgotten; the ids of those still in flight never are, so a snapshot complete
    /// one awaits is never taken for a stray one, and the set holds more than this only while more
    /// than this are in flight.
    /// </summary>
    internal const int IssuedKept = 10_000;

    /// <summary>How long <see cref="Close()"/> waits for the actor's thread to end, unless given a deadline.</summary>
    private static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long <see cref="Close(long)"/> waits for the thread past a deadline already spent: enough for the
    /// fact being handled to end and the points to be taken back, which take microseconds.
    /// </summary>
    internal static readonly TimeSpan CloseFloor = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// How long before the caller's wait ends the actor stops handling the essential facts left, so the
    /// take-back is done before the caller's wait ends.
    /// </summary>
    internal static readonly TimeSpan FinishMargin = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// How long the actor, closing, spends at most on the essential facts already queued: well
    /// within <see cref="CloseWait"/>, so the machine still closes before close() stops waiting.
    /// </summary>
    private static readonly TimeSpan FinishWaitDefault = TimeSpan.FromSeconds(2);

    /// <summary>No deadline set by a close yet.</summary>
    private const long NoDeadline = long.MinValue;

    /// <summary>The longest message of a failure told in <see cref="EndedBy"/>.</summary>
    private const int EndedMessageMax = 200;

    /// <summary>No slot: an alive that joined one with its fact still to come.</summary>
    private const long NoSlot = 0;

    private const int LifecycleNew = 0;
    private const int LifecycleRunning = 1;
    private const int LifecycleClosed = 2;

    private readonly RecoveryMachine _machine;
    private readonly ProducersType _producers;
    private readonly IRecoveryRequests _requests;
    private readonly FeedClock _clock;
    private readonly RecoveryCounters _counters = new();
    private readonly EventRecoveryStatuses _statuses;
    private readonly RecoveryActorLog _log;
    private readonly int? _nodeId;
    private readonly int _issuedKept;
    private readonly int _requestsPerTurn;
    private readonly int _samplesPerTurn;
    private readonly long _tickNanos;
    private readonly Work _work;

    private readonly Channel<Fact> _essential;
    private readonly Channel<Fact> _control;
    private readonly Channel<Fact> _samples;

    private readonly ManualResetEventSlim _signal = new(false);
    private readonly Thread _thread;

    /// <summary>The alives of each producer not handled yet, by producer, guarded by <see cref="_alivesLock"/>.</summary>
    private readonly Dictionary<long, AliveSlot> _alives = new();

    private readonly Lock _alivesLock = new();

    /// <summary>The last id a slot of <see cref="_alives"/> was given: a fact hands over the slot of its own id only.</summary>
    private long _slotIds;

    /// <summary>
    /// The request ids the actor has asked for: those still in flight, and the ended ones that fit
    /// with them under <see cref="_issuedKept"/>. A snapshot complete of any other is one no recovery
    /// of this feed awaits, and is dropped as it is posted. The ids in flight are a recovery per
    /// producer and at most 128 event recoveries each, never forgotten, so the set stays within the
    /// cap unless more than that are in flight. Each with whether it was an event recovery: a discard
    /// of one the machine no longer remembers is then still told apart from a recovery of the producer.
    /// Written by the actor's thread only, read by any.
    /// </summary>
    private readonly ConcurrentDictionary<long, bool> _issued = new();

    /// <summary>The same ids, oldest first, for taking the oldest ended one out; the actor's thread only.</summary>
    private readonly LinkedList<long> _issuedOrder = new();

    /// <summary>
    /// The snapshot completes queued and not handled yet, one per session, producer and request: the
    /// same one again meanwhile would change nothing, and is not queued twice.
    /// </summary>
    private readonly ConcurrentDictionary<Fact.SnapshotComplete, byte> _completesQueued = new();

    /// <summary>
    /// The discards queued, or with their post under way, and not handled yet, so a request's discard
    /// is queued once per session, and those the closing actor has no time for still take the points
    /// back.
    /// </summary>
    private readonly ConcurrentDictionary<Fact.RecoveryDiscarded, byte> _discardsQueued = new();

    /// <summary>Whether the first stray snapshot complete has been told at INFO; any session's thread may be first.</summary>
    private int _strayTold;

    /// <summary>
    /// Where the actor is in its life, moved by interlocked exchange only, so it starts at most once
    /// and is ended exactly once: by <see cref="Close()"/> when it never started, else by its thread.
    /// </summary>
    private int _lifecycle = LifecycleNew;

    private volatile bool _closed;

    /// <summary>When the closing actor stops handling the essential facts left, on the monotonic clock; set once by the first close.</summary>
    private long _handleUntil = NoDeadline;

    /// <summary>The essential posts between their look at the close and their offer.</summary>
    private int _posting;

    /// <summary>Completed when the closing actor first waits for an essential post under way; for a test.</summary>
    private readonly TaskCompletionSource _postsAwaited = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Whether the closing actor has handled every essential fact left; the actor's thread only.</summary>
    private bool _finishing;

    /// <summary>How long the actor spends on the facts queued when it closes, in nanos; a test shortens it.</summary>
    private long _finishWaitNanos = Nanos(FinishWaitDefault);

    /// <summary>The sample the actor has taken off its queue and not handled; the actor's thread only.</summary>
    private Fact? _heldSample;

    /// <summary>Samples of other sessions set aside while one session's were read, in order; the actor's thread only.</summary>
    private readonly Queue<Fact> _setAside = new();

    /// <summary>The count of <see cref="_setAside"/>, read by <see cref="Pending"/> from any thread.</summary>
    private int _setAsideCount;

    /// <summary>When the actor last began a turn, on the monotonic clock; 0 before the first; for the watchdog.</summary>
    private long _turnedAt;

    /// <summary>What ended the thread when it was no close: set once, before the actor closes itself; null otherwise.</summary>
    private volatile string? _endedBy;

    /// <summary>The turns the actor has taken; for the watchdog and a test.</summary>
    private long _turns;

    /// <summary>The facts that failed, one line each in a thousand; the rest are debug.</summary>
    private long _factFailures;

    /// <summary>The facts whose publishing failed, one line each in a thousand; the rest are debug.</summary>
    private long _publishFailures;

    /// <summary>The tasks of the REST calls and of the cancellations, awaited by <see cref="Close()"/>.</summary>
    private readonly Lock _tasksLock = new();

    private readonly HashSet<Task> _tasks = new();
    private bool _loopEnded;
    private volatile bool _loopEndedFlag;

    /// <summary>Completes when the loop and every call have ended: what <see cref="Close()"/> waits for.</summary>
    private readonly TaskCompletionSource _closeTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The barrier a test awaits: completed when the loop is about to wait with nothing waiting.</summary>
    private readonly Lock _barrierLock = new();
    private TaskCompletionSource? _barrier;
    private bool _barrierRequested;

    private volatile Action<Fact> _beforeHandle = _ => { };
    private volatile Action _beforeSamplePoll = () => { };
    private volatile Action _beforeRequestPoll = () => { };
    private volatile Action<Fact> _beforePostWrite = _ => { };
    private volatile Action<Fact> _afterPostWrite = _ => { };
    private volatile Action _beforeThreadStart = () => { };
    private volatile Action _beforeEssentialOffer = () => { };
    private volatile Action _beforeMachineClose = () => { };
    private volatile Action _beforeSampleHandled = () => { };

    /// <summary>A test's hook, run inside the handling of each fact, with the fact.</summary>
    internal Action<Fact> BeforeHandle
    {
        get => _beforeHandle;
        set => _beforeHandle = value;
    }

    /// <summary>A test's hook, run before each take from the samples.</summary>
    internal Action BeforeSamplePoll
    {
        get => _beforeSamplePoll;
        set => _beforeSamplePoll = value;
    }

    /// <summary>A test's hook, run before each take from the event recovery requests.</summary>
    internal Action BeforeRequestPoll
    {
        get => _beforeRequestPoll;
        set => _beforeRequestPoll = value;
    }

    /// <summary>A test's hook, run in a post after its look at the close, before it writes the fact.</summary>
    internal Action<Fact> BeforePostWrite
    {
        get => _beforePostWrite;
        set => _beforePostWrite = value;
    }

    /// <summary>A test's hook, run in a post after its write succeeded, before it returns.</summary>
    internal Action<Fact> AfterPostWrite
    {
        get => _afterPostWrite;
        set => _afterPostWrite = value;
    }

    /// <summary>A test's hook, run in <see cref="Start"/> once it has the start, before the thread starts.</summary>
    internal Action BeforeThreadStart
    {
        get => _beforeThreadStart;
        set => _beforeThreadStart = value;
    }

    /// <summary>A test's hook, run in an essential post after its look at the close, before what it queues.</summary>
    internal Action BeforeEssentialOffer
    {
        get => _beforeEssentialOffer;
        set => _beforeEssentialOffer = value;
    }

    /// <summary>A test's hook, run as the machine closes, on the thread that closes it.</summary>
    internal Action BeforeMachineClose
    {
        get => _beforeMachineClose;
        set => _beforeMachineClose = value;
    }

    /// <summary>A test's hook, run once the actor has decided to handle the sample it holds, before it takes it from its slot.</summary>
    internal Action BeforeSampleHandled
    {
        get => _beforeSampleHandled;
        set => _beforeSampleHandled = value;
    }

    /// <summary>How long the actor spends on the facts queued when it closes; a test shortens it.</summary>
    internal TimeSpan FinishWait
    {
        get => TimeSpan.FromTicks(Interlocked.Read(ref _finishWaitNanos) / 100);
        set => Interlocked.Exchange(ref _finishWaitNanos, Nanos(value));
    }

    private static long Nanos(TimeSpan span) => span.Ticks * 100;

    /// <summary>
    /// With random request ids and the queue sizes of a feed.
    /// </summary>
    /// <remarks>
    /// <paramref name="logger"/> is called on the actor's thread and on whichever thread posts: it must
    /// neither block nor throw, so the client's own logger is never handed in as it is.
    /// <paramref name="sampleCapacity"/> is the capacity of the samples' queue, the feed's when null.
    /// </remarks>
    internal RecoveryActor(
        ProducersType producers,
        RecoverySettings settings,
        IRecoveryRequests requests,
        IRecoveryEvents events,
        FeedClock clock,
        ILogger logger,
        int? sampleCapacity = null)
        : this(
            producers,
            settings,
            requests,
            events,
            clock,
            logger,
            new Random(),
            ControlCapacity,
            sampleCapacity ?? SampleCapacity,
            IssuedKept,
            RequestsPerTurn,
            SamplesPerTurn)
    {
    }

    /// <summary>
    /// With the clock, the random ids, the queue sizes, the turn limits and how many ended request ids
    /// it remembers, which a test sets.
    /// </summary>
    internal RecoveryActor(
        ProducersType producers,
        RecoverySettings settings,
        IRecoveryRequests requests,
        IRecoveryEvents events,
        FeedClock clock,
        ILogger logger,
        Random random,
        int controlCapacity,
        int sampleCapacity,
        int issuedKept,
        int requestsPerTurn,
        int samplesPerTurn)
    {
        _producers = producers;
        _requests = requests;
        _clock = clock;
        _issuedKept = issuedKept;
        _requestsPerTurn = requestsPerTurn;
        _samplesPerTurn = samplesPerTurn;
        _nodeId = settings.NodeId;
        _tickNanos = Math.Max(1, settings.Tick.Ticks * 100);
        _statuses = new EventRecoveryStatuses(clock, _counters, new RecoveryLog(logger));
        _log = new RecoveryActorLog(logger);
        // not told that it has a single reader: such a channel does not count what waits in it, and a count kept
        // beside it would lag behind a fact already queued, which a sample posted after it could then overtake
        _essential = Channel.CreateUnbounded<Fact>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
        _control = Channel.CreateBounded<Fact>(new BoundedChannelOptions(controlCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        _samples = Channel.CreateBounded<Fact>(new BoundedChannelOptions(sampleCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.Wait
        });
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "oddsfeed-recovery"
        };
        // the client's thread posts each change, in the order it was made, with its epoch and the moment it was made,
        // read before the change is, so before any message a dispatcher drops for it; registered before the machine
        // reads the epochs it starts from, so a change is either in them or posted, and the facts wait for the thread
        _producers.Listen((producerId, enabled) =>
        {
            Stamp at = _clock.Stamp();
            return () => PostEssential(new Fact.StateChanged(producerId, enabled, _producers.EnableEpoch(producerId), at));
        });
        _work = new Work(this);
        _machine = new RecoveryMachine(
            producers,
            settings,
            _work,
            new Guarded(events, _log),
            clock,
            _counters,
            _statuses,
            random,
            new RecoveryLog(logger));
    }

    /// <summary>
    /// A session the actor follows, from before <see cref="Start"/> or opened since.
    /// </summary>
    /// <param name="info">The session.</param>
    /// <param name="transport">Its channel, which the safety net resets.</param>
    /// <returns>Where the session's dispatcher posts its facts.</returns>
    internal ISessionFacts OpenSession(SessionInfo info, ISessionTransport transport)
    {
        PostEssential(new Fact.Opened(info, transport));
        return new SessionFactPoster(this, info.Id());
    }

    /// <summary>
    /// The feed is open: the actor starts, the sessions opened so far miss everything before now. It
    /// asks for nothing until the transport's first <see cref="Up"/>, which comes once every session's
    /// channel is bound: a recovery sent before would reach no queue.
    /// </summary>
    /// <remarks>
    /// Once only: a second start does nothing, and so does a start after <see cref="Close()"/>, whose
    /// actor stays closed with its thread never run.
    /// </remarks>
    internal void Start()
    {
        if (Interlocked.CompareExchange(ref _lifecycle, LifecycleRunning, LifecycleNew) != LifecycleNew)
        {
            return;
        }

        try
        {
            // read before the transport opens, so before anything it delivers: what a producer disabled by then
            // sends is dropped after this, however late the actor handles the start
            PostEssential(new Fact.Start(_clock.Stamp()));
            BeforeThreadStart();
            // without the caller's execution context, which the thread would hold for as long as the feed lives
            _thread.UnsafeStart();
        }
        catch
        {
            // no thread, the system refused it say: nobody else would end the actor, and its close would wait for ever
            Interlocked.Exchange(ref _lifecycle, LifecycleClosed);
            Stop();
            CloseMachine();
            End();
            throw;
        }
    }

    /// <summary>
    /// An alive, never dropped but never queued one by one either: it joins its producer's slot, and
    /// the slot is queued once until the actor takes it. A flood of alives costs one slot per producer
    /// of the list; one of a producer the list does not have is counted and dropped.
    /// </summary>
    internal void Alive(long producerId, long generatedAt, long markAt, Stamp received, bool subscribed)
        => Alive(producerId, generatedAt, markAt, received, subscribed, _producers.StateChanges());

    /// <summary>As above, for an alive delivered when the producers' state changes were <paramref name="stateChanges"/>.</summary>
    public void Alive(
        long producerId, long generatedAt, long markAt, Stamp received, bool subscribed, long stateChanges)
    {
        // one essential post, counted from its look at the close until its slot and fact are in:
        // the closing actor waits for it, or takes the points back without it
        Interlocked.Increment(ref _posting);
        try
        {
            if (_closed)
            {
                return;
            }

            BeforeEssentialOffer();
            if (!_producers.IsKnown(producerId))
            {
                long unknown = _counters.IncrementUnknownProducers();
                if (unknown == 1 || unknown % 1_000 == 0)
                {
                    _log.UnknownAlive(producerId, unknown);
                }

                return;
            }

            // as it was delivered, before the machine reads the producer's state: an alive that came while the client
            // had the producer disabled tells its offset alone, however long it waited in the alive dispatcher or
            // here, so it takes no place in the slot of those that come after the enable; one that came before a
            // change counts in its epoch
            long enableEpoch = _producers.EnableEpochAt(producerId, stateChanges);
            bool counts = _producers.EnabledIn(producerId, enableEpoch);
            // one that came while the producer was enabled, and no longer counts after a disable and an enable since,
            // still tells the machine the producer had stopped sending
            bool held = !counts && !subscribed && _producers.MayHaveBeenEnabledAt(producerId, enableEpoch);
            var alive = new AliveSlot.Seen(generatedAt, markAt, received, subscribed, enableEpoch);
            long queued = NoSlot;
            lock (_alivesLock)
            {
                if (!_alives.TryGetValue(producerId, out AliveSlot? slot))
                {
                    slot = new AliveSlot(Interlocked.Increment(ref _slotIds));
                    queued = slot.Id();
                    _alives[producerId] = slot;
                }
                else if (counts)
                {
                    AliveSlot.Seen? first = slot.First();
                    if (first == null || !_producers.EnabledIn(producerId, first.EnableEpoch))
                    {
                        // the first alive that counts, in a slot whose fact was queued for alives of the disabled time
                        // or for alives from before a disable and an enable since, which the machine ignores: those
                        // take no place among the ones after, the first unsubscribed one say, and their offsets are
                        // kept. The slot is handed over in this alive's place in the queue, not in the place of a fact
                        // queued before it, ahead of what was queued between the two; that fact finds another id
                        slot.StartAgain(Interlocked.Increment(ref _slotIds));
                        queued = slot.Id();
                    }
                }

                slot.Add(alive, counts);
                if (held)
                {
                    slot.HoldUnsubscribed(alive);
                }
            }

            if (queued != NoSlot)
            {
                // no second look at the close: counted since the first, the fact is waited for
                _essential.Writer.TryWrite(new Fact.Alives(producerId, queued));
            }
        }
        finally
        {
            Interlocked.Decrement(ref _posting);
            _signal.Set();
        }
    }

    /// <summary>An alive whose stamp is not ahead of the producer's now: its own stamp is its mark.</summary>
    internal void Alive(long producerId, long generatedAt, Stamp received, bool subscribed)
        => Alive(producerId, generatedAt, generatedAt, received, subscribed);

    /// <summary>
    /// The feed has begun to close: from now on the published resume points only go back, so the
    /// sessions it closes next cannot move a point the client persists at shutdown past what one of
    /// them had not processed. The feed tells this before it closes any session.
    /// </summary>
    internal void Closing() => PostEssential(new Fact.Closing());

    /// <summary>The connection is up with every session's channel bound.</summary>
    internal void Up() => PostEssential(new Fact.Connection(true));

    /// <summary>The connection is gone, and every queue with what it held.</summary>
    internal void Down(string reason) => PostEssential(new Fact.Connection(false));

    /// <summary>
    /// Asks for one event's odds, or with <paramref name="stateful"/> its stateful messages, again.
    /// </summary>
    /// <remarks>
    /// The reply completes on a thread of the pool, so what a caller chains to it never runs on the
    /// actor.
    /// </remarks>
    internal Task<EventRecoveryReply> RecoverEvent(long producerId, URN eventId, bool stateful)
    {
        var reply = new TaskCompletionSource<EventRecoveryReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        RecoverEvent(producerId, eventId, stateful, reply);
        return reply.Task;
    }

    /// <summary>
    /// Asks for one event's messages again, answering <paramref name="reply"/>; the caller may cancel it to
    /// leave, which the machine sees as the reply's task being completed.
    /// </summary>
    internal void RecoverEvent(
        long producerId, URN eventId, bool stateful, TaskCompletionSource<EventRecoveryReply> reply)
    {
        if (!Post(_control, new Fact.RecoverEvent(producerId, eventId, stateful, reply)))
        {
            reply.TrySetResult(new EventRecoveryReply.Refused(
                _closed ? "the recovery actor is closed" : "the recovery actor's queue is full"));
        }
    }

    internal RecoveryCounters Counters() => _counters;

    /// <summary>
    /// Where the event recovery with this request id is - pending, completed, failed or timed out -
    /// or null for an id the actor never asked for, or one that ended more than five minutes ago.
    /// Producer recoveries have none. Never waits for the actor.
    /// </summary>
    internal EventRecoveryStatus? RecoveryStatus(long requestId) => _statuses.Get(requestId);

    /// <summary>Whether the actor's thread runs, for a test.</summary>
    internal bool Running() => _thread.IsAlive && !_loopEndedFlag;

    /// <summary>Whether the actor's thread was ever started, for a test.</summary>
    internal bool ThreadStarted() => (_thread.ThreadState & ThreadState.Unstarted) == 0;

    /// <summary>The essential facts waiting, for a test.</summary>
    internal int Queued() => _essential.Reader.Count;

    /// <summary>The facts waiting, of every queue; for the watchdog.</summary>
    internal int Pending()
        => _essential.Reader.Count + _control.Reader.Count + _samples.Reader.Count + Volatile.Read(ref _setAsideCount);

    /// <summary>How many turns the actor has taken.</summary>
    internal long Turns() => Interlocked.Read(ref _turns);

    /// <summary>When the actor last began a turn, on the monotonic clock; 0 before the first.</summary>
    internal long TurnedAt() => Volatile.Read(ref _turnedAt);

    /// <summary>
    /// What ended the actor's thread - the class and message of the exception that escaped its loop -
    /// or null while it runs, and after a <see cref="Close()"/> that ended it as asked: a close is no
    /// failure. Short, on one line; the stack is in the log.
    /// </summary>
    internal string? EndedBy() => _endedBy;

    /// <summary>How many request ids the actor remembers, for a test.</summary>
    internal int IssuedSize() => _issued.Count;

    /// <summary>Whether close() has begun, for a test.</summary>
    internal bool CloseBegun() => _closed;

    /// <summary>Completes when the closing actor first waits for an essential post under way, for a test.</summary>
#pragma warning disable VSTHRD003 // A test awaits the closing actor's signal; the actor's thread completes it, not the caller.
    internal Task PostsAwaitedAsync() => _postsAwaited.Task;
#pragma warning restore VSTHRD003

    /// <summary>How many tasks have not ended, for a test.</summary>
    internal int TrackedTasks()
    {
        lock (_tasksLock)
        {
            return _tasks.Count;
        }
    }

    /// <summary>Sets the signal, so the loop looks again; for a test that moved its clock.</summary>
    internal void Wake() => _signal.Set();

    /// <summary>
    /// A barrier a test awaits: it completes once the loop has done a turn that started after this
    /// call and found nothing waiting, so everything posted before it was handled; at once when the loop
    /// has ended.
    /// </summary>
    internal Task Barrier()
    {
        lock (_barrierLock)
        {
            if (_loopEndedFlag)
            {
                return Task.CompletedTask;
            }

            _barrier ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _barrierRequested = true;
            Task task = _barrier.Task;
            _signal.Set();
            return task;
        }
    }

    /// <summary>Sets the actor closed, completes the lesser queues' writers and wakes the loop.</summary>
    private void Stop()
    {
        _closed = true;
        _control.Writer.TryComplete();
        _samples.Writer.TryComplete();
        _signal.Set();
    }

    /// <summary>
    /// The actor's end: cancels the calls, marks the loop ended and completes the barrier, without
    /// waiting for anything.
    /// </summary>
    private void End()
    {
        try
        {
            _work.CancelAll();
        }
        catch (Exception e)
        {
            LogStopped(e);
        }
        finally
        {
            try
            {
                _loopEndedFlag = true;
                MarkLoopEnded();
            }
            finally
            {
                lock (_barrierLock)
                {
                    _barrier?.TrySetResult();
                    _barrier = null;
                }
            }
        }
    }

    /// <summary>What ended the loop, logged; a logger that throws too must not end the client's process.</summary>
    private void LogStopped(Exception failure)
    {
        try
        {
            _log.ActorStopped(failure);
        }
        catch (Exception)
        {
            // nowhere left to say so: what ended the loop is still told by EndedBy
        }
    }

    private void MarkLoopEnded()
    {
        bool complete;
        lock (_tasksLock)
        {
            _loopEnded = true;
            complete = _tasks.Count == 0;
        }

        if (complete)
        {
            _closeTcs.TrySetResult();
        }
    }

    /// <summary>
    /// Completes a caller's task on the thread pool, never on the actor's thread, so what one caller
    /// chains to its task cannot hold up another's reply, nor the actor. The order in which separate
    /// callers hear their replies is therefore not defined, whatever order the machine handed them over in.
    /// </summary>
    private void Answer(TaskCompletionSource<EventRecoveryReply> reply, EventRecoveryReply answer)
        => TrackTask(Task.Run(() => reply.TrySetResult(answer)));

    private void TrackTask(Task task)
    {
        lock (_tasksLock)
        {
            _tasks.Add(task);
        }

        _ = task.ContinueWith(
            TaskEnded,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void TaskEnded(Task task)
    {
        // read, so a callback that threw as its call was cancelled is not reported as an unobserved exception
        _ = task.Exception;
        bool complete;
        lock (_tasksLock)
        {
            _tasks.Remove(task);
            complete = _loopEnded && _tasks.Count == 0;
        }

        if (complete)
        {
            _closeTcs.TrySetResult();
        }
    }

    /// <summary>A failure in one line: its class and message, the message cut at <see cref="EndedMessageMax"/>.</summary>
    private static string Describe(Exception failure)
    {
        string? message = failure.Message;
        string name = failure.GetType().FullName ?? failure.GetType().Name;
        if (string.IsNullOrWhiteSpace(message))
        {
            return name;
        }

        message = string.Join(" ", message.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (message.Length > EndedMessageMax)
        {
            message = message[..EndedMessageMax] + "...";
        }

        return name + ": " + message;
    }

    /// <summary>
    /// A snapshot complete of a request this feed did not ask for. Another instance of the bookmaker
    /// asked for it, and the broker routes it here too: a feed with no node id binds the completions
    /// of every node, and one with a node id those of its node and, with message interest ALL, of
    /// the instances without one. There can be thousands, and each is expected, not a loss. It is
    /// counted and logged at DEBUG; the first is told at INFO, once, with the way to see fewer.
    /// </summary>
    /// <param name="requestId">The request id the completion names.</param>
    /// <param name="stray">How many there are, this one included.</param>
    private void StrayComplete(long requestId, long stray)
    {
        _log.StrayComplete(requestId, stray);
        if (Interlocked.Exchange(ref _strayTold, 1) == 0)
        {
            if (_nodeId == null)
            {
                _log.StrayToldNoNode(requestId);
            }
            else
            {
                _log.StrayToldWithNode(requestId, _nodeId.Value);
            }
        }
    }

    /// <summary>
    /// Forgets the oldest request id that ended; one still in flight is never forgotten, or its
    /// snapshot complete would be dropped as a stray one. The ids in flight are few, so the scan is
    /// short. Called on the actor's thread, inside the machine.
    /// </summary>
    private void EvictOldestEnded()
    {
        for (LinkedListNode<long>? node = _issuedOrder.First; node != null; node = node.Next)
        {
            if (!_machine.InFlight(node.Value))
            {
                _issuedOrder.Remove(node);
                _issued.TryRemove(node.Value, out _);
                return;
            }
        }
    }
}
