using Discord;
using Discord.WebSocket;

namespace HambotV2.Llm
{
    /// <summary>
    /// The narrow gateway seam for chat participation: the bot's own identity (id and per-guild
    /// names, read live from the gateway cache per message so a rename applies from the next
    /// message), channel resolution for the periodic trigger, and the message subscription.
    /// Behind an interface so the service is unit-testable without a live connection.
    /// </summary>
    internal interface IChatParticipationGateway
    {
        /// <summary>The bot's own user id; null before the gateway identifies itself.</summary>
        ulong? BotUserId { get; }

        /// <summary>The bot's guild user in the given guild (nickname → global name → username), or null when unknown.</summary>
        IGuildUser? GetBotGuildUser(ulong guildId);

        /// <summary>The message channel of the given guild/channel id, or null when it is gone or not a message channel.</summary>
        IMessageChannel? GetChannel(ulong guildId, ulong channelId);

        /// <summary>Subscribes the handler to the gateway's MessageReceived event.</summary>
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
