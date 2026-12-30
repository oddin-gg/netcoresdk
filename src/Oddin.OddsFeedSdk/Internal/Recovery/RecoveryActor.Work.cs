using System.Collections.Concurrent;

namespace Oddin.OddsFeedSdk.Internal.Recovery;

internal sealed partial class RecoveryActor
{
    /// <summary>The machine's work, handed to the workers. Called on the actor's thread.</summary>
    private sealed class Work : IOutbox
    {
        /// <summary>
        /// The calls on a worker, by request id: put when the request goes out, taken out by the
        /// worker when its call ends, or by the machine when it stops tracking the request.
        /// </summary>
        private readonly ConcurrentDictionary<long, CancellationTokenSource> _calls = new();

        private readonly RecoveryActor _actor;

        internal Work(RecoveryActor actor) => _actor = actor;

        public void Request(IOutbox.Call call)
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
                return;
            }

            var cancellation = new CancellationTokenSource();
            _calls[call.RequestId] = cancellation;
            Task task;
            lock (_actor._tasksLock)
            {
                if (_actor._closed)
                {
                    RemoveCall(call.RequestId, cancellation);
                    return;
                }

                task = Task.Run(() => SendAsync(call, cancellation));
                _actor._tasks.Add(task);
            }

            _ = task.ContinueWith(
                _actor.TaskEnded,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        public void Cancel(long requestId)
        {
            if (_calls.TryRemove(requestId, out CancellationTokenSource? cancellation))
            {
                // CancelAsync, because Cancel would run the call's callbacks on the actor
                _actor.TrackTask(cancellation.CancelAsync());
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
        }

        /// <summary>
        /// Replaces the channel on a worker, then reports it done, whatever came of it - but only once
        /// the session has an open channel again.
        /// </summary>
        public void Reset(int session, long number)
        {
            // later (recovery-6): replace the session's channel on a worker and report ResetDone
            throw new NotImplementedException("the safety net's resets are not written yet");
        }

        public void Reply(TaskCompletionSource<long?> reply, long? requestId)
            => Replies.Complete(reply, requestId);

        public void Fail(TaskCompletionSource<long?> reply, Exception failure)
            => Replies.Fail(reply, failure);

        /// <summary>On a worker: the call, then its answer back to the actor, whatever came of it.</summary>
        private async Task SendAsync(IOutbox.Call call, CancellationTokenSource cancellation)
        {
            RequestOutcome outcome;
            try
            {
                outcome = await _actor._requests.SendAsync(call, cancellation.Token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                outcome = new RequestOutcome.Failed(null, e.Message);
            }
            finally
            {
                RemoveCall(call.RequestId, cancellation);
            }

            _actor.PostEssential(new Fact.Answered(call.RequestId, outcome));
        }

        private void RemoveCall(long requestId, CancellationTokenSource cancellation)
        {
            ((ICollection<KeyValuePair<long, CancellationTokenSource>>)_calls).Remove(
                new KeyValuePair<long, CancellationTokenSource>(requestId, cancellation));
        }
    }

    /// <summary>
    /// Completes callers' tasks each on a thread of its own, never on the actor's, so what one
    /// caller chains to its task cannot hold up another's reply, nor the actor. The order in which
    /// separate callers hear their replies is therefore not defined, whatever order the machine
    /// handed them over in.
    /// </summary>
    private static class Replies
    {
        internal static void Complete(TaskCompletionSource<long?> reply, long? requestId)
            => Start(() => reply.TrySetResult(requestId));

        internal static void Fail(TaskCompletionSource<long?> reply, Exception failure)
            => Start(() => reply.TrySetException(failure));

        private static void Start(Action complete)
        {
            var thread = new Thread(() => complete())
            {
                IsBackground = true,
                Name = "oddsfeed-recovery-reply"
            };
            // the caller's context is not this thread's: a continuation brings its own
            thread.UnsafeStart();
        }
    }
}
