using Discord;
using HambotV2.Connections;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.AssistCommands
{
    /// <summary>
    /// The personal assist opt-in (FR-232): <c>!assist on</c> enables the assist in the invoker's DMs,
    /// <c>!assist off</c> disables it, no args shows the status. Only allowed users (FR-231) can
    /// opt in; non-allowed users get a refusal. <c>!assist this &lt;description&gt;</c> (guild or DM)
    /// delegates a task to the assist — when used as a reply, the replied-to message content is
    /// included. Tier 0, DM-usable.
    /// </summary>
    internal sealed class AssistCommand : ICommand
    {
        public string Name => "assist";
        public string Description => "Shows or sets your personal assist opt-in, or delegates a task to it";
        public string Usage => "assist [on|off|status|this <description>|crossguild on|off]";
        public int DefaultPermissionTier => PermissionTier.Everyone;
        public CommandCategory Category => CommandCategory.Llm;

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            ulong userId = message.Author.Id;

            bool allowed = await context.DbContext.AssistAllowedUsers.AnyAsync(row => row.DiscordId == userId);
            var setting = await context.DbContext.AssistUserSettings.FindAsync([userId]);

            var arguments = CommandArguments.Parse(message.Content);
            string? action = arguments.Get(0);

            if (action is null || action == "status")
            {
                if (!allowed)
                {
                    await message.Channel.SendMessageAsync("You do not have access to a personal assist. Ask the bot owner for access.");
                    return;
                }
                await message.Channel.SendMessageAsync(setting?.Enabled == true
                    ? "Your personal assist is ON — every message in this DM is a conversation with your assist."
                    : "Your personal assist is OFF — send !assist on to enable it.");
                return;
            }

            if (action == "this")
            {
                if (!allowed)
                {
                    await message.Channel.SendMessageAsync("You do not have access to a personal assist. Ask the bot owner for access (!assistallow).");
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

                var task = new DatabaseContext.AssistWatchTask
                {
                    DiscordId = userId,
                    Description = description.Length > 500 ? description[..500] : description,
                    Kind = "followup",
                    CreatedAtUtc = DateTimeOffset.UtcNow
                };
                context.DbContext.AssistWatchTasks.Add(task);
                await context.DbContext.SaveChangesAsync();

                await message.Channel.SendMessageAsync($"Task #{task.Id} delegated to your assist: {task.Description}");
                return;
            }

            if (action == "crossguild")
            {
                if (!allowed)
                {
                    await message.Channel.SendMessageAsync("You do not have access to a personal assist. Ask the bot owner for access (!assistallow).");
                    return;
                }

                string? subAction = arguments.Get(1);
                if (subAction is null)
                {
                    await message.Channel.SendMessageAsync(setting?.CrossGuildAware == true
                        ? "Cross-guild awareness is ON — your assist can see your recent messages in mutual servers."
                        : "Cross-guild awareness is OFF — your assist only sees this DM conversation.");
                    return;
                }

                if (subAction != "on" && subAction != "off")
                {
                    await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                    return;
                }

                if (setting is null)
                {
                    setting = new DatabaseContext.AssistUserSetting { DiscordId = userId };
                    context.DbContext.AssistUserSettings.Add(setting);
                }
                setting.CrossGuildAware = subAction == "on";
                await context.DbContext.SaveChangesAsync();

                await message.Channel.SendMessageAsync(subAction == "on"
                    ? "Cross-guild awareness ON — your assist can now see your recent messages in mutual servers for context."
                    : "Cross-guild awareness OFF — your assist only sees this DM conversation.");
                return;
            }

            if (action != "on" && action != "off")
            {
                await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            if (!allowed)
            {
                await message.Channel.SendMessageAsync("You do not have access to a personal assist. Ask the bot owner for access (!assistallow).");
                return;
            }

            if (setting is null)
            {
                setting = new DatabaseContext.AssistUserSetting { DiscordId = userId };
                context.DbContext.AssistUserSettings.Add(setting);
            }
            setting.Enabled = action == "on";
            await context.DbContext.SaveChangesAsync();

            await message.Channel.SendMessageAsync(action == "on"
                ? "Your personal assist is now ON — every message in this DM (without the ! prefix) is a conversation with your assist."
                : "Your personal assist is now OFF — your DMs are no longer read by the assist. Your memory and history are retained.");
        }
    }
}
