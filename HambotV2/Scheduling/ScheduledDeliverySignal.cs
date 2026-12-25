namespace HambotV2.Scheduling
{
    /// <summary>
    /// Wake-up coordination between scheduled-message commands and the delivery loops: one shared singleton; a notification wakes every loop, and each cheaply re-checks its own pending set.
    /// </summary>
    internal interface IScheduledDeliverySignal
    {
        /// <summary>Safe to call at any time, even while nobody waits — a signal nobody observes is simply discarded.</summary>
        void NotifyPendingSetChanged();

        /// <summary>
        /// Completes on the next change notification (or throws on cancellation); the loop snapshots it before reading the pending set, so a change committed right after the read still wakes its wait — no missed wake-ups.
        /// </summary>
        Task WaitForPendingSetChangeAsync(CancellationToken cancellationToken);
    }

    /// <summary>
    /// One replaceable <see cref="TaskCompletionSource"/> per change, so every waiter is released exactly once and a notification issued while the previous wake-up is still being processed lands on a fresh signal instead of vanishing.
    /// </summary>
    internal sealed class ScheduledDeliverySignal : IScheduledDeliverySignal
    {
        private volatile TaskCompletionSource _pendingSetChanged = CreateSignal();

        public void NotifyPendingSetChanged()
        {
            Interlocked.Exchange(ref _pendingSetChanged, CreateSignal()).TrySetResult();
        }

        public Task WaitForPendingSetChangeAsync(CancellationToken cancellationToken)
        {
            return _pendingSetChanged.Task.WaitAsync(cancellationToken);
        }

        private static TaskCompletionSource CreateSignal()
        {
            return new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
