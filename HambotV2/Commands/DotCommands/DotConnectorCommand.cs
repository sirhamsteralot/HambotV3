using Discord;
using HambotV2.Connections;
using HambotV2.Llm;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.DotCommands
{
    /// <summary>
    /// MCP connector management (FR-243): the bot owner registers external MCP servers whose tools
    /// the dot can call on the user's behalf. <c>!dotconnector add &lt;name&gt; &lt;url&gt; [token]</c>,
    /// <c>!dotconnector remove &lt;name&gt;</c>, <c>!dotconnector list</c>. Tier 4, DM-usable.
    /// Tokens are stored as secrets (BotSetting), never in the connector row.
    /// </summary>
    internal sealed class DotConnectorCommand : ICommand
    {
        public string Name => "dotconnector";
        public string Description => "Manages external MCP connectors for the dot (bot owner only)";
        public string Usage => "dotconnector [list|add <name> <url> [token]|remove <name>]";
        public int DefaultPermissionTier => PermissionTier.BotOwner;
        public CommandCategory Category => CommandCategory.Llm;

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            var arguments = CommandArguments.Parse(message.Content);
            string? action = arguments.Get(0)?.ToLowerInvariant();

            switch (action)
            {
                case null:
                case "list":
                    {
                        var connectors = await context.DbContext.DotConnectors
                            .OrderBy(row => row.Name)
                            .ToListAsync();
                        if (connectors.Count == 0)
                        {
                            await message.Channel.SendMessageAsync("No connectors registered.");
                            return;
                        }
                        string list = string.Join("\n", connectors.Select(row =>
                            $"- **{row.Name}**: {row.Url}{(row.TokenSecretKey is null ? "" : " (token set)")}"));
                        await message.Channel.SendMessageAsync($"Registered connectors:\n{list}");
                        return;
                    }
                case "add":
                    {
                        string? name = arguments.Get(1)?.ToLowerInvariant();
                        string? url = arguments.Get(2);
                        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url)
                            || name.Length > DatabaseContext.DotConnector.MaxNameLength
                            || !Uri.TryCreate(url, UriKind.Absolute, out _))
                        {
                            await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                            return;
                        }

                        bool exists = await context.DbContext.DotConnectors.AnyAsync(row => row.Name == name);
                        if (exists)
                        {
                            await message.Channel.SendMessageAsync($"Connector '{name}' already exists.");
                            return;
                        }

                        string? tokenSecretKey = null;
                        string? token = arguments.Get(3);
                        if (!string.IsNullOrWhiteSpace(token))
                        {
                            tokenSecretKey = $"DotConnectorToken:{name}";
                            await BotSettingOverride.SetAsync(context.DbContext, tokenSecretKey, token);
                        }

                        context.DbContext.DotConnectors.Add(new DatabaseContext.DotConnector
                        {
                            Name = name,
                            Url = url,
                            TokenSecretKey = tokenSecretKey,
                            CreatedAtUtc = DateTimeOffset.UtcNow
                        });
                        await context.DbContext.SaveChangesAsync();
                        await message.Channel.SendMessageAsync($"Connector '{name}' registered: {url}");
                        return;
                    }
                case "remove":
                    {
                        string? name = arguments.Get(1)?.ToLowerInvariant();
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                            return;
                        }
                        var connector = await context.DbContext.DotConnectors.FindAsync([name]);
                        if (connector is null)
                        {
                            await message.Channel.SendMessageAsync($"No connector '{name}'.");
                            return;
                        }
                        context.DbContext.DotConnectors.Remove(connector);
                        if (connector.TokenSecretKey is not null)
                            await BotSettingOverride.ClearAsync(context.DbContext, connector.TokenSecretKey);
                        await context.DbContext.SaveChangesAsync();
                        await message.Channel.SendMessageAsync($"Connector '{name}' removed.");
                        return;
                    }
                default:
                    await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                    return;
            }
        }
    }
}
