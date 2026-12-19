using Discord;
using HambotV2.Connections;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.AssistCommands
{
    /// <summary>
    /// Revokes a user's assist access (FR-231): the assist is disabled immediately; the user's memory
    /// and history are retained unless separately cleared. Tier 4 (bot owner), DM-usable.
    /// </summary>
    internal sealed class AssistRevokeCommand : ICommand
    {
        public string Name => "assistrevoke";
        public string Description => "Revokes a user's personal assist access (bot owner only)";
        public string Usage => "assistrevoke <user>";
        public int DefaultPermissionTier => PermissionTier.BotOwner;
        public CommandCategory Category => CommandCategory.Llm;

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            var arguments = CommandArguments.Parse(message.Content);
            if (!arguments.TryGetDiscordUserId(0, out ulong targetUserId))
            {
                await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            var allowed = await context.DbContext.AssistAllowedUsers.FindAsync([targetUserId]);
            if (allowed is null)
            {
                await message.Channel.SendMessageAsync($"User <@{targetUserId}> does not have assist access.");
                return;
            }

            context.DbContext.AssistAllowedUsers.Remove(allowed);

            // Disable the assist immediately; memory and history are retained.
            var setting = await context.DbContext.AssistUserSettings.FindAsync([targetUserId]);
            if (setting is not null)
                setting.Enabled = false;

            await context.DbContext.SaveChangesAsync();
            await message.Channel.SendMessageAsync($"Assist access revoked for <@{targetUserId}>. Their memory and history are retained.");
        }
    }
}
