using Discord;
using HambotV2.Connections;
using HambotV2.Scheduling;
using HambotV2.SlashCommands;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.ReminderCommands
{
    /// <summary>
    /// Creates a personal timed reminder; the leading <c>every</c> token instead creates a recurring one — first due after the interval, re-scheduled after each delivery, with a configurable minimum interval and a separate per-user cap. User-scoped, so it works in guild channels and direct messages.
    /// </summary>
    internal sealed class RemindMeCommand : ICommand
    {
        internal const int MaxMessageLength = 500;

        /// <summary>Maximum pending one-shot reminders per user; recurring rows never consume these slots.</summary>
        internal const int MaxPendingReminders = 10;

        internal const string RecurrenceToken = "every";

        private readonly IScheduledDeliverySignal _deliverySignal;
        private readonly ReminderSettings _settings;

        public RemindMeCommand(IScheduledDeliverySignal deliverySignal, ReminderSettings? settings = null)
        {
            _deliverySignal = deliverySignal;
            _settings = settings ?? new ReminderSettings();
        }

        public string Name => "remindme";
        public string Description => "Set a personal reminder the bot sends you as a direct message when it is due";
        public string Usage => "remindme <duration> <message...> | remindme every <duration> <message...> (durations use s/m/h/d/w units, e.g. remindme 1d 12h water the plants, or remindme every 1d take vitamins for a recurring one)";
        public int DefaultPermissionTier => PermissionTier.Everyone;
        public CommandCategory Category => CommandCategory.Reminders;

        /// <summary>Slash surface: the argument line stays free-form so the recurring <c>every</c> form parses exactly as on the text surface.</summary>
        public ApplicationCommandDeclaration? ApplicationCommand =>
            ApplicationCommandDeclaration.FreeForm("The reminder arguments, e.g. 1d 12h water the plants, or every 1d take vitamins for a recurring one");

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            var arguments = CommandArguments.Parse(message.Content);

            bool recurring = string.Equals(arguments.Get(0), RecurrenceToken, StringComparison.OrdinalIgnoreCase);
            int durationIndex = recurring ? 1 : 0;

            if (!ReminderDurationParser.TryParse(arguments, durationIndex, out TimeSpan duration, out int intervalTokens))
            {
                await message.Channel.SendMessageAsync(
                    "I could not read a positive duration from that. Usage: !remindme <duration> <message...> — " +
                    "e.g. !remindme 1d 12h water the plants, or !remindme every 1d take vitamins for a recurring one (units: s, m, h, d, w)");
                return;
            }

            string? reminderMessage = arguments.GetJoined(durationIndex + intervalTokens);
            if (string.IsNullOrWhiteSpace(reminderMessage))
            {
                await message.Channel.SendMessageAsync("A reminder needs a message after the duration. Usage: !remindme <duration> <message...>");
                return;
            }

            if (reminderMessage.Length > MaxMessageLength)
            {
                await message.Channel.SendMessageAsync($"The reminder message must be at most {MaxMessageLength} characters long");
                return;
            }

            ulong ownerId = message.Author.Id;

            if (recurring)
            {
                if (duration < _settings.MinRecurrenceInterval)
                {
                    await message.Channel.SendMessageAsync(
                        $"Recurring reminders need an interval of at least {ReminderIntervalFormat.Format(_settings.MinRecurrenceInterval)}");
                    return;
                }

                // Separate per-user cap on pending recurring reminders: recurring rows never consume one-shot slots, so both caps are counted independently.
                int recurringCount = await context.DbContext.Reminders
                    .CountAsync(reminder => reminder.OwnerDiscordId == ownerId
                        && reminder.RecurrenceInterval != null
                        && reminder.FailedAtUtc == null);
                if (recurringCount >= _settings.MaxRecurring)
                {
                    await message.Channel.SendMessageAsync(
                        $"You already have {_settings.MaxRecurring} recurring reminders — cancel one with !cancelreminder before setting another");
                    return;
                }
            }
            else
            {
                // Per-user cap of pending one-shot reminders; failed rows are not pending, and recurring rows hold their own slots.
                int pendingCount = await context.DbContext.Reminders
                    .CountAsync(reminder => reminder.OwnerDiscordId == ownerId
                        && reminder.RecurrenceInterval == null
                        && reminder.FailedAtUtc == null);
                if (pendingCount >= MaxPendingReminders)
                {
                    await message.Channel.SendMessageAsync(
                        $"You already have {MaxPendingReminders} pending reminders — cancel one with !cancelreminder before setting another");
                    return;
                }
            }

            // Sequential per-user numbering (MAX(Number) + 1 within the owner): cancelling the highest-numbered reminder frees its number and never renumbers the rest; recurring rows keep their number across deliveries because the row persists.
            int nextNumber = (await context.DbContext.Reminders
                .Where(reminder => reminder.OwnerDiscordId == ownerId)
                .MaxAsync(reminder => (int?)reminder.Number) ?? -1) + 1;

            var reminderEntity = new DatabaseContext.Reminder
            {
                OwnerDiscordId = ownerId,
                Number = nextNumber,
                Message = reminderMessage,
                DueAtUtc = message.Timestamp.Add(duration),
                RecurrenceInterval = recurring ? duration : null,
                GuildId = context.GuildId,
                CreatedAt = message.Timestamp.UtcDateTime
            };

            context.DbContext.Reminders.Add(reminderEntity);
            await context.DbContext.SaveChangesAsync();

            // The new reminder may be the earliest pending one: wake the delivery loop so it re-schedules instead of sleeping to the old horizon.
            _deliverySignal.NotifyPendingSetChanged();

            string confirmation = recurring
                ? $"Recurring reminder #{nextNumber} set for {reminderEntity.DueAtUtc:yyyy-MM-dd HH:mm} UTC, repeating every {ReminderIntervalFormat.Format(duration)}: {reminderMessage}"
                : $"Reminder #{nextNumber} set for {reminderEntity.DueAtUtc:yyyy-MM-dd HH:mm} UTC: {reminderMessage}";
            await message.Channel.SendMessageAsync(confirmation);
        }
    }
}
