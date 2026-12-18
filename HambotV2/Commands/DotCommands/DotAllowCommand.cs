using Discord;
using HambotV2.Connections;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.DotCommands
{
    /// <summary>
    /// Grants a user access to a personal dot (FR-231): the dot is not self-service — the bot
    /// owner designates who gets one. Tier 4 (bot owner), DM-usable. Persisted in
    /// <see cref="DatabaseContext.DotAllowedUser"/> keyed by Discord id.
    /// </summary>
    internal sealed class DotAllowCommand : ICommand
    {
        public string Name => "dotallow";
        public string Description => "Grants a user access to a personal dot (bot owner only)";
        public string Usage => "dotallow <user>";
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

            bool exists = await context.DbContext.DotAllowedUsers.AnyAsync(row => row.DiscordId == targetUserId);
            if (exists)
            {
                await message.Channel.SendMessageAsync($"User <@{targetUserId}> already has dot access.");
                return;
            }

            context.DbContext.DotAllowedUsers.Add(new DatabaseContext.DotAllowedUser
            {
                DiscordId = targetUserId,
                GrantedByDiscordId = message.Author.Id,
                GrantedAtUtc = DateTimeOffset.UtcNow
            });
            await context.DbContext.SaveChangesAsync();

            await message.Channel.SendMessageAsync($"Dot access granted to <@{targetUserId}>. They can now opt in with !dot on in DMs.");
        }
    }
}
