using Discord;
using HambotV2.Connections;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.AssistCommands
{
    /// <summary>
    /// User control over the assist's persistent memory (FR-235): <c>!assistmemory list</c> shows the
    /// remembered facts, <c>!assistmemory forget &lt;key&gt;</c> removes one, <c>!assistmemory clear</c>
    /// removes all, <c>!assistmemory exclude &lt;topic&gt;</c> adds a never-remember topic, and
    /// <c>!assistmemory include &lt;topic&gt;</c> removes one. Tier 0, DM-usable.
    /// </summary>
    internal sealed class AssistMemoryCommand : ICommand
    {
        public string Name => "assistmemory";
        public string Description => "Lists, forgets, clears, or excludes topics from your assist's memory";
        public string Usage => "assistmemory [list|forget <key>|clear|exclude <topic>|include <topic>]";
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
                        var memories = await context.DbContext.AssistMemories
                            .Where(row => row.DiscordId == userId)
                            .OrderBy(row => row.Key)
                            .ToListAsync();
                        var setting = await context.DbContext.AssistUserSettings.FindAsync([userId]);
                        var exclusions = setting?.MemoryExclusions?
                            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                            .ToList() ?? [];

                        if (memories.Count == 0 && exclusions.Count == 0)
                        {
                            await message.Channel.SendMessageAsync("Your assist has no memories yet.");
                            return;
                        }
                        var reply = new System.Text.StringBuilder();
                        if (memories.Count > 0)
                            reply.AppendLine("Your assist remembers:\n" + string.Join("\n", memories.Select(row => $"- **{row.Key}**: {row.Value}")));
                        if (exclusions.Count > 0)
                            reply.AppendLine("Never-remember topics: " + string.Join(", ", exclusions));
                        await message.Channel.SendMessageAsync(reply.ToString().TrimEnd());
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
                        var memory = await context.DbContext.AssistMemories.FindAsync([userId, key]);
                        if (memory is null)
                        {
                            await message.Channel.SendMessageAsync($"No memory with key '{key}'.");
                            return;
                        }
                        context.DbContext.AssistMemories.Remove(memory);
                        await context.DbContext.SaveChangesAsync();
                        await message.Channel.SendMessageAsync($"Forgotten: **{key}**.");
                        return;
                    }
                case "clear":
                    {
                        var memories = await context.DbContext.AssistMemories
                            .Where(row => row.DiscordId == userId)
                            .ToListAsync();
                        context.DbContext.AssistMemories.RemoveRange(memories);
                        await context.DbContext.SaveChangesAsync();
                        await message.Channel.SendMessageAsync($"Cleared {memories.Count} memories.");
                        return;
                    }
                case "exclude":
                    {
                        string? topic = arguments.GetJoined(1)?.ToLowerInvariant();
                        if (string.IsNullOrWhiteSpace(topic))
                        {
                            await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                            return;
                        }
                        var setting = await context.DbContext.AssistUserSettings.FindAsync([userId]);
                        if (setting is null)
                        {
                            setting = new DatabaseContext.AssistUserSetting { DiscordId = userId };
                            context.DbContext.AssistUserSettings.Add(setting);
                        }
                        var exclusions = setting.MemoryExclusions?
                            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                            .ToList() ?? [];
                        if (!exclusions.Contains(topic))
                            exclusions.Add(topic);
                        setting.MemoryExclusions = string.Join(",", exclusions);
                        await context.DbContext.SaveChangesAsync();
                        await message.Channel.SendMessageAsync($"Your assist will never remember: **{topic}**.");
                        return;
                    }
                case "include":
                    {
                        string? topic = arguments.GetJoined(1)?.ToLowerInvariant();
                        if (string.IsNullOrWhiteSpace(topic))
                        {
                            await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                            return;
                        }
                        var setting = await context.DbContext.AssistUserSettings.FindAsync([userId]);
                        if (setting?.MemoryExclusions is null)
                        {
                            await message.Channel.SendMessageAsync($"'{topic}' is not excluded.");
                            return;
                        }
                        var exclusions = setting.MemoryExclusions
                            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                            .ToList();
                        exclusions.Remove(topic);
                        setting.MemoryExclusions = exclusions.Count > 0 ? string.Join(",", exclusions) : null;
                        await context.DbContext.SaveChangesAsync();
                        await message.Channel.SendMessageAsync($"Your assist can remember **{topic}** again.");
                        return;
                    }
                default:
                    await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                    return;
            }
        }
    }
}
