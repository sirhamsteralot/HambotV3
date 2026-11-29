using System.Collections.Concurrent;
using Discord;
using Discord.Net;
using Discord.WebSocket;
using HambotV2.Connections;
using HambotV2.Maintenance;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.ReactionHighscores
{
    /// <summary>
    /// The reaction-highscore intake and poster (design §3.25): attached to the shared gateway client like
    /// the link-repost listener, no loop of its own — the permanent board post is updated event-driven.
    /// Scoring: per (guild, tracked emoji group) a message's live score is reconciled from Discord on every event —
    /// the current distinct non-bot, non-author reactors over the group's emoji keys (all-time); its <b>peak</b> — the maximum live score ever — is what every
    /// display shows and never decreases. A new highscore (peak strictly above the incumbent leader's peak)
    /// gets one announcement post per (guild, emoji, message), edited in place on later peaks, never reposted.
    /// All bot-maintained posts share one edit throttle: at most one edit per <c>PostEditMinInterval</c>,
    /// edits due inside the interval are deferred and coalesced into a single edit. Nothing is ever thrown
    /// into the gateway; logs carry ids and outcomes only, never message content.
    /// </summary>
    internal sealed class ReactionHighscoreService
    {
        private readonly IReactionHighscoreGateway _gateway;
        private readonly ReactionHighscoresSettings _settings;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly TimeProvider _timeProvider;
        private readonly ILogger<ReactionHighscoreService> _logger;
        private readonly IMaintenanceMode? _maintenanceMode;

        /// <summary>Per-post edit state for the throttle: last edit time, last rendered content, a pending deferred edit.</summary>
        private sealed class PostEditState
        {
            public DateTimeOffset LastEditAt;
            public string? LastContent;
            public string? PendingContent;
            public bool Pending;
            public ITimer? Timer;
        }

        private readonly ConcurrentDictionary<string, PostEditState> _postEdits = new();
        private readonly SemaphoreSlim _editLock = new(1, 1);

        public ReactionHighscoreService(
            IReactionHighscoreGateway gateway,
            ReactionHighscoresSettings settings,
            IServiceScopeFactory scopeFactory,
            TimeProvider timeProvider,
            ILogger<ReactionHighscoreService> logger,
            IMaintenanceMode? maintenanceMode = null)
        {
            _gateway = gateway;
            _settings = settings;
            _scopeFactory = scopeFactory;
            _timeProvider = timeProvider;
            _logger = logger;
            _maintenanceMode = maintenanceMode;
        }

        /// <summary>Subscribes the reaction handlers to the shared gateway client, beside the other attaches.</summary>
        public void Attach(DiscordSocketClient client)
        {
            // Started, not awaited: the gateway dispatches events one at a time — awaiting here would stall every later event.
            client.ReactionAdded += (message, channel, reaction) =>
            {
                _ = HandleSafelyAsync(message, channel, reaction, added: true);
                return Task.CompletedTask;
            };
            client.ReactionRemoved += (message, channel, reaction) =>
            {
                _ = HandleSafelyAsync(message, channel, reaction, added: false);
                return Task.CompletedTask;
            };
        }

        private async Task HandleSafelyAsync(Cacheable<IUserMessage, ulong> message, Cacheable<IMessageChannel, ulong> channel, SocketReaction reaction, bool added)
        {
            try
            {
                await HandleGatewayReactionAsync(message, channel, reaction, added);
            }
            catch (Exception ex)
            {
                // Ids only — never content, never a user name.
                _logger.LogError(ex, "Reaction highscore intake failed for message {MessageId} in channel {ChannelId}.", message.Id, channel.Id);
            }
        }

        /// <summary>Gateway glue: extracts the plain values and runs <see cref="ProcessReactionEventAsync"/>.</summary>
        internal Task HandleGatewayReactionAsync(Cacheable<IUserMessage, ulong> message, Cacheable<IMessageChannel, ulong> channel, SocketReaction reaction, bool added, CancellationToken cancellationToken = default) =>
            ProcessReactionEventAsync(channel.Id, message.Id, ReactionEmojiKey.FromEmote(reaction.Emote), reaction.UserId, added, cancellationToken);

        /// <summary>Resolves the reacted-to message (cache first, one bounded REST fetch on a miss) and runs the core intake. DMs and unfetchable messages drop here.</summary>
        internal async Task ProcessReactionEventAsync(ulong channelId, ulong messageId, string emojiKey, ulong reactorId, bool added, CancellationToken cancellationToken = default)
        {
            if (_maintenanceMode?.IsActive == true)
                return;

            ReactionMessageSnapshot? snapshot = await _gateway.TryGetMessageAsync(channelId, messageId, cancellationToken);
            if (snapshot is null)
                return;

            bool reactorIsBot = await _gateway.IsBotUserAsync(reactorId, cancellationToken);
            var reactionEvent = new ReactionEvent(
                snapshot.GuildId, snapshot.ChannelId, snapshot.MessageId, snapshot.AuthorId,
                emojiKey, reactorId, reactorIsBot, added);

            await HandleReactionAsync(reactionEvent, cancellationToken);
        }

        /// <summary>The testable core: one reaction event through the gates, the score/peak update, the trigger, and the board update.</summary>
        internal async Task HandleReactionAsync(ReactionEvent reaction, CancellationToken cancellationToken = default)
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<IDatabaseContext>();

            // The textual gate: no database write for an untracked emoji. An alias belongs to its group's canonical emoji.
            string rawKey = reaction.EmojiKey;
            string canonicalKey = await ResolveGroupKeyAsync(database, reaction.GuildId, rawKey, cancellationToken);
            List<string> tracked = await database.TrackedReactionEmojis
                .Where(row => row.GuildId == reaction.GuildId)
                .Select(row => row.EmojiKey)
                .ToListAsync(cancellationToken);
            if (!tracked.Contains(canonicalKey))
                return;

            HashSet<ulong> excludedIds = await database.ExcludedReactionMessages
                .Where(row => row.GuildId == reaction.GuildId)
                .Select(row => row.MessageId)
                .ToHashSetAsync(cancellationToken);
            if (excludedIds.Contains(reaction.MessageId))
                return;

            // Bot reactors and the author's own reaction never count.
            if (reaction.ReactorIsBot || reaction.ReactorId == reaction.AuthorId)
                return;

            List<string> aliasKeys = await database.TrackedReactionEmojiAliases
                .Where(row => row.GuildId == reaction.GuildId && row.GroupKey == canonicalKey)
                .Select(row => row.AliasKey)
                .ToListAsync(cancellationToken);
            List<string> groupKeys = new(aliasKeys) { canonicalKey };
            string displayEmoji = ResolveDisplayEmoji(reaction.GuildId, canonicalKey, aliasKeys);

            // Reconcile on every event: read the reactions as they stand right now (one bounded paged REST read per
            // emoji of the group) and replace this (message, group)'s rows with them. Events missed while the bot
            // was offline or before the feature existed self-heal, and the live score is the true current count of
            // valid (human, non-author) reactors — one row per reactor per raw emoji key.
            var currentByKey = new Dictionary<string, HashSet<ulong>>();
            foreach (string key in groupKeys)
            {
                IReadOnlyList<ulong> reactorIds = await _gateway.GetHumanReactorIdsAsync(reaction.ChannelId, reaction.MessageId, key, cancellationToken);
                currentByKey[key] = reactorIds.Where(id => id != reaction.AuthorId).ToHashSet();
            }
            HashSet<(string Key, ulong ReactorId)> current = currentByKey.SelectMany(kv => kv.Value.Select(id => (kv.Key, id))).ToHashSet();

            List<DatabaseContext.ReactionScore> existing = await database.ReactionScores
                .Where(row => row.GuildId == reaction.GuildId && row.MessageId == reaction.MessageId && groupKeys.Contains(row.EmojiKey))
                .ToListAsync(cancellationToken);
            foreach (DatabaseContext.ReactionScore row in existing)
            {
                if (!current.Contains((row.EmojiKey, row.ReactorId)))
                    database.ReactionScores.Remove(row);
            }
            foreach ((string key, ulong reactorId) in current)
            {
                if (existing.All(row => row.EmojiKey != key || row.ReactorId != reactorId))
                {
                    database.ReactionScores.Add(new DatabaseContext.ReactionScore
                    {
                        GuildId = reaction.GuildId,
                        ChannelId = reaction.ChannelId,
                        MessageId = reaction.MessageId,
                        AuthorId = reaction.AuthorId,
                        EmojiKey = key,
                        ReactorId = reactorId
                    });
                }
            }
            await database.SaveChangesAsync(cancellationToken);

            // Live score (all-time): distinct reactors over the whole group — canonical key plus its aliases.
            // Removing one of a reactor's group emojis keeps the vote while another of the group remains.
            int liveScore = await database.ReactionScores
                .Where(row => row.GuildId == reaction.GuildId && row.MessageId == reaction.MessageId && groupKeys.Contains(row.EmojiKey))
                .Select(row => row.ReactorId)
                .Distinct()
                .CountAsync(cancellationToken);

            var highscore = await database.ReactionHighscores.FindAsync([reaction.GuildId, canonicalKey, reaction.MessageId], cancellationToken);
            if (highscore is null)
            {
                highscore = new DatabaseContext.ReactionHighscore
                {
                    GuildId = reaction.GuildId,
                    EmojiKey = canonicalKey,
                    MessageId = reaction.MessageId,
                    ChannelId = reaction.ChannelId,
                    AuthorId = reaction.AuthorId,
                    PeakScore = 0
                };
                database.ReactionHighscores.Add(highscore);
            }

            // The peak is the maximum valid count ever observed; if the reconciled current count is higher,
            // that is a new highscore. Removals lower the live score, never the peak.
            bool peakRose = liveScore > highscore.PeakScore;
            if (peakRose)
                highscore.PeakScore = liveScore;

            // The incumbent leader's peak: every other message's peak for this emoji, excluded messages suppressed.
            List<(ulong MessageId, int PeakScore)> others = await database.ReactionHighscores
                .Where(row => row.GuildId == reaction.GuildId && row.EmojiKey == canonicalKey && row.MessageId != reaction.MessageId)
                .Select(row => new ValueTuple<ulong, int>(row.MessageId, row.PeakScore))
                .ToListAsync(cancellationToken);
            int maxOtherPeak = others.Where(row => !excludedIds.Contains(row.MessageId)).Select(row => row.PeakScore).DefaultIfEmpty(-1).Max();
            bool takesLead = highscore.PeakScore > maxOtherPeak;

            await database.SaveChangesAsync(cancellationToken);

            var setting = await database.GuildSettings.FindAsync([reaction.GuildId], cancellationToken);

            if (peakRose && highscore.AnnouncementPostId is ulong existingPostId && setting?.ReactionHighscoreChannelId is ulong announcementChannelId)
            {
                // One post per topscore message: a new peak edits the existing post in place, never reposts.
                string content = ReactionHighscoreBoard.RenderAnnouncement(
                    displayEmoji, highscore.PeakScore, reaction.GuildId, highscore.ChannelId, highscore.MessageId,
                    await AuthorNameAsync(reaction.GuildId, highscore.AuthorId, cancellationToken));
                SchedulePostEdit(AnnouncementKey(reaction.GuildId, canonicalKey, reaction.MessageId), announcementChannelId, existingPostId, content,
                    newPostId => StoreAnnouncementPostIdAsync(reaction.GuildId, canonicalKey, reaction.MessageId, newPostId));
            }
            else if (takesLead && highscore.AnnouncementPostId is null && setting?.ReactionHighscoreChannelId is ulong channelId)
            {
                // First lead of this message: create its one announcement post.
                string content = ReactionHighscoreBoard.RenderAnnouncement(
                    displayEmoji, highscore.PeakScore, reaction.GuildId, highscore.ChannelId, highscore.MessageId,
                    await AuthorNameAsync(reaction.GuildId, highscore.AuthorId, cancellationToken));
                ulong? newPostId = await SendToChannelAsync(channelId, content, cancellationToken);
                if (newPostId is not null)
                {
                    highscore.AnnouncementPostId = newPostId;
                    await database.SaveChangesAsync(cancellationToken);
                    TrackPostEdit(AnnouncementKey(reaction.GuildId, canonicalKey, reaction.MessageId), newPostId.Value, content);
                    _logger.LogInformation("Reaction highscore announced in guild {GuildId}, channel {ChannelId}: message {MessageId} peak {Peak}.", reaction.GuildId, channelId, reaction.MessageId, highscore.PeakScore);
                }
            }

            // Every tracked-emoji event updates the permanent board (event-driven; identical content is skipped by the throttle).
            await RenderBoardAsync(reaction.GuildId, cancellationToken);
        }

        /// <summary>Renders the guild's permanent board post and edits it in place through the shared throttle; creates it when missing. No-op while the channel is unset.</summary>
        public async Task RenderBoardAsync(ulong guildId, CancellationToken cancellationToken = default)
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<IDatabaseContext>();
            var setting = await database.GuildSettings.FindAsync([guildId], cancellationToken);
            if (setting?.ReactionHighscoreBoardChannelId is not ulong channelId)
                return;

            string content = await RenderBoardContentAsync(database, guildId, cancellationToken);

            if (setting.ReactionHighscoreBoardMessageId is ulong postId)
            {
                SchedulePostEdit(BoardKey(guildId), channelId, postId, content,
                    newPostId => StoreBoardPostIdAsync(guildId, newPostId, cancellationToken));
            }
            else
            {
                ulong? newPostId = await SendToChannelAsync(channelId, content, cancellationToken);
                if (newPostId is not null)
                {
                    setting.ReactionHighscoreBoardMessageId = newPostId;
                    await database.SaveChangesAsync(cancellationToken);
                    TrackPostEdit(BoardKey(guildId), newPostId.Value, content);
                    _logger.LogInformation("Reaction highscore board post created in guild {GuildId}, channel {ChannelId}.", guildId, channelId);
                }
            }
        }

        /// <summary>Renders the on-demand board content (top <paramref name="topCount"/> per tracked emoji, or one emoji when filtered) for the invoking channel.</summary>
        public async Task<string> RenderOnDemandBoardAsync(ulong guildId, string? emojiFilter, int topCount, CancellationToken cancellationToken = default)
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<IDatabaseContext>();
            return await RenderBoardContentAsync(database, guildId, cancellationToken, emojiFilter, topCount);
        }

        private async Task<string> RenderBoardContentAsync(IDatabaseContext database, ulong guildId, CancellationToken cancellationToken, string? emojiFilter = null, int? topCountOverride = null)
        {
            List<string> tracked = await database.TrackedReactionEmojis
                .Where(row => row.GuildId == guildId)
                .OrderBy(row => row.EmojiKey)
                .Select(row => row.EmojiKey)
                .ToListAsync(cancellationToken);
            if (emojiFilter is not null)
            {
                string resolvedFilter = await ResolveGroupKeyAsync(database, guildId, emojiFilter, cancellationToken);
                tracked = tracked.Where(key => key == resolvedFilter).ToList();
            }

            HashSet<ulong> excludedIds = await database.ExcludedReactionMessages
                .Where(row => row.GuildId == guildId)
                .Select(row => row.MessageId)
                .ToHashSetAsync(cancellationToken);

            int topCount = topCountOverride ?? _settings.BoardTopCount;

            List<DatabaseContext.TrackedReactionEmojiAlias> aliasRows = await database.TrackedReactionEmojiAliases
                .Where(row => row.GuildId == guildId)
                .ToListAsync(cancellationToken);
            var groups = tracked.Select(canonical =>
                (Canonical: canonical, Display: ResolveDisplayEmoji(guildId, canonical, aliasRows.Where(row => row.GroupKey == canonical).Select(row => row.AliasKey))))
                .ToList();

            var entriesByEmoji = new Dictionary<string, IReadOnlyList<BoardEntry>>();
            foreach (string emojiKey in tracked)
            {
                List<(ulong MessageId, ulong ChannelId, ulong AuthorId, int PeakScore)> rows = await database.ReactionHighscores
                    .Where(row => row.GuildId == guildId && row.EmojiKey == emojiKey && row.PeakScore > 0)
                    .Select(row => new ValueTuple<ulong, ulong, ulong, int>(row.MessageId, row.ChannelId, row.AuthorId, row.PeakScore))
                    .ToListAsync(cancellationToken);

                entriesByEmoji[emojiKey] = rows
                    .Where(row => !excludedIds.Contains(row.MessageId))
                    .OrderByDescending(row => row.PeakScore)
                    .ThenBy(row => row.MessageId)
                    .Select(row => new BoardEntry(row.MessageId, row.ChannelId, row.AuthorId, row.PeakScore))
                    .ToList();
            }

            // Resolve each author once per render (cache-first, bounded REST fallback in the seam).
            var names = new Dictionary<ulong, string>();
            foreach (ulong authorId in entriesByEmoji.Values.SelectMany(entries => entries).Select(entry => entry.AuthorId).Distinct())
                names[authorId] = await AuthorNameAsync(guildId, authorId, cancellationToken);

            return await ReactionHighscoreBoard.RenderBoardAsync(guildId, groups, entriesByEmoji, id => Task.FromResult(names[id]), topCount);
        }

        /// <summary>
        /// Picks the group's display emoji for a post in <paramref name="guildId"/>: the canonical key when it renders
        /// there (a unicode emoji, or a custom emoji of that guild), otherwise the first alias that does — so a foreign
        /// custom emoji never degrades to a plaintext <c>:name:</c> when a usable emoji exists in the group.
        /// </summary>
        private string ResolveDisplayEmoji(ulong guildId, string canonicalKey, IEnumerable<string> aliasKeys)
        {
            if (RendersInGuild(guildId, canonicalKey))
                return canonicalKey;
            foreach (string alias in aliasKeys)
            {
                if (RendersInGuild(guildId, alias))
                    return alias;
            }
            return canonicalKey;
        }

        private bool RendersInGuild(ulong guildId, string key) =>
            !ReactionEmojiKey.IsCustomEmojiMention(key) || _gateway.IsGuildEmoji(guildId, ReactionEmojiKey.CustomEmojiId(key));

        /// <summary>Maps an emoji key to its group's canonical tracked key — aliases resolve, canonical and unknown keys pass through.</summary>
        private static async Task<string> ResolveGroupKeyAsync(IDatabaseContext database, ulong guildId, string emojiKey, CancellationToken cancellationToken)
        {
            string? groupKey = await database.TrackedReactionEmojiAliases
                .Where(row => row.GuildId == guildId && row.AliasKey == emojiKey)
                .Select(row => row.GroupKey)
                .FirstOrDefaultAsync(cancellationToken);
            return groupKey ?? emojiKey;
        }

        private async Task<string> AuthorNameAsync(ulong guildId, ulong userId, CancellationToken cancellationToken = default) =>
            await _gateway.GetDisplayNameAsync(guildId, userId, cancellationToken) ?? "unknown user";

        private static string AnnouncementKey(ulong guildId, string emojiKey, ulong messageId) => $"ann:{guildId}:{emojiKey}:{messageId}";
        private static string BoardKey(ulong guildId) => $"board:{guildId}";

        private void TrackPostEdit(string key, ulong postId, string content)
        {
            var state = _postEdits.GetOrAdd(key, _ => new PostEditState());
            lock (state)
            {
                state.LastEditAt = _timeProvider.GetUtcNow();
                state.LastContent = content;
                state.Pending = false;
                state.PendingContent = null;
            }
        }

        /// <summary>
        /// Routes one post update through the shared throttle: identical content is skipped; otherwise the edit runs
        /// immediately when the interval since the last edit has passed, and is deferred (coalesced — later calls
        /// overwrite the pending content) until <c>last edit + PostEditMinInterval</c> when it has not.
        /// </summary>
        private void SchedulePostEdit(string key, ulong channelId, ulong postId, string content, Func<ulong, Task> onRecreated)
        {
            var state = _postEdits.GetOrAdd(key, _ => new PostEditState());
            lock (state)
            {
                if (content == state.LastContent)
                    return;

                state.PendingContent = content;
                state.Pending = true;

                DateTimeOffset now = _timeProvider.GetUtcNow();
                TimeSpan elapsed = state.LastEditAt == default ? _settings.PostEditMinInterval : now - state.LastEditAt;
                if (elapsed >= _settings.PostEditMinInterval)
                {
                    _ = RunEditAsync(key, state, channelId, postId, onRecreated);
                    return;
                }

                state.Timer?.Dispose();
                state.Timer = _timeProvider.CreateTimer(
                    _ => _ = RunEditAsync(key, state, channelId, postId, onRecreated),
                    null,
                    state.LastEditAt + _settings.PostEditMinInterval - now,
                    Timeout.InfiniteTimeSpan);
            }
        }

        private async Task RunEditAsync(string key, PostEditState state, ulong channelId, ulong postId, Func<ulong, Task> onRecreated)
        {
            await _editLock.WaitAsync();
            try
            {
                string? content;
                lock (state)
                {
                    if (!state.Pending)
                        return;
                    state.Pending = false;
                    state.Timer?.Dispose();
                    state.Timer = null;
                    content = state.PendingContent;
                    state.PendingContent = null;
                }
                if (content is null)
                    return;

                EditPostResult result = await TryEditPostAsync(channelId, postId, content);
                if (result == EditPostResult.NotFound)
                {
                    // The post was deleted: re-create it once and store the new id.
                    ulong? newPostId = await SendToChannelAsync(channelId, content);
                    if (newPostId is not null)
                    {
                        await onRecreated(newPostId.Value);
                        _logger.LogInformation("Bot-maintained post {Key} was deleted; re-created in channel {ChannelId} as {NewPostId}.", key, channelId, newPostId);
                    }
                }

                lock (state)
                {
                    state.LastEditAt = _timeProvider.GetUtcNow();
                    state.LastContent = content;
                }
            }
            catch (Exception ex)
            {
                // Never retried in a hot loop, never a watchdog failure: the next event re-attempts.
                _logger.LogError(ex, "Editing bot-maintained post {Key} in channel {ChannelId} failed.", key, channelId);
            }
            finally
            {
                _editLock.Release();
            }
        }

        private enum EditPostResult { Ok, NotFound, Failed }

        private async Task<ulong?> SendToChannelAsync(ulong channelId, string content, CancellationToken cancellationToken = default)
        {
            try
            {
                if (_gateway.GetChannel(channelId) is not IMessageChannel channel)
                    return null;

                IUserMessage posted = await channel.SendMessageAsync(content, allowedMentions: AllowedMentions.None, options: new RequestOptions { CancelToken = cancellationToken });
                return posted.Id;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Posting to channel {ChannelId} failed.", channelId);
                return null;
            }
        }

        private async Task<EditPostResult> TryEditPostAsync(ulong channelId, ulong postId, string content, CancellationToken cancellationToken = default)
        {
            try
            {
                if (_gateway.GetChannel(channelId) is not IMessageChannel channel)
                    return EditPostResult.Failed;

                IMessage? message = (channel is SocketTextChannel textChannel ? textChannel.GetCachedMessage(postId) : null)
                    ?? await channel.GetMessageAsync(postId, CacheMode.AllowDownload, new RequestOptions { CancelToken = cancellationToken });
                if (message is not IUserMessage userMessage)
                    return EditPostResult.Failed;

                await userMessage.ModifyAsync(properties => properties.Content = content, new RequestOptions { CancelToken = cancellationToken });
                return EditPostResult.Ok;
            }
            catch (HttpException ex) when (ex.DiscordCode == DiscordErrorCode.UnknownMessage)
            {
                return EditPostResult.NotFound;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Editing post {PostId} in channel {ChannelId} failed.", postId, channelId);
                return EditPostResult.Failed;
            }
        }

        private async Task StoreAnnouncementPostIdAsync(ulong guildId, string emojiKey, ulong messageId, ulong newPostId)
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<IDatabaseContext>();
            var highscore = await database.ReactionHighscores.FindAsync([guildId, emojiKey, messageId]);
            if (highscore is not null)
            {
                highscore.AnnouncementPostId = newPostId;
                await database.SaveChangesAsync();
            }
        }

        private async Task StoreBoardPostIdAsync(ulong guildId, ulong newPostId, CancellationToken cancellationToken)
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<IDatabaseContext>();
            var setting = await database.GuildSettings.FindAsync([guildId], cancellationToken);
            if (setting is not null)
            {
                setting.ReactionHighscoreBoardMessageId = newPostId;
                await database.SaveChangesAsync(cancellationToken);
            }
        }
    }
}
