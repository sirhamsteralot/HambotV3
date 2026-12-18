using Discord;
using HambotV2.Connections;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.DotCommands
{
    /// <summary>
    /// Full data deletion (FR-248): <c>!dotdelete confirm</c> purges everything for the invoker —
    /// DotMessage, DotMemory, DotWatchTask rows, and the DotUserSetting. The DotAllowedUser row
    /// (the owner's grant) is retained. Tier 0, DM-usable.
    /// </summary>
    internal sealed class DotDeleteCommand : ICommand
    {
        public string Name => "dotdelete";
        public string Description => "Permanently deletes all your dot data (requires confirmation)";
        public string Usage => "dotdelete confirm";
        public int DefaultPermissionTier => PermissionTier.Everyone;
        public CommandCategory Category => CommandCategory.Llm;

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            ulong userId = message.Author.Id;
            var arguments = CommandArguments.Parse(message.Content);

            if (arguments.Get(0) != "confirm")
            {
                await message.Channel.SendMessageAsync(
                    "This permanently deletes all your dot data (conversation history, memories, watch tasks, settings). " +
                    $"To confirm, send: {context.CommandIdentifier}dotdelete confirm");
                return;
            }

            var messages = await context.DbContext.DotMessages.Where(row => row.DiscordId == userId).ToListAsync();
            var memories = await context.DbContext.DotMemories.Where(row => row.DiscordId == userId).ToListAsync();
            var tasks = await context.DbContext.DotWatchTasks.Where(row => row.DiscordId == userId).ToListAsync();
            var setting = await context.DbContext.DotUserSettings.FindAsync([userId]);

            context.DbContext.DotMessages.RemoveRange(messages);
            context.DbContext.DotMemories.RemoveRange(memories);
            context.DbContext.DotWatchTasks.RemoveRange(tasks);
            if (setting is not null)
                context.DbContext.DotUserSettings.Remove(setting);

            await context.DbContext.SaveChangesAsync();

            await message.Channel.SendMessageAsync(
                $"All dot data deleted ({messages.Count} messages, {memories.Count} memories, {tasks.Count} tasks). " +
                "Your dot access grant is retained — send !dot on to start fresh.");
        }
    }
}
