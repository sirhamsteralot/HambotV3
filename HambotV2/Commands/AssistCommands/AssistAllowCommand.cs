using Discord;
using HambotV2.Connections;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.AssistCommands
{
    /// <summary>
    /// Grants a user access to a personal assist (FR-231): the assist is not self-service — the bot
    /// owner designates who gets one. Tier 4 (bot owner), DM-usable. Persisted in
    /// <see cref="DatabaseContext.AssistAllowedUser"/> keyed by Discord id.
    /// </summary>
    internal sealed class AssistAllowCommand : ICommand
    {
        public string Name => "assistallow";
        public string Description => "Grants a user access to a personal assist (bot owner only)";
        public string Usage => "assistallow <user>";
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

            bool exists = await context.DbContext.AssistAllowedUsers.AnyAsync(row => row.DiscordId == targetUserId);
            if (exists)
            {
                await message.Channel.SendMessageAsync($"User <@{targetUserId}> already has assist access.");
                return;
            }

            context.DbContext.AssistAllowedUsers.Add(new DatabaseContext.AssistAllowedUser
            {
                DiscordId = targetUserId,
                GrantedByDiscordId = message.Author.Id,
                GrantedAtUtc = DateTimeOffset.UtcNow
            });
            await context.DbContext.SaveChangesAsync();

            await message.Channel.SendMessageAsync($"Assist access granted to <@{targetUserId}>. They can now opt in with !assist on in DMs.");
        }
    }
}
