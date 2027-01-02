namespace Oddin.OddsFeedSdk.Internal.Amqp;

/// <summary>The transport's channel steps: opening, retiring, closing and reopening one channel.</summary>
internal sealed partial class BrokerTransport
{
    private async Task OpenInitialChannelAsync(
        ChannelEntry entry,
        ConnectionState state,
        CancellationToken token,
        CancellationToken callerToken)
    {
        while (true)
        {
            await CloseRetiredLinksAsync(entry, state).ConfigureAwait(false);
            if (IsClosed)
                throw ClosedAsOpened();
            token.ThrowIfCancellationRequested();
            if (IsClosedForGood(entry))
                return;
            if (state.Lost)
                throw ConnectionLossException(state);
            long epoch = BeginOpen(entry);
            if (epoch == 0)
                return;
            OpenOutcome outcome = await OpenChannelAsync(entry, epoch, connectOpen: true, state, token, callerToken)
                .ConfigureAwait(false);
            switch (outcome.Kind)
            {
                case OpenKind.Opened:
                    return;
                case OpenKind.EpochMoved:
                    if (IsClosedForGood(entry))
                        return;
                    continue;
                case OpenKind.Closed:
                    throw ClosedAsOpened();
                case OpenKind.Cancelled:
                    throw new OperationCanceledException(token);
                case OpenKind.ConnectionLost:
                    throw ConnectionLossException(state);
                case OpenKind.Failed:
                    throw outcome.Error ?? new BrokerException(
                        new BrokerFailure(Failure.Network, 0, "the channel could not be opened", null),
                        timedOut: false,
                        connectionLost: false);
                default:
                    throw new InvalidOperationException("unknown open outcome");
            }
        }
    }

    private static bool IsClosedForGood(ChannelEntry entry)
    {
        lock (entry.Gate)
            return entry.ClosedForGood;
    }

    /// <summary>
    /// The epoch of the next attempt to open the channel: a new one, with the older deliveries taken
    /// out, unless a reset moved it and no link has used that epoch yet. 0 when the channel is closed
    /// for good.
    /// </summary>
    private static long BeginOpen(ChannelEntry entry)
    {
        lock (entry.Gate)
        {
            if (entry.ClosedForGood)
                return 0;
            if (entry.Epoch == 0)
            {
                entry.Epoch = 1;
                entry.Queue.RemoveEpochsBefore(1);
            }
            else if (!(entry.EpochMovedByReset && !entry.EpochUsed))
            {
                long next = entry.Epoch + 1;
                entry.Queue.RemoveEpochsBefore(next);
                entry.Epoch = next;
            }

            entry.EpochMovedByReset = false;
            entry.EpochUsed = true;
            entry.OpenWanted = false;
            entry.DueAtMono = 0;
            return entry.Epoch;
        }
    }

    /// <summary>
    /// Opens the channel of one epoch: every step in <see cref="RunOpenStepsAsync"/>, every way it ends
    /// early in <see cref="FinishOpenAsync"/>.
    /// </summary>
    private async Task<OpenOutcome> OpenChannelAsync(
        ChannelEntry entry,
        long epoch,
        bool connectOpen,
        ConnectionState state,
        CancellationToken token,
        CancellationToken callerToken)
    {
        IBrokerConnection? connection = state.Connection;
        if (connection is null)
            return new OpenOutcome(OpenKind.ConnectionLost);
        var link = new BrokerLink(epoch, entry, _clock, _settings.MaxMessageSize, this, state);
        Exception? failure = null;
        try
        {
            if (await RunOpenStepsAsync(connection, entry, link, state, token, callerToken).ConfigureAwait(false))
            {
                // The consume was answered. In a connect open a connection lost since then is up, then down.
                OpenKind? since = StopReason(entry, link, state, token, callerToken)?.Kind;
                if ((since is null || (connectOpen && since == OpenKind.ConnectionLost))
                    && TryCompleteOpen(entry, link, connectOpen))
                    return new OpenOutcome(OpenKind.Opened);
            }
        }
        catch (Exception exception)
        {
            failure = exception;
            if (exception is BrokerException { ConnectionLost: true } broker)
                state.ReportLost(broker.Failure);
        }

        OpenOutcome? stopped = StopReason(entry, link, state, token, callerToken);
        // Without a reason and without a failure the link could not be published: its epoch is over.
        OpenOutcome outcome = stopped
            ?? (failure is null
                ? new OpenOutcome(OpenKind.EpochMoved)
                : new OpenOutcome(OpenKind.Failed, failure));
        return await FinishOpenAsync(entry, link, connectOpen, state, outcome).ConfigureAwait(false);
    }

    /// <summary>
    /// The broker's steps, in order: true once the consume was answered, false when the link is no longer
    /// wanted after an earlier one.
    /// </summary>
    private async Task<bool> RunOpenStepsAsync(
        IBrokerConnection connection,
        ChannelEntry entry,
        BrokerLink link,
        ConnectionState state,
        CancellationToken token,
        CancellationToken callerToken)
    {
        bool Stopped() => StopReason(entry, link, state, token, callerToken) is not null;

        if (Stopped())
            return false;
        IBrokerChannel channel = await connection.OpenChannelAsync(link, token).ConfigureAwait(false);
        link.SetChannel(channel);
        if (Stopped())
            return false;

        string? orphan;
        lock (entry.Gate)
            orphan = entry.OrphanQueue;
        if (orphan is not null)
        {
            await channel.DeleteQueueAsync(orphan, token).ConfigureAwait(false);
            lock (entry.Gate)
                entry.OrphanQueue = null;
            if (Stopped())
                return false;
        }

        string queue = await channel.DeclareQueueAsync(token).ConfigureAwait(false);
        lock (entry.Gate)
            entry.OrphanQueue = queue;
        if (Stopped())
            return false;

        foreach (string key in entry.Bindings)
        {
            await channel.BindQueueAsync(queue, _exchange, key, token).ConfigureAwait(false);
            if (Stopped())
                return false;
        }

        if (entry.IsSession)
        {
            await channel.QosAsync((ushort)_settings.Prefetch, token).ConfigureAwait(false);
            if (Stopped())
                return false;
        }

        // The link is current before the consume: a delivery may come before the broker's answer to it.
        lock (entry.Gate)
        {
            if (entry.Epoch != link.Epoch || entry.ClosedForGood || !link.TryPublish())
                return false;
            entry.Current = link;
        }

        await channel.ConsumeAsync(queue, autoAck: !entry.IsSession, token).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Marks the link open and tells it, in one step with the check that no reset and no close replaced it:
    /// false then, and a loss that was told waits for the link that does open.
    /// </summary>
    private bool TryCompleteOpen(ChannelEntry entry, BrokerLink link, bool connectOpen)
    {
        bool tell;
        lock (entry.Gate)
        {
            if (!ReferenceEquals(entry.Current, link))
                return false;
            link.MarkConsumed();
            entry.OrphanQueue = null;
            entry.FailedReopens = 0;
            entry.StreakOn = null;
            tell = entry.IsSession && (connectOpen || entry.LossTold);
            entry.LossTold = false;
        }

        if (tell)
            TellEvent("reopened", () => entry.Events!.Reopened(link.Epoch));
        return true;
    }

    /// <summary>
    /// Deletes the queue a session closed for good declared and never consumed: without a consumer the
    /// broker would fill it for as long as the connection lasts. One try, on a channel of its own, which
    /// the loop closes as it does a replaced one; the connection's end is what is left when it fails.
    /// </summary>
    private async Task DeleteOrphanOfClosedAsync(
        ChannelEntry entry,
        string orphan,
        ConnectionState state,
        CancellationToken token)
    {
        IBrokerConnection? connection = state.Connection;
        if (connection is null)
            return;
        var link = new BrokerLink(Epoch(entry), entry, _clock, _settings.MaxMessageSize, this, state);
        link.Retire();
        try
        {
            IBrokerChannel channel = await connection.OpenChannelAsync(link, token).ConfigureAwait(false);
            link.SetChannel(channel);
            await channel.DeleteQueueAsync(orphan, token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (exception is BrokerException { ConnectionLost: true } broker)
                state.ReportLost(broker.Failure);
        }

        lock (entry.Gate)
            entry.Retired.Add(link);
    }

    /// <summary>Takes a link that did not open away and, while the connection lives, closes its channel.</summary>
    private async Task<OpenOutcome> FinishOpenAsync(
        ChannelEntry entry,
        BrokerLink link,
        bool connectOpen,
        ConnectionState state,
        OpenOutcome outcome)
    {
        bool connectionEnds = outcome.Kind is OpenKind.Closed or OpenKind.Cancelled or OpenKind.ConnectionLost;
        lock (entry.Gate)
        {
            if (ReferenceEquals(entry.Current, link))
                entry.Current = null;
            link.Retire();
            if (!entry.Retired.Contains(link))
                entry.Retired.Add(link);
        }

        if (link.WasPublished && link.IsLost && !connectOpen && entry.IsSession && !connectionEnds)
            TellLostIfNeeded(entry, link);
        if (connectionEnds)
            return outcome;

        await link.CloseAsync(_settings.StepLimit, _clock.Wall(), state.InterruptCts.Token).ConfigureAwait(false);
        if (!state.InterruptCts.IsCancellationRequested)
        {
            lock (entry.Gate)
                entry.Retired.Remove(link);
        }

        return outcome;
    }

    /// <summary>Why the link is not to be opened on, the widest reason first; null while it is.</summary>
    private OpenOutcome? StopReason(
        ChannelEntry entry,
        BrokerLink link,
        ConnectionState state,
        CancellationToken token,
        CancellationToken callerToken)
    {
        if (IsClosed)
            return new OpenOutcome(OpenKind.Closed);
        if (IsCancelled(token, callerToken))
            return new OpenOutcome(OpenKind.Cancelled);
        if (state.Lost)
            return new OpenOutcome(OpenKind.ConnectionLost);
        if (IsEpochMoved(entry, link))
            return new OpenOutcome(OpenKind.EpochMoved);
        if (link.IsLost)
            return new OpenOutcome(OpenKind.Failed, LinkLostException(link));
        return null;
    }

    private bool IsCancelled(CancellationToken token, CancellationToken callerToken)
    {
        if (token.IsCancellationRequested)
            return true;
        lock (_gate)
            return !_openCommitted && (callerToken.IsCancellationRequested || _callerCancelled);
    }

    private bool TryCommitOpen(CancellationToken callerToken)
    {
        lock (_gate)
        {
            if (_closed || _callerCancelled || callerToken.IsCancellationRequested)
                return false;
            _openCommitted = true;
            return true;
        }
    }

    private static bool IsEpochMoved(ChannelEntry entry, BrokerLink link)
    {
        lock (entry.Gate)
            return entry.Epoch != link.Epoch || entry.ClosedForGood || link.IsRetired;
    }

    private static BrokerException LinkLostException(BrokerLink link)
    {
        BrokerFailure failure = link.Loss
            ?? new BrokerFailure(Failure.Network, 0, "the channel was lost", null);
        return new BrokerException(failure, timedOut: false, connectionLost: false);
    }

    private async Task<bool> DoOneStepAsync(ConnectionState state, CancellationToken token)
    {
        if (IsClosed || state.Lost || token.IsCancellationRequested)
            return true;

        foreach (ChannelEntry entry in AllEntries())
        {
            if (IsClosed || state.Lost || token.IsCancellationRequested)
                return true;
            if (HandleLostLink(entry, state))
                return true;
        }

        foreach (ChannelEntry entry in AllEntries())
        {
            if (IsClosed || state.Lost || token.IsCancellationRequested)
                return true;
            if (await CloseOneRetiredAsync(entry, state).ConfigureAwait(false))
                return true;
        }

        foreach (ChannelEntry entry in _sessions)
        {
            if (IsClosed || state.Lost || token.IsCancellationRequested)
                return true;
            if (await DeleteOrphanIfAnyAsync(entry, state, token).ConfigureAwait(false))
                return true;
        }

        ChannelEntry? due = EarliestDueEntry();
        if (due is not null)
        {
            if (IsClosed || state.Lost || token.IsCancellationRequested)
                return true;
            await OpenDueAsync(due, state, token).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    /// <summary>
    /// A current link the broker or the network lost on a live connection: tell the session of the loss
    /// once, retire the link, and make the channel due for a new one after the backoff.
    /// </summary>
    private bool HandleLostLink(ChannelEntry entry, ConnectionState state)
    {
        BrokerLink lost;
        lock (entry.Gate)
        {
            if (entry.Current is not { IsLost: true } current)
                return false;
            lost = current;
            entry.Current = null;
            lost.Retire();
            if (!entry.Retired.Contains(lost))
                entry.Retired.Add(lost);
            entry.OpenWanted = true;
            entry.DueAtMono = _clock.MonoMillis() + BackoffMillis((int)entry.FailedReopens + 1);
        }

        if (entry.IsSession && !state.Lost && !IsClosed)
            TellLostIfNeeded(entry, lost);
        return true;
    }

    private async Task<bool> CloseOneRetiredAsync(ChannelEntry entry, ConnectionState state)
    {
        BrokerLink? link;
        lock (entry.Gate)
            link = entry.Retired.Count > 0 ? entry.Retired[0] : null;
        if (link is null)
            return false;
        if (entry.IsSession && link.IsLost && !link.LossTold && !state.Lost && !IsClosed)
            TellLostIfNeeded(entry, link);
        await link.CloseAsync(_settings.StepLimit, _clock.Wall(), state.InterruptCts.Token).ConfigureAwait(false);
        if (state.InterruptCts.IsCancellationRequested)
            return true;
        lock (entry.Gate)
            entry.Retired.Remove(link);
        return true;
    }

    private async Task<bool> DeleteOrphanIfAnyAsync(ChannelEntry entry, ConnectionState state, CancellationToken token)
    {
        string? orphan;
        lock (entry.Gate)
        {
            if (!entry.ClosedForGood || entry.OrphanQueue is null)
                return false;
            orphan = entry.OrphanQueue;
            entry.OrphanQueue = null;
        }

        if (!IsClosed && !state.Lost && !token.IsCancellationRequested)
            await DeleteOrphanOfClosedAsync(entry, orphan, state, token).ConfigureAwait(false);
        return true;
    }

    private ChannelEntry? EarliestDueEntry()
    {
        long now = _clock.MonoMillis();
        ChannelEntry? best = null;
        long bestDue = long.MaxValue;
        foreach (ChannelEntry entry in AllEntries())
        {
            lock (entry.Gate)
            {
                if (entry.OpenWanted && entry.Current is null && !entry.ClosedForGood && entry.Epoch > 0
                    && entry.Retired.Count == 0 && entry.DueAtMono <= now)
                {
                    if (entry.DueAtMono < bestDue)
                    {
                        bestDue = entry.DueAtMono;
                        best = entry;
                    }
                }
            }
        }

        return best;
    }

    private async Task OpenDueAsync(ChannelEntry entry, ConnectionState state, CancellationToken token)
    {
        long epoch;
        lock (entry.Gate)
        {
            if (!entry.OpenWanted || entry.Current is not null || entry.ClosedForGood || entry.Epoch == 0
                || entry.Retired.Count > 0 || entry.DueAtMono > _clock.MonoMillis())
            {
                return;
            }
        }

        epoch = BeginOpen(entry);
        if (epoch == 0)
            return;
        OpenOutcome outcome = await OpenChannelAsync(entry, epoch, connectOpen: false, state, token, CancellationToken.None)
            .ConfigureAwait(false);
        switch (outcome.Kind)
        {
            case OpenKind.Opened:
            case OpenKind.EpochMoved:
            case OpenKind.Closed:
            case OpenKind.Cancelled:
            case OpenKind.ConnectionLost:
                break;
            case OpenKind.Failed:
                if (!state.Lost && !IsClosed)
                    RecordReopenFailure(entry, state, outcome.Error, epoch);
                break;
            default:
                throw new InvalidOperationException("unknown open outcome");
        }
    }

    /// <summary>A reopen that failed on a live connection: counted, logged, and tried again with backoff.</summary>
    private void RecordReopenFailure(ChannelEntry entry, ConnectionState state, Exception? error, long epoch)
    {
        long now = _clock.MonoMillis();
        string failure = DescribeFailure(error);
        lock (entry.Gate)
        {
            entry.FailedReopens++;
            entry.Refusals++;
            if (entry.StreakCount == 0 || !ReferenceEquals(entry.StreakOn, state))
            {
                entry.StreakCount = 1;
                entry.StreakSinceMono = now;
            }
            else
            {
                entry.StreakCount++;
            }

            entry.StreakOn = state;
            entry.StreakLast = failure;
            // a reset while this attempt ran made the channel due at once; it keeps that
            bool resetMeanwhile = entry.Epoch != epoch || entry.OpenWanted;
            entry.OpenWanted = true;
            if (!resetMeanwhile)
                entry.DueAtMono = now + BackoffMillis((int)entry.FailedReopens + 1);
        }

        string which = entry.IsSession ? "a session's channel" : "the SDK's alive channel";
        string why = _mask.Text(error?.Message ?? "the channel could not be opened");
        if (_reopenFailures.DueEvery(_clock.MonoMillis(), ReopenFailureInterval))
            _log.ReopenFailedWarning(which, why);
        else
            _log.ReopenFailedDebug(which, why);
    }

    private string DescribeFailure(Exception? error)
    {
        if (error is null)
            return "the channel could not be opened";
        string type = error.GetType().FullName ?? error.GetType().Name;
        return _mask.Text(type + ": " + error.Message);
    }

    private async Task CloseRetiredLinksAsync(ChannelEntry entry, ConnectionState state)
    {
        while (true)
        {
            BrokerLink? link;
            lock (entry.Gate)
                link = entry.Retired.Count > 0 ? entry.Retired[0] : null;
            if (link is null)
                return;
            if (IsClosed || state.Lost)
                return;
            await link.CloseAsync(_settings.StepLimit, _clock.Wall(), state.InterruptCts.Token).ConfigureAwait(false);
            if (state.InterruptCts.IsCancellationRequested)
                return;
            lock (entry.Gate)
                entry.Retired.Remove(link);
        }
    }

    private void TellLostIfNeeded(ChannelEntry entry, BrokerLink link)
    {
        if (link.LossTold || IsClosed || link.ConnectionState.Lost)
            return;
        lock (entry.Gate)
        {
            if (entry.ClosedForGood)
                return;
            entry.LossTold = true;
        }

        link.LossTold = true;
        if (entry.Events is not null)
            TellEvent("lost", () => entry.Events.Lost(link.Epoch));
    }

    /// <summary>
    /// Ends a connection and everything on it, and notes how its close ended. Once it is torn down, a second
    /// call changes nothing. While reconnecting, a close or a dispose that did not end is logged at warning;
    /// its report is kept for the transport's close only when the transport is closed by then.
    /// </summary>
    private async Task TeardownAsync(ConnectionState? state, bool reconnecting)
    {
        var links = new List<BrokerLink>();
        RetireLinks(_alive, links);
        foreach (ChannelEntry entry in _sessions)
            RetireLinks(entry, links);

        TimeProvider time = _clock.Wall();
        long started = time.GetTimestamp();
        foreach (BrokerLink link in links)
        {
            TimeSpan remaining = _settings.CloseGrace - time.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
                break;
            await link.WaitForAcksAsync(remaining, time).ConfigureAwait(false);
        }

        foreach (BrokerLink link in links)
            link.CancelAcks();

        ConnectionState.Cancel(state?.InterruptCts);
        IBrokerConnection? connection = state?.Connection;
        state?.MarkDisconnected();

        if (connection is not null)
        {
            CloseReport report = await connection.CloseAsync().ConfigureAwait(false);
            state?.ClearConnection(connection);
            var closeReport = new TransportCloseReport(
                LoopEnded: true,
                CloseEnded: report.CloseEnded,
                DisposeEnded: report.DisposeEnded);
            // A close that began by now waited for this connection; a later one did not.
            _closeReport = IsClosed ? closeReport : TransportCloseReport.Ended;
            if (reconnecting && closeReport.NotEnded is { } notEnded)
                _log.ConnectionDidNotEndWhileReconnecting(notEnded);
        }

        ForgetWhatTheConnectionHeld();
    }

    private static void RetireLinks(ChannelEntry entry, List<BrokerLink> links)
    {
        lock (entry.Gate)
        {
            if (entry.Current is { } current)
            {
                entry.Current = null;
                current.Retire();
                if (!entry.Retired.Contains(current))
                    entry.Retired.Add(current);
            }

            foreach (BrokerLink link in entry.Retired)
            {
                link.Retire();
                if (!links.Contains(link))
                    links.Add(link);
            }

            entry.OpenWanted = false;
        }
    }

    /// <summary>
    /// The links and the queues of a connection end with it. A queue left over must not be deleted from the
    /// next one: the broker may still hold it for the old connection, and refuses that.
    /// </summary>
    private void ForgetWhatTheConnectionHeld()
    {
        foreach (ChannelEntry entry in AllEntries())
        {
            lock (entry.Gate)
            {
                entry.Retired.Clear();
                entry.OrphanQueue = null;
            }
        }
    }
}
