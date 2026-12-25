namespace HambotV2.Scheduling
{
    /// <summary>Persistence behind the delivery engine for one message kind; implementations own their database access (fresh scopes per operation — never a held DbContext) and their outcome semantics.</summary>
    internal interface IScheduledMessageSource<TMessage> where TMessage : IScheduledMessage
    {
        Task<DateTimeOffset?> GetEarliestDueTimeAsync(CancellationToken cancellationToken);

        /// <summary>Every message due at or before <paramref name="now"/>, earliest first.</summary>
        Task<IReadOnlyList<TMessage>> GetDueMessagesAsync(DateTimeOffset now, CancellationToken cancellationToken);

        Task RecordDeliveredAsync(TMessage message, CancellationToken cancellationToken);

        Task RecordFailedAsync(TMessage message, DateTimeOffset failedAtUtc, CancellationToken cancellationToken);
    }
}
