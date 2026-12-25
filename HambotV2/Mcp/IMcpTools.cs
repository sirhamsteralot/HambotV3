using Discord;

namespace HambotV2.Mcp
{
    /// <summary>Thin wrappers over the existing components so nothing re-implements command or data logic. Implementations never throw: every call returns its outcome, failing calls as error results. Public because the SDK-discovered tool wrappers live at this boundary.</summary>
    public interface IMcpTools
    {
        McpToolResult BotStatus();

        McpToolResult ListGuilds();

        McpToolResult ListChannels(ulong guildId);

        McpToolResult ListCommands();

        Task<McpToolResult> SetPresenceAsync(string type, string text);

        Task<McpToolResult> SetBioAsync(string text);

        Task<McpToolResult> GetRecentMessagesAsync(ulong channelId, int limit);

        Task<McpToolResult> SendMessageAsync(ulong channelId, string text);

        Task<McpToolResult> RunCommandAsync(ulong guildId, string commandLine);

        Task<McpToolResult> SearchUsersAsync(ulong guildId, string query, int limit);

        Task<McpToolResult> GetUserProfileAsync(ulong guildId, ulong userId);

        Task<McpToolResult> GetUserQuotesAsync(ulong guildId, ulong userId);

        Task<McpToolResult> GetUserMessagesAsync(ulong guildId, ulong userId, int limit);
    }
}
