using System.Collections.Concurrent;
using Discord;
using Discord.Net;
using Discord.WebSocket;
using HambotV2.Commands;
using HambotV2.Connections;
using HambotV2.Maintenance;

namespace HambotV2.LinkFix
{
    /// <summary>
    /// Reposts an opted-in guild's X/Twitter or Reddit links on a fixed-embed mirror — a host swap only. See docs/software-design.md §3.23.
    /// </summary>
    internal sealed class EmbedLinkRepostService
    {
        private readonly ILinkMappingStore _mappings;
        private readonly LinkVideoProbe _videoProbe;
        private readonly LinkFixSettings _settings;
        private readonly IGuildSettingsService _guildSettings;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly TimeProvider _timeProvider;
        private readonly ILogger<EmbedLinkRepostService> _logger;
        private readonly IMaintenanceMode? _maintenanceMode;

        /// <summary>Each channel's last repost, for <c>LinkFix:ChannelCooldownSeconds</c>; a restart resets it.</summary>
        private readonly ConcurrentDictionary<ulong, DateTimeOffset> _lastRepostAtByChannel = new();

        public EmbedLinkRepostService(
            ILinkMappingStore mappings,
            LinkVideoProbe videoProbe,
            LinkFixSettings settings,
            IGuildSettingsService guildSettings,
            IServiceScopeFactory scopeFactory,
            TimeProvider timeProvider,
            ILogger<EmbedLinkRepostService> logger,
            IMaintenanceMode? maintenanceMode = null)
        {
            _mappings = mappings;
            _videoProbe = videoProbe;
            _settings = settings;
            _guildSettings = guildSettings;
            _scopeFactory = scopeFactory;
            _timeProvider = timeProvider;
            _logger = logger;
            _maintenanceMode = maintenanceMode;
        }

        public void Attach(DiscordSocketClient client)
        {
            // Started, not awaited: the gateway dispatches events one at a time, so awaiting here would stall every later message.
            client.MessageReceived += message =>
            {
                _ = HandleSafelyAsync(message);
                return Task.CompletedTask;
            };
        }

        private async Task HandleSafelyAsync(SocketMessage message)
        {
            try
            {
                await HandleMessageAsync(message);
            }
            catch (Exception ex)
            {
                // Never content: the message text (and with it a link) stays out of the log.
                _logger.LogError(ex, "Link repost handling failed for message {MessageId} in channel {ChannelId}.", message.Id, message.Channel.Id);
            }
        }

        /// <summary>A failed repost is dropped, never retried.</summary>
        internal async Task HandleMessageAsync(IMessage message)
        {
            // Nothing is scanned during a restore, and nothing is queued for later.
            if (_maintenanceMode?.IsActive == true)
                return;

            // DMs are never scanned or answered.
            if (message.Channel is not IGuildChannel guildChannel)
                return;

            // Bot and webhook authors, the bot itself included — which also makes a repost loop impossible.
            if (message.Author.IsBot || message.Author.IsWebhook)
                return;

            // Command invocations belong to the pipeline.
            if (message.Content.StartsWith(_guildSettings.GetCommandIdentifier(guildChannel.GuildId), StringComparison.Ordinal))
                return;

            // The textual gate: no database is touched for a message without a matching host.
            LinkMapping mapping = await _mappings.GetAsync();
            if (!LinkRewriter.HasMappableLink(message.Content, mapping))
                return;

            if (!await IsOptedInAsync(guildChannel.GuildId))
                return;

            IReadOnlyList<RewrittenLink> links = await SelectRepostableAsync(
                LinkRewriter.Rewrite(message.Content, mapping, _settings.MaxLinksPerMessage));
            if (links.Count == 0)
                return;

            if (!TryClaimChannelRepost(message.Channel.Id, _timeProvider.GetUtcNow(), out DateTimeOffset claim))
                return;

            string content = string.Join('\n', links.Select(link => link.Url));

            // Suppression is all-or-nothing per message, so it only applies when the repost carries every link.
            bool replacedEveryLink = links.Count == LinkRewriter.CountLinks(message.Content);

            bool posted = false;
            try
            {
                await message.Channel.SendMessageAsync(
                    content,
                    allowedMentions: AllowedMentions.None,
                    messageReference: new MessageReference(message.Id, message.Channel.Id, failIfNotExists: false));

                posted = true;
                _logger.LogInformation(
                    "Link repost {Outcome} in guild {GuildId}, channel {ChannelId}: {LinkCount} link(s).",
                    "succeeded", guildChannel.GuildId, message.Channel.Id, links.Count);
            }
            catch (Exception ex)
            {
                // Swallowed, never retried, logged without content; the claimed window is handed back — only a posted repost consumes it.
                ReleaseChannelRepost(message.Channel.Id, claim);
                _logger.LogError(ex,
                    "Link repost {Outcome} in guild {GuildId}, channel {ChannelId}: {LinkCount} link(s).",
                    "failed", guildChannel.GuildId, message.Channel.Id, links.Count);
            }

            // Outside the try: a refused edit must never look like a failed repost.
            if (posted && replacedEveryLink && _settings.SuppressOriginalEmbeds)
                await SuppressOriginalEmbedsAsync(message);
        }

        /// <summary>
        /// Discord's per-message SuppressEmbeds flag — the only edit a bot may make to a member's message (needs Manage Messages).
        /// </summary>
        private async Task SuppressOriginalEmbedsAsync(IMessage message)
        {
            if (message is not IUserMessage userMessage)
                return;

            try
            {
                await userMessage.ModifyAsync(properties => properties.Flags = MessageFlags.SuppressEmbeds);
            }
            catch (HttpException ex) when (ex.DiscordCode == DiscordErrorCode.MissingPermissions || ex.DiscordCode == (DiscordErrorCode)50001)
            {
                // A server that never granted Manage Messages would otherwise warn on every repost, so this is a debug line.
                _logger.LogDebug(
                    "Link repost could not suppress the original embeds in channel {ChannelId} ({ErrorCode}).",
                    message.Channel.Id, ex.DiscordCode);
            }
            catch (Exception ex)
            {
                // Nothing content-bearing: the repost is already posted, so this is never its failure.
                _logger.LogWarning(
                    "Link repost posted, but the original embeds could not be suppressed ({ExceptionType}).",
                    ex.GetType().Name);
            }
        }

        /// <summary>
        /// The Reddit video gate: a Reddit link is kept only when its mirror's preview declares a video; other shapes are never checked, and a probe failure drops the link.
        /// </summary>
        private async Task<IReadOnlyList<RewrittenLink>> SelectRepostableAsync(IReadOnlyList<RewrittenLink> links)
        {
            if (!_settings.RedditVideoProbe)
                return links;

            List<RewrittenLink> redditLinks = links.Where(link => link.Shape == LinkPathShape.RedditThread).ToList();
            if (redditLinks.Count == 0)
                return links;

            // Checked concurrently: a slow or dead mirror costs one timeout per message, not per link.
            bool[] verdicts = await Task.WhenAll(redditLinks.Select(link => _videoProbe.HasVideoAsync(link.Url)));

            var videoUrls = new HashSet<string>(StringComparer.Ordinal);
            for (int index = 0; index < redditLinks.Count; index++)
            {
                if (verdicts[index])
                    videoUrls.Add(redditLinks[index].Url);
            }

            return links.Where(link => link.Shape != LinkPathShape.RedditThread || videoUrls.Contains(link.Url)).ToList();
        }

        private async Task<bool> IsOptedInAsync(ulong guildId, CancellationToken cancellationToken = default)
        {
            using IServiceScope scope = _scopeFactory.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<IDatabaseContext>();
            return await database.GuildSettings.FindAsync([guildId], cancellationToken) is { LinkFixEnabled: true };
        }

        /// <summary>
        /// The claim is taken before the send so two concurrent messages cannot both post, and handed back on failure; zero or negative cooldown disables the bound.
        /// </summary>
        private bool TryClaimChannelRepost(ulong channelId, DateTimeOffset now, out DateTimeOffset claim)
        {
            claim = now;

            TimeSpan cooldown = _settings.ChannelCooldown;
            if (cooldown <= TimeSpan.Zero)
                return true;

            while (true)
            {
                if (!_lastRepostAtByChannel.TryGetValue(channelId, out DateTimeOffset lastRepostAt))
                {
                    if (_lastRepostAtByChannel.TryAdd(channelId, now))
                        return true;

                    continue;
                }

                if (now - lastRepostAt < cooldown)
                    return false;

                if (_lastRepostAtByChannel.TryUpdate(channelId, now, lastRepostAt))
                    return true;
            }
        }

        /// <summary>Hands back a window claimed for a repost that never posted, unless another message has claimed since.</summary>
        private void ReleaseChannelRepost(ulong channelId, DateTimeOffset claim)
        {
            ((ICollection<KeyValuePair<ulong, DateTimeOffset>>)_lastRepostAtByChannel)
                .Remove(new KeyValuePair<ulong, DateTimeOffset>(channelId, claim));
        }
    }
}
