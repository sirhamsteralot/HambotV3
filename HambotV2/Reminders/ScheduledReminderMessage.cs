using HambotV2.Scheduling;

namespace HambotV2.Reminders
{
    /// <summary>
    /// A pending reminder for the scheduled-message engine: (owner, number) identifies the stored row, the owner is the DM recipient, the text is delivered verbatim; a non-null <see cref="RecurrenceInterval"/> re-schedules after delivery instead of deleting.
    /// </summary>
    internal sealed record ScheduledReminderMessage(
        ulong OwnerDiscordId,
        int Number,
        string Message,
        TimeSpan? RecurrenceInterval = null) : IScheduledMessage
    {
        public string LogIdentity => $"reminder #{Number} of user {OwnerDiscordId}";
    }
}
