using Discord;
using Discord.WebSocket;

namespace HambotV2.Llm
{
    /// <summary>
    /// The narrow gateway seam for the personal assist (§3.26): the message subscription, DM channel
    /// resolution for proactive sends, and attachment access. Behind an interface so the service
    /// is unit-testable without a live connection.
    /// </summary>
    internal interface IAssistGateway
    {
        /// <summary>The bot's own user id; null before the gateway identifies itself.</summary>
        ulong? BotUserId { get; }

        /// <summary>Subscribes the handler to the gateway's MessageReceived event.</summary>
        void AttachMessageReceived(Func<IMessage, Task> handler);

        /// <summary>Subscribes the handler to the gateway's ReactionAdded event (DM reactions for the feedback loop).</summary>
        void AttachReactionAdded(Func<Cacheable<IUserMessage, ulong>, Cacheable<IMessageChannel, ulong>, SocketReaction, Task> handler);

        /// <summary>Gets (or creates) the DM channel with the given user, or null when unavailable.</summary>
        Task<IMessageChannel?> GetDmChannelAsync(ulong userId);
    }

    internal sealed class DiscordAssistGateway : IAssistGateway
    {
        private readonly DiscordSocketClient _client;

        public DiscordAssistGateway(DiscordSocketClient client)
        {
            _client = client;
        }

        public ulong? BotUserId => _client.CurrentUser?.Id;

        public void AttachMessageReceived(Func<IMessage, Task> handler) =>
            _client.MessageReceived += message => handler(message);

        public void AttachReactionAdded(Func<Cacheable<IUserMessage, ulong>, Cacheable<IMessageChannel, ulong>, SocketReaction, Task> handler) =>
            _client.ReactionAdded += (message, channel, reaction) => handler(message, channel, reaction);

        public async Task<IMessageChannel?> GetDmChannelAsync(ulong userId)
        {
            IUser? user = (IUser?)_client.GetUser(userId)
                ?? await _client.Rest.GetUserAsync(userId);
            if (user is null)
                return null;
            return await user.CreateDMChannelAsync();
        }
    }
}
