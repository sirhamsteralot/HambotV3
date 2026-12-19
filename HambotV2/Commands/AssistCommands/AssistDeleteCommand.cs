using Discord;
using HambotV2.Connections;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.AssistCommands
{
    /// <summary>
    /// Full data deletion (FR-248): <c>!assistdelete confirm</c> purges everything for the invoker —
    /// AssistMessage, AssistMemory, AssistWatchTask rows, and the AssistUserSetting. The AssistAllowedUser row
    /// (the owner's grant) is retained. Tier 0, DM-usable.
    /// </summary>
    internal sealed class AssistDeleteCommand : ICommand
    {
        public string Name => "assistdelete";
        public string Description => "Permanently deletes all your assist data (requires confirmation)";
        public string Usage => "assistdelete confirm";
        public int DefaultPermissionTier => PermissionTier.Everyone;
        public CommandCategory Category => CommandCategory.Llm;

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            ulong userId = message.Author.Id;
            var arguments = CommandArguments.Parse(message.Content);

            if (arguments.Get(0) != "confirm")
            {
                await message.Channel.SendMessageAsync(
                    "This permanently deletes all your assist data (conversation history, memories, watch tasks, settings). " +
                    $"To confirm, send: {context.CommandIdentifier}assistdelete confirm");
                return;
            }

            var messages = await context.DbContext.AssistMessages.Where(row => row.DiscordId == userId).ToListAsync();
            var memories = await context.DbContext.AssistMemories.Where(row => row.DiscordId == userId).ToListAsync();
            var tasks = await context.DbContext.AssistWatchTasks.Where(row => row.DiscordId == userId).ToListAsync();
            var setting = await context.DbContext.AssistUserSettings.FindAsync([userId]);

            context.DbContext.AssistMessages.RemoveRange(messages);
            context.DbContext.AssistMemories.RemoveRange(memories);
            context.DbContext.AssistWatchTasks.RemoveRange(tasks);
            if (setting is not null)
                context.DbContext.AssistUserSettings.Remove(setting);

            await context.DbContext.SaveChangesAsync();

            await message.Channel.SendMessageAsync(
                $"All assist data deleted ({messages.Count} messages, {memories.Count} memories, {tasks.Count} tasks). " +
                "Your assist access grant is retained — send !assist on to start fresh.");
        }
    }
}
