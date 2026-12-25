using Discord;
using HambotV2.Connections;
using HambotV2.Llm;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Commands.AssistCommands
{
    /// <summary>
    /// MCP connector management (FR-243): the bot owner registers external MCP servers whose tools
    /// the assist can call on the user's behalf, and can disable individual tools per connector.
    /// <c>!assistconnector add &lt;name&gt; &lt;url&gt; [token]</c>,
    /// <c>!assistconnector remove &lt;name&gt;</c>, <c>!assistconnector list</c>,
    /// <c>!assistconnector tools &lt;name&gt;</c>,
    /// <c>!assistconnector enable|disable &lt;name&gt; &lt;tool&gt;</c>. Tier 4, DM-usable.
    /// Tokens are stored as secrets (BotSetting), never in the connector row.
    /// </summary>
    internal sealed class AssistConnectorCommand : ICommand
    {
        private readonly IAssistConnectorClient? _connectorClient;

        public AssistConnectorCommand(IAssistConnectorClient? connectorClient = null)
        {
            _connectorClient = connectorClient;
        }

        public string Name => "assistconnector";
        public string Description => "Manages external MCP connectors for the assist (bot owner only)";
        public string Usage => "assistconnector [list|add <name> <url> [token]|remove <name>|tools <name>|enable <name> <tool>|disable <name> <tool>]";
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
                        var connectors = await context.DbContext.AssistConnectors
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
                            || name.Length > DatabaseContext.AssistConnector.MaxNameLength
                            || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
                            || (uri.Scheme != "http" && uri.Scheme != "https"))
                        {
                            await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                            return;
                        }

                        bool exists = await context.DbContext.AssistConnectors.AnyAsync(row => row.Name == name);
                        if (exists)
                        {
                            await message.Channel.SendMessageAsync($"Connector '{name}' already exists.");
                            return;
                        }

                        string? tokenSecretKey = null;
                        string? token = arguments.Get(3);
                        if (!string.IsNullOrWhiteSpace(token))
                        {
                            tokenSecretKey = $"AssistConnectorToken:{name}";
                            await BotSettingOverride.SetAsync(context.DbContext, tokenSecretKey, token);
                        }

                        context.DbContext.AssistConnectors.Add(new DatabaseContext.AssistConnector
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
                        var connector = await context.DbContext.AssistConnectors.FindAsync([name]);
                        if (connector is null)
                        {
                            await message.Channel.SendMessageAsync($"No connector '{name}'.");
                            return;
                        }
                        context.DbContext.AssistConnectors.Remove(connector);
                        if (connector.TokenSecretKey is not null)
                            await BotSettingOverride.ClearAsync(context.DbContext, connector.TokenSecretKey);
                        await context.DbContext.SaveChangesAsync();
                        // Drop the cached MCP session so a re-added connector of the same name re-initializes.
                        _connectorClient?.InvalidateSession(name);
                        await message.Channel.SendMessageAsync($"Connector '{name}' removed.");
                        return;
                    }
                case "tools":
                    {
                        string? name = arguments.Get(1)?.ToLowerInvariant();
                        var connector = string.IsNullOrWhiteSpace(name)
                            ? null
                            : await context.DbContext.AssistConnectors.FindAsync([name]);
                        if (connector is null)
                        {
                            await message.Channel.SendMessageAsync(string.IsNullOrWhiteSpace(name)
                                ? $"Usage: {context.CommandIdentifier}{Usage}"
                                : $"No connector '{name}'.");
                            return;
                        }
                        if (_connectorClient is null)
                        {
                            await message.Channel.SendMessageAsync("Connector tooling is unavailable.");
                            return;
                        }
                        string? token = connector.TokenSecretKey is null
                            ? null
                            : BotSettingOverride.Get(context.DbContext, connector.TokenSecretKey);
                        IReadOnlyList<string> tools = await _connectorClient.ListToolsAsync(connector, token);
                        if (tools.Count == 0)
                        {
                            await message.Channel.SendMessageAsync($"Connector '{name}' listed no tools (unreachable or empty).");
                            return;
                        }
                        string list = string.Join("\n", tools.Select(tool =>
                            $"- `{tool}` — {(connector.IsToolDisabled(tool) ? "disabled" : "enabled")}"));
                        await message.Channel.SendMessageAsync($"Tools on '{name}':\n{list}");
                        return;
                    }
                case "enable":
                case "disable":
                    {
                        string? name = arguments.Get(1)?.ToLowerInvariant();
                        string? tool = arguments.Get(2);
                        var connector = string.IsNullOrWhiteSpace(name)
                            ? null
                            : await context.DbContext.AssistConnectors.FindAsync([name]);
                        if (connector is null || string.IsNullOrWhiteSpace(tool))
                        {
                            await message.Channel.SendMessageAsync(connector is null && !string.IsNullOrWhiteSpace(name)
                                ? $"No connector '{name}'."
                                : $"Usage: {context.CommandIdentifier}{Usage}");
                            return;
                        }
                        connector.SetToolDisabled(tool, action == "disable");
                        await context.DbContext.SaveChangesAsync();
                        await message.Channel.SendMessageAsync($"Tool '{tool}' on '{name}' {(action == "disable" ? "disabled" : "enabled")}.");
                        return;
                    }
                default:
                    await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                    return;
            }
        }
    }
}
