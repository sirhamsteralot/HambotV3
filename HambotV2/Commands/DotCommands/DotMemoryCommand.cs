using Discord;
using HambotV2.Connections;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.DotCommands
{
    /// <summary>
    /// User control over the dot's persistent memory (FR-235): <c>!dotmemory list</c> shows the
    /// remembered facts, <c>!dotmemory forget &lt;key&gt;</c> removes one, <c>!dotmemory clear</c>
    /// removes all. Tier 0, DM-usable.
    /// </summary>
    internal sealed class DotMemoryCommand : ICommand
    {
        public string Name => "dotmemory";
        public string Description => "Lists, forgets, or clears your dot's remembered facts";
        public string Usage => "dotmemory [list|forget <key>|clear]";
        public int DefaultPermissionTier => PermissionTier.Everyone;
        public CommandCategory Category => CommandCategory.Llm;

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            ulong userId = message.Author.Id;
            var arguments = CommandArguments.Parse(message.Content);
            string? action = arguments.Get(0)?.ToLowerInvariant();

            switch (action)
            {
                case null:
                case "list":
                    {
                        var memories = await context.DbContext.DotMemories
                            .Where(row => row.DiscordId == userId)
                            .OrderBy(row => row.Key)
                            .ToListAsync();
                        if (memories.Count == 0)
                        {
                            await message.Channel.SendMessageAsync("Your dot has no memories yet.");
                            return;
                        }
                        string list = string.Join("\n", memories.Select(row => $"- **{row.Key}**: {row.Value}"));
                        await message.Channel.SendMessageAsync($"Your dot remembers:\n{list}");
                        return;
                    }
                case "forget":
                    {
                        string? key = arguments.Get(1)?.ToLowerInvariant();
                        if (string.IsNullOrWhiteSpace(key))
                        {
                            await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                            return;
                        }
                        var memory = await context.DbContext.DotMemories.FindAsync([userId, key]);
                        if (memory is null)
                        {
                            await message.Channel.SendMessageAsync($"No memory with key '{key}'.");
                            return;
                        }
                        context.DbContext.DotMemories.Remove(memory);
                        await context.DbContext.SaveChangesAsync();
                        await message.Channel.SendMessageAsync($"Forgotten: **{key}**.");
                        return;
                    }
                case "clear":
                    {
                        var memories = await context.DbContext.DotMemories
                            .Where(row => row.DiscordId == userId)
                            .ToListAsync();
                        context.DbContext.DotMemories.RemoveRange(memories);
                        await context.DbContext.SaveChangesAsync();
                        await message.Channel.SendMessageAsync($"Cleared {memories.Count} memories.");
                        return;
                    }
                default:
                    await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                    return;
            }
        }
    }
}
