using Discord;
using Discord.WebSocket;

namespace HambotV2.ReactionHighscores
{
    /// <summary>One reaction event, already resolved to plain values — the testable core of the intake.</summary>
    internal sealed record ReactionEvent(
        ulong GuildId,
        ulong ChannelId,
        ulong MessageId,
        ulong AuthorId,
        bool AuthorIsBot,
        string EmojiKey,
        ulong ReactorId,
        bool ReactorIsBot,
        bool Added);

    /// <summary>The message the reaction landed on, when it could be resolved (cache or one REST fetch).</summary>
    internal sealed record ReactionMessageSnapshot(ulong GuildId, ulong ChannelId, ulong MessageId, ulong AuthorId, bool AuthorIsBot);

    /// <summary>
    /// The narrow Discord seam the reaction-highscore intake needs: resolving the reacted-to message
    /// (cache first, one bounded REST fetch on a miss), reading a channel for posting, and resolving a
    /// user's display name for rendering. Kept an interface so tests run without a live gateway.
    /// </summary>
    internal interface IReactionHighscoreGateway
    {
        /// <summary>Resolves the message behind a reaction event: guild id, channel, author. Null for DMs, uncached-and-unfetchable messages, or fetch failures.</summary>
        Task<ReactionMessageSnapshot?> TryGetMessageAsync(ulong channelId, ulong messageId, CancellationToken cancellationToken = default);

        /// <summary>The channel to post into, or null when it is gone or not a message channel.</summary>
        IMessageChannel? GetChannel(ulong channelId);

        /// <summary>A user's current display name for rendering (never a mention); null when unresolvable.</summary>
        string? GetUserName(ulong userId);

        /// <summary>Whether the user is a bot (cache first, one bounded REST fetch on a miss) — bot reactors never score.</summary>
        Task<bool> IsBotUserAsync(ulong userId, CancellationToken cancellationToken = default);

        /// <summary>True when the custom emoji id exists in the guild (for <c>!reactiontrack add</c> validation).</summary>
        bool IsGuildEmoji(ulong guildId, ulong emojiId);

        /// <summary>True when the message still exists (cache first, one bounded REST fetch on a miss) — used to re-create a deleted board post.</summary>
        Task<bool> MessageExistsAsync(ulong channelId, ulong messageId, CancellationToken cancellationToken = default);
    }

    /// <summary>The production seam over the shared gateway client.</summary>
    internal sealed class DiscordReactionHighscoreGateway : IReactionHighscoreGateway
    {
        private readonly DiscordSocketClient _client;

        public DiscordReactionHighscoreGateway(DiscordSocketClient client)
        {
            _client = client;
        }

        public async Task<ReactionMessageSnapshot?> TryGetMessageAsync(ulong channelId, ulong messageId, CancellationToken cancellationToken = default)
        {
            // Cache first — reaction events on recent messages never hit REST.
            if (_client.GetChannel(channelId) is not IMessageChannel channel)
                return null;

            IMessage? message = channel is SocketTextChannel textChannel ? textChannel.GetCachedMessage(messageId) : null;
            if (message is null)
            {
                try
                {
                    // The one bounded REST fetch on a cache miss; a failure drops the event.
                    message = await channel.GetMessageAsync(messageId, CacheMode.AllowDownload, new RequestOptions { CancelToken = cancellationToken, Timeout = 10000 });
                }
                catch
                {
                    return null;
                }
            }

            if (channel is IGuildChannel guildChannel)
                return new ReactionMessageSnapshot(guildChannel.GuildId, channelId, messageId, message.Author.Id, message.Author.IsBot || message.Author.IsWebhook);

            return null;
        }

        public IMessageChannel? GetChannel(ulong channelId) => _client.GetChannel(channelId) as IMessageChannel;

        public string? GetUserName(ulong userId) => _client.GetUser(userId)?.Username;

        public async Task<bool> IsBotUserAsync(ulong userId, CancellationToken cancellationToken = default)
        {
            IUser? user = _client.GetUser(userId);
            if (user is null)
            {
                try
                {
                    user = await _client.GetUserAsync(userId, new RequestOptions { CancelToken = cancellationToken, Timeout = 10000 });
                }
                catch
                {
                    return false;
                }
            }
            return user.IsBot || user.IsWebhook;
        }

        public bool IsGuildEmoji(ulong guildId, ulong emojiId) =>
            _client.GetGuild(guildId)?.Emotes.Any(emote => emote.Id == emojiId) == true;

        public async Task<bool> MessageExistsAsync(ulong channelId, ulong messageId, CancellationToken cancellationToken = default)
        {
            if (_client.GetChannel(channelId) is not IMessageChannel channel)
                return false;

            if (channel is SocketTextChannel textChannel && textChannel.GetCachedMessage(messageId) is not null)
                return true;

            try
            {
                return await channel.GetMessageAsync(messageId, CacheMode.AllowDownload, new RequestOptions { CancelToken = cancellationToken, Timeout = 10000 }) is not null;
            }
            catch
            {
                return false;
            }
        }
    }
}
