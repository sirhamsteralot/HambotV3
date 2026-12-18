using Discord;
using HambotV2.Connections;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.DotCommands
{
    /// <summary>
    /// The personal dot opt-in (FR-232): <c>!dot on</c> enables the dot in the invoker's DMs,
    /// <c>!dot off</c> disables it, no args shows the status. Only allowed users (FR-231) can
    /// opt in; non-allowed users get a refusal. <c>!dot this &lt;description&gt;</c> (guild or DM)
    /// delegates a task to the dot — when used as a reply, the replied-to message content is
    /// included. Tier 0, DM-usable.
    /// </summary>
    internal sealed class DotCommand : ICommand
    {
        public string Name => "dot";
        public string Description => "Shows or sets your personal dot opt-in, or delegates a task to it";
        public string Usage => "dot [on|off|status|this <description>|crossguild on|off]";
        public int DefaultPermissionTier => PermissionTier.Everyone;
        public CommandCategory Category => CommandCategory.Llm;

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            ulong userId = message.Author.Id;

            bool allowed = await context.DbContext.DotAllowedUsers.AnyAsync(row => row.DiscordId == userId);
            var setting = await context.DbContext.DotUserSettings.FindAsync([userId]);

            var arguments = CommandArguments.Parse(message.Content);
            string? action = arguments.Get(0);

            if (action is null || action == "status")
            {
                if (!allowed)
                {
                    await message.Channel.SendMessageAsync("You do not have access to a personal dot. Ask the bot owner for access.");
                    return;
                }
                await message.Channel.SendMessageAsync(setting?.Enabled == true
                    ? "Your personal dot is ON — every message in this DM is a conversation with your dot."
                    : "Your personal dot is OFF — send !dot on to enable it.");
                return;
            }

            if (action == "this")
            {
                if (!allowed)
                {
                    await message.Channel.SendMessageAsync("You do not have access to a personal dot. Ask the bot owner for access (!dotallow).");
                    return;
                }

                string? description = arguments.GetJoined(1);
                // If this is a reply, include the replied-to message content.
                if (message is IUserMessage userMessage && userMessage.ReferencedMessage is not null)
                {
                    string referenced = userMessage.ReferencedMessage.Content;
                    description = string.IsNullOrWhiteSpace(description)
                        ? $"Follow up on: {referenced}"
                        : $"{description} (re: {referenced})";
                }

                if (string.IsNullOrWhiteSpace(description))
                {
                    await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                    return;
                }

                var task = new DatabaseContext.DotWatchTask
                {
                    DiscordId = userId,
                    Description = description.Length > 500 ? description[..500] : description,
                    Kind = "followup",
                    CreatedAtUtc = DateTimeOffset.UtcNow
                };
                context.DbContext.DotWatchTasks.Add(task);
                await context.DbContext.SaveChangesAsync();

                await message.Channel.SendMessageAsync($"Task #{task.Id} delegated to your dot: {task.Description}");
                return;
            }

            if (action == "crossguild")
            {
                if (!allowed)
                {
                    await message.Channel.SendMessageAsync("You do not have access to a personal dot. Ask the bot owner for access (!dotallow).");
                    return;
                }

                string? subAction = arguments.Get(1);
                if (subAction is null)
                {
                    await message.Channel.SendMessageAsync(setting?.CrossGuildAware == true
                        ? "Cross-guild awareness is ON — your dot can see your recent messages in mutual servers."
                        : "Cross-guild awareness is OFF — your dot only sees this DM conversation.");
                    return;
                }

                if (subAction != "on" && subAction != "off")
                {
                    await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                    return;
                }

                if (setting is null)
                {
                    setting = new DatabaseContext.DotUserSetting { DiscordId = userId };
                    context.DbContext.DotUserSettings.Add(setting);
                }
                setting.CrossGuildAware = subAction == "on";
                await context.DbContext.SaveChangesAsync();

                await message.Channel.SendMessageAsync(subAction == "on"
                    ? "Cross-guild awareness ON — your dot can now see your recent messages in mutual servers for context."
                    : "Cross-guild awareness OFF — your dot only sees this DM conversation.");
                return;
            }

            if (action != "on" && action != "off")
            {
                await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            if (!allowed)
            {
                await message.Channel.SendMessageAsync("You do not have access to a personal dot. Ask the bot owner for access (!dotallow).");
                return;
            }

            if (setting is null)
            {
                setting = new DatabaseContext.DotUserSetting { DiscordId = userId };
                context.DbContext.DotUserSettings.Add(setting);
            }
            setting.Enabled = action == "on";
            await context.DbContext.SaveChangesAsync();

            await message.Channel.SendMessageAsync(action == "on"
                ? "Your personal dot is now ON — every message in this DM (without the ! prefix) is a conversation with your dot."
                : "Your personal dot is now OFF — your DMs are no longer read by the dot. Your memory and history are retained.");
        }
    }
}
