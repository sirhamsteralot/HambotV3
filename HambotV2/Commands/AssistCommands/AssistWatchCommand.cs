using Discord;
using HambotV2.Connections;
using HambotV2.Llm;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.AssistCommands
{
    /// <summary>
    /// Watch-task management (FR-237): <c>!assistwatch add &lt;description&gt; [url]</c> creates a
    /// proactive task, <c>!assistwatch list</c> shows active tasks, <c>!assistwatch remove &lt;id&gt;</c>
    /// cancels one. Tier 0, DM-usable. Watch URLs must be public http(s) targets — private,
    /// loopback, and link-local addresses are refused (SSRF guard, §3.26).
    /// </summary>
    internal sealed class AssistWatchCommand : ICommand
    {
        private readonly AssistSettings _settings;

        public AssistWatchCommand(AssistSettings? settings = null)
        {
            _settings = settings ?? new AssistSettings();
        }

        public string Name => "assistwatch";
        public string Description => "Manages your assist's watch tasks (proactive monitoring)";
        public string Usage => "assistwatch [list|add <description> [url]|remove <id>]";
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
                        var tasks = await context.DbContext.AssistWatchTasks
                            .Where(row => row.DiscordId == userId && row.CompletedAtUtc == null)
                            .OrderBy(row => row.CreatedAtUtc)
                            .ToListAsync();
                        if (tasks.Count == 0)
                        {
                            await message.Channel.SendMessageAsync("No active watch tasks.");
                            return;
                        }
                        string list = string.Join("\n", tasks.Select(row => $"- #{row.Id} [{row.Kind}] {row.Description}"));
                        await message.Channel.SendMessageAsync($"Active watch tasks:\n{list}");
                        return;
                    }
                case "add":
                    {
                        string? description = arguments.GetJoined(1);
                        if (string.IsNullOrWhiteSpace(description))
                        {
                            await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                            return;
                        }

                        // A trailing URL switches the task to web-monitoring kind.
                        string kind = "followup";
                        string? watchUrl = null;
                        string[] parts = description.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length > 1 && Uri.TryCreate(parts[^1], UriKind.Absolute, out Uri? uri) && (uri.Scheme == "http" || uri.Scheme == "https"))
                        {
                            // SSRF guard: tier-0 users must not point the bot at internal addresses.
                            if (!await WatchUrlSafety.IsPublicTargetAsync(uri))
                            {
                                await message.Channel.SendMessageAsync("That URL points at a private or local address — watch tasks can only monitor public pages.");
                                return;
                            }

                            watchUrl = uri.ToString();
                            kind = "watch";
                            description = string.Join(' ', parts[..^1]);
                        }

                        var task = new DatabaseContext.AssistWatchTask
                        {
                            DiscordId = userId,
                            Description = description,
                            Kind = kind,
                            WatchUrl = watchUrl,
                            CheckIntervalMinutes = _settings.WatchCheckIntervalMinutes,
                            CreatedAtUtc = DateTimeOffset.UtcNow
                        };
                        context.DbContext.AssistWatchTasks.Add(task);
                        await context.DbContext.SaveChangesAsync();
                        await message.Channel.SendMessageAsync($"Watch task #{task.Id} added: {description}{(watchUrl is null ? "" : $" ({watchUrl})")}");
                        return;
                    }
                case "remove":
                    {
                        if (!arguments.TryGetInt(1, out int id))
                        {
                            await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                            return;
                        }
                        var task = await context.DbContext.AssistWatchTasks
                            .FirstOrDefaultAsync(row => row.Id == id && row.DiscordId == userId);
                        if (task is null)
                        {
                            await message.Channel.SendMessageAsync($"No watch task #{id}.");
                            return;
                        }
                        task.CompletedAtUtc = DateTimeOffset.UtcNow;
                        await context.DbContext.SaveChangesAsync();
                        await message.Channel.SendMessageAsync($"Watch task #{id} removed.");
                        return;
                    }
                default:
                    await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                    return;
            }
        }
    }
}
