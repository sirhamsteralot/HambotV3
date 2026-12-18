using Discord;
using HambotV2.Connections;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.DotCommands
{
    /// <summary>
    /// Revokes a user's dot access (FR-231): the dot is disabled immediately; the user's memory
    /// and history are retained unless separately cleared. Tier 4 (bot owner), DM-usable.
    /// </summary>
    internal sealed class DotRevokeCommand : ICommand
    {
        public string Name => "dotrevoke";
        public string Description => "Revokes a user's personal dot access (bot owner only)";
        public string Usage => "dotrevoke <user>";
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

            var allowed = await context.DbContext.DotAllowedUsers.FindAsync([targetUserId]);
            if (allowed is null)
            {
                await message.Channel.SendMessageAsync($"User <@{targetUserId}> does not have dot access.");
                return;
            }

            context.DbContext.DotAllowedUsers.Remove(allowed);

            // Disable the dot immediately; memory and history are retained.
            var setting = await context.DbContext.DotUserSettings.FindAsync([targetUserId]);
            if (setting is not null)
                setting.Enabled = false;

            await context.DbContext.SaveChangesAsync();
            await message.Channel.SendMessageAsync($"Dot access revoked for <@{targetUserId}>. Their memory and history are retained.");
        }
    }
}
