using Discord;
using HambotV2.Connections;

namespace HambotV2.Commands.AssistCommands
{
    /// <summary>
    /// Daily digest opt-in (FR-238): <c>!assistdigest on [hour]</c> enables the morning briefing DM
    /// (upcoming reminders, active watch tasks, one memory observation), <c>!assistdigest off</c>
    /// disables it, no args shows the status. Tier 0, DM-usable.
    /// </summary>
    internal sealed class AssistDigestCommand : ICommand
    {
        public string Name => "assistdigest";
        public string Description => "Shows or sets your assist's daily digest opt-in";
        public string Usage => "assistdigest [on [hour]|off]";
        public int DefaultPermissionTier => PermissionTier.Everyone;
        public CommandCategory Category => CommandCategory.Llm;

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            ulong userId = message.Author.Id;
            var arguments = CommandArguments.Parse(message.Content);
            var setting = await context.DbContext.AssistUserSettings.FindAsync([userId]);

            if (arguments.Count == 0)
            {
                await message.Channel.SendMessageAsync(setting?.DailyDigestEnabled == true
                    ? $"Daily digest is ON (at {setting.DailyDigestHourUtc?.ToString() ?? "the default"} UTC)."
                    : "Daily digest is OFF.");
                return;
            }

            if (!arguments.TryGetString(0, out string action))
            {
                await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            if (action == "off")
            {
                if (setting is not null)
                {
                    setting.DailyDigestEnabled = false;
                    await context.DbContext.SaveChangesAsync();
                }
                await message.Channel.SendMessageAsync("Daily digest disabled.");
                return;
            }

            if (action != "on")
            {
                await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            int? hour = null;
            if (arguments.Count > 1)
            {
                if (!arguments.TryGetInt(1, out int parsedHour) || parsedHour < 0 || parsedHour > 23)
                {
                    await message.Channel.SendMessageAsync("Hour must be 0-23 (UTC).");
                    return;
                }
                hour = parsedHour;
            }

            if (setting is null)
            {
                setting = new DatabaseContext.AssistUserSetting { DiscordId = userId };
                context.DbContext.AssistUserSettings.Add(setting);
            }
            setting.DailyDigestEnabled = true;
            setting.DailyDigestHourUtc = hour;
            await context.DbContext.SaveChangesAsync();

            await message.Channel.SendMessageAsync($"Daily digest enabled{(hour is null ? "" : $" at {hour}:00 UTC")}.");
        }
    }
}
