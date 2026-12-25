using Discord;
using Discord.WebSocket;

namespace HambotV2.Llm
{
    /// <summary>
    /// The gateway seam for chat participation; the bot's identity is read live from the gateway cache per message, so a rename applies from the next message. Behind an interface so the service is unit-testable without a live connection.
    /// </summary>
    internal interface IChatParticipationGateway
    {
        /// <summary>The bot's own user id; null before the gateway identifies itself.</summary>
        ulong? BotUserId { get; }

        /// <summary>The bot's guild user in the given guild (nickname → global name → username), or null when unknown.</summary>
        IGuildUser? GetBotGuildUser(ulong guildId);

        /// <summary>The message channel of the given guild/channel id, or null when it is gone or not a message channel.</summary>
        IMessageChannel? GetChannel(ulong guildId, ulong channelId);

        void AttachMessageReceived(Func<IMessage, Task> handler);
    }

    internal sealed class DiscordChatParticipationGateway : IChatParticipationGateway
    {
        private readonly DiscordSocketClient _client;

        public DiscordChatParticipationGateway(DiscordSocketClient client)
        {
            _client = client;
        }

        public ulong? BotUserId => _client.CurrentUser?.Id;

        public IGuildUser? GetBotGuildUser(ulong guildId) => _client.GetGuild(guildId)?.CurrentUser;

        public IMessageChannel? GetChannel(ulong guildId, ulong channelId) =>
            _client.GetGuild(guildId)?.GetChannel(channelId) as IMessageChannel;

        public void AttachMessageReceived(Func<IMessage, Task> handler) =>
            _client.MessageReceived += message => handler(message);
    }
}
