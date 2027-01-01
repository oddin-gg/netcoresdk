using System.Collections.Concurrent;
using Oddin.OddsFeedSdk.Internal.Amqp;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal sealed partial class RecoveryActor
{
    /// <summary>
    /// The machine's work: requests go to the workers, a reset of a session's channel runs on the
    /// actor's thread. Called on the actor's thread.
    /// </summary>
    private sealed class Work : IOutbox
    {
        /// <summary>
        /// The calls on a worker, by request id: put when the request goes out, taken out by the
        /// worker when its call ends, or by the machine when it stops tracking the request.
        /// </summary>
        private readonly ConcurrentDictionary<long, CancellationTokenSource> _calls = new();

        /// <summary>The check of the credentials still running, or null; guarded by the actor's task lock.</summary>
        private CancellationTokenSource? _check;

        private readonly RecoveryActor _actor;

        internal Work(RecoveryActor actor) => _actor = actor;

        public long LastSuccessAt => _actor._requests.LastSuccessAt;

        public bool Request(IOutbox.Call call)
        {
            // remembered before it goes out, so its snapshot complete, which can only come after, is known
            if (_actor._issued.TryAdd(call.RequestId, call is IOutbox.Call.Event))
            {
                _actor._issuedOrder.AddLast(call.RequestId);
                if (_actor._issuedOrder.Count > _actor._issuedKept)
                {
                    _actor.EvictOldestEnded();
                }
            }

            if (_actor._closed)
            {
                // the facts the actor finishes as it closes: no answer would be taken any more
                return false;
            }

            var cancellation = new CancellationTokenSource();
            _calls[call.RequestId] = cancellation;
            Task task;
            lock (_actor._tasksLock)
            {
                if (_actor._closed)
                {
                    RemoveCall(call.RequestId, cancellation);
                    return false;
                }

                task = Task.Run(() => SendAsync(call, cancellation));
                _actor._tasks.Add(task);
            }

            _ = task.ContinueWith(
                _actor.TaskEnded,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return true;
        }

        public void Cancel(long requestId)
        {
            if (_calls.TryRemove(requestId, out CancellationTokenSource? cancellation))
            {
                // CancelAsync, because Cancel would run the call's callbacks on the actor
                _actor.TrackTask(cancellation.CancelAsync());
            }
        }

        /// <summary>
        /// One who-am-I call on a worker, at most one at a time; it has no request id, so it is in
        /// none of the request sets. A failure is logged and ends there.
        /// </summary>
        public void CheckCredentials()
        {
            lock (_actor._tasksLock)
            {
                if (_actor._closed || _check != null)
                {
                    return;
                }

                var cancellation = new CancellationTokenSource();
                CancellationToken token = cancellation.Token;
                _check = cancellation;
                Task task = Task.Run(() => CheckAsync(token));
                _actor._tasks.Add(task);
                _ = task.ContinueWith(
                    _actor.TaskEnded,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }

        /// <summary>Cancels every call still in flight, as the actor ends.</summary>
        internal void CancelAll()
        {
            var calls = new List<CancellationTokenSource>();
            foreach (var entry in _calls)
            {
                if (_calls.TryRemove(entry.Key, out CancellationTokenSource? cancellation))
                {
                    calls.Add(cancellation);
                }
            }

            foreach (var cancellation in calls)
            {
                _actor.TrackTask(cancellation.CancelAsync());
            }

            CancellationTokenSource? check;
            lock (_actor._tasksLock)
            {
                check = _check;
                _check = null;
            }

            if (check != null)
            {
                _actor.TrackTask(check.CancelAsync());
            }
        }

        /// <summary>On a worker: one who-am-I call; its only result is the time of the last success.</summary>
        private async Task CheckAsync(CancellationToken token)
        {
            Exception? failure = null;
            try
            {
                await _actor._requests.CheckCredentialsAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // cancelled as the actor ends: says nothing
            }
            catch (Exception e)
            {
                failure = e;
            }
            finally
            {
                lock (_actor._tasksLock)
                {
                    _check = null;
                }
            }

            if (failure != null)
            {
                _actor._log.CredentialsCheckFailed(failure);
            }
        }

        /// <summary>
        /// Replaces the channel on the actor's thread, then reports it done, whatever came of it - but
        /// only once the session has an open channel again. The transport's reset returns at once; the
        /// actor looks at the waiting reset now and on every turn until the channel is open again.
        /// </summary>
        public void Reset(int session, long number)
        {
            if (_actor._closed)
            {
                return;
            }

            if (!_actor._transports.TryGetValue(session, out ISessionTransport? transport))
            {
                _actor._log.ResetNoChannel(session);
                _actor.PostEssential(new Fact.ResetDone(session, number, false, 0, 0));
                return;
            }

            long before = 0;
            long droppedBefore;
            try
            {
                before = transport.Epoch();
                droppedBefore = transport.Dropped();
            }
            catch (Exception e)
            {
                _actor._log.ResetReadFailed(session, e);
                _actor.PostEssential(new Fact.ResetDone(session, number, false, before, before));
                return;
            }

            try
            {
                transport.Reset();
            }
            catch (Exception e)
            {
                _actor._log.ResetFailed(session, e);
            }

            _actor._waitingResets.Add(new WaitingReset(session, number, transport, before, droppedBefore));
            _actor.LookWaitingResets();
        }

        public void Reply(TaskCompletionSource<EventRecoveryReply> reply, EventRecoveryReply answer)
            => _actor.Answer(reply, answer);

        /// <summary>On a worker: the call, then its answer back to the actor, whatever came of it.</summary>
        private async Task SendAsync(IOutbox.Call call, CancellationTokenSource cancellation)
        {
            RequestOutcome outcome;
            long at;
            try
            {
                outcome = await _actor._requests.SendAsync(call, cancellation.Token).ConfigureAwait(false);
                at = _actor._clock.MonoMillis();
            }
            catch (Exception e)
            {
                at = _actor._clock.MonoMillis();
                outcome = new RequestOutcome.Failed(null, e.Message);
            }
            finally
            {
                RemoveCall(call.RequestId, cancellation);
            }

            _actor.PostEssential(call is IOutbox.Call.Event
                ? new Fact.EventAnswered(call.RequestId, outcome)
                : new Fact.Answered(call.ProducerId, call.RequestId, outcome, at));
        }

        private void RemoveCall(long requestId, CancellationTokenSource cancellation)
        {
            ((ICollection<KeyValuePair<long, CancellationTokenSource>>)_calls).Remove(
                new KeyValuePair<long, CancellationTokenSource>(requestId, cancellation));
        }
    }
}
