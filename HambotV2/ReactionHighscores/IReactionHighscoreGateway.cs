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
        string EmojiKey,
        ulong ReactorId,
        bool ReactorIsBot,
        bool Added);

    /// <summary>The message the reaction landed on, when it could be resolved (cache or one REST fetch).</summary>
    internal sealed record ReactionMessageSnapshot(ulong GuildId, ulong ChannelId, ulong MessageId, ulong AuthorId);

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

        /// <summary>
        /// A user's display name in a guild for rendering (never a mention): the guild nickname with the username
        /// after it — <c>nickname (username)</c> — or just the username when no nickname is set. Cache first,
        /// one bounded REST fetch on a miss; null when unresolvable.
        /// </summary>
        Task<string?> GetDisplayNameAsync(ulong guildId, ulong userId, CancellationToken cancellationToken = default);

        /// <summary>Whether the user is a bot (cache first, one bounded REST fetch on a miss) — bot reactors never score.</summary>
        Task<bool> IsBotUserAsync(ulong userId, CancellationToken cancellationToken = default);

        /// <summary>True when the custom emoji id exists in the guild — used to pick a display emoji that actually renders there.</summary>
        bool IsGuildEmoji(ulong guildId, ulong emojiId);

        /// <summary>
        /// The current human (non-bot, non-webhook) reactor ids of one emoji on a message, via bounded paged REST reads
        /// (cache first for the message). Empty when the message is gone or the fetch fails — used to backfill the
        /// score rows of messages that predate the feature or were reacted to while the bot was offline.
        /// </summary>
        Task<IReadOnlyList<ulong>> GetHumanReactorIdsAsync(ulong channelId, ulong messageId, string emojiKey, CancellationToken cancellationToken = default);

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
                return new ReactionMessageSnapshot(guildChannel.GuildId, channelId, messageId, message.Author.Id);

            return null;
        }

        public IMessageChannel? GetChannel(ulong channelId) => _client.GetChannel(channelId) as IMessageChannel;

        public async Task<string?> GetDisplayNameAsync(ulong guildId, ulong userId, CancellationToken cancellationToken = default)
        {
            IGuild? guild = _client.GetGuild(guildId);
            IGuildUser? guildUser = (guild as SocketGuild)?.GetUser(userId); // cache-only lookup
            if (guildUser is null && guild is not null)
            {
                try
                {
                    guildUser = await guild.GetUserAsync(userId, CacheMode.AllowDownload, new RequestOptions { CancelToken = cancellationToken, Timeout = 10000 });
                }
                catch
                {
                    return null;
                }
            }
            if (guildUser is not null)
                return guildUser.Nickname is not null ? $"{guildUser.Nickname} ({guildUser.Username})" : guildUser.Username;

            // No guild context (should not happen for guild events): fall back to the global username.
            IUser? user = _client.GetUser(userId);
            if (user is null)
            {
                try
                {
                    user = await _client.GetUserAsync(userId, new RequestOptions { CancelToken = cancellationToken, Timeout = 10000 });
                }
                catch
                {
                    return null;
                }
            }
            return user.Username;
        }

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

        public async Task<IReadOnlyList<ulong>> GetHumanReactorIdsAsync(ulong channelId, ulong messageId, string emojiKey, CancellationToken cancellationToken = default)
        {
            if (_client.GetChannel(channelId) is not IMessageChannel channel)
                return [];

            IMessage? message = channel is SocketTextChannel textChannel ? textChannel.GetCachedMessage(messageId) : null;
            if (message is null)
            {
                try
                {
                    message = await channel.GetMessageAsync(messageId, CacheMode.AllowDownload, new RequestOptions { CancelToken = cancellationToken, Timeout = 10000 });
                }
                catch
                {
                    return [];
                }
            }
            if (message is not IUserMessage userMessage)
                return [];

            // Bounded: at most 10 pages of 100 reactors per emoji; a failed page read keeps what was fetched.
            var ids = new List<ulong>();
            IEmote emote = ReactionEmojiKey.ToEmote(emojiKey);
            int pages = 0;
            try
            {
                await foreach (IReadOnlyCollection<IUser> page in userMessage
                    .GetReactionUsersAsync(emote, 100, new RequestOptions { CancelToken = cancellationToken, Timeout = 10000 })
                    .WithCancellation(cancellationToken))
                {
                    foreach (IUser user in page)
                    {
                        if (!user.IsBot && !user.IsWebhook)
                            ids.Add(user.Id);
                    }
                    if (page.Count < 100 || ++pages >= 10)
                        break;
                }
            }
            catch
            {
                // partial result is still a valid lower bound of the current count
            }
            return ids;
        }
    }
}
