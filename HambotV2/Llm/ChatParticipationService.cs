using System.Collections.Concurrent;
using System.Text.RegularExpressions;

using Discord;
using Discord.WebSocket;

using HambotV2.Commands;
using HambotV2.Connections;
using HambotV2.Maintenance;
using HambotV2.Scheduling;

using Microsoft.EntityFrameworkCore;

namespace HambotV2.Llm
{
    /// <summary>
    /// Phase B chat participation (§3.21, FR-170–FR-182): in opted-in guilds the bot occasionally
    /// joins the conversation. Own <see cref="Attach"/> on <c>MessageReceived</c> feeds the
    /// per-(guild, channel) activity counters and evaluates the message trigger (@/name mention,
    /// reply-to-bot, keyword); a periodic job on the shared <see cref="PeriodicJobHost"/> scans
    /// active channels of opted-in guilds. A candidate passes the per-guild hard bounds, then one
    /// uniform probability roll (base by kind × activity × boosts, capped); a passed candidate runs
    /// once, serialized per guild: gate (feature name <c>chat</c>) → prompt builder (guild persona +
    /// fixed participation block, context as an untrusted data-marked region) → client → output
    /// validation → plain channel message with <see cref="AllowedMentions.None"/>. Any failure
    /// posts nothing, logs without content, and is never retried. The probability/bound knobs resolve
    /// per guild on every evaluation — the configured <c>Llm:Chat:*</c> defaults with the guild's
    /// <see cref="DatabaseContext.GuildLlmChatSetting"/> override rows and daily-cap override layered
    /// on — so runtime changes apply from the next message, no restart. The counters and bounds state
    /// is in-memory: a restart resets it. Without an API key the service stays inactive.
    /// </summary>
    internal sealed class ChatParticipationService : BackgroundService
    {
        /// <summary>The candidate kinds; @ mention, name mention, and reply-to-bot share <see cref="Mention"/>.</summary>
        internal enum TriggerKind
        {
            Mention,
            Keyword,
            Periodic
        }

        // Activity tiers of FR-175: quiet < 5 (×0.25), normal 5–29 (×1), hot ≥ 30 (×2.5); a burst forces hot.
        private const int QuietThreshold = 5;
        private const int HotThreshold = 30;
        private const double QuietMultiplier = 0.25;
        private const double NormalMultiplier = 1.0;
        private const double HotMultiplier = 2.5;

        /// <summary>Per-guild in-memory run state: the serialization lock, the cadence bounds, and the per-UTC-day reply counter.</summary>
        private sealed class GuildState
        {
            public readonly SemaphoreSlim RunLock = new(1, 1);
            public readonly object ActivityLock = new();
            public long MessagesSeen;
            public long MessagesAtLastReply;
            public DateTimeOffset? LastReplyAtUtc;
            public readonly ConcurrentDictionary<ulong, DateTimeOffset> LastReplyAtByChannelUtc = new();
            public readonly ConcurrentDictionary<ulong, DateTimeOffset> LastReplyToAuthorAtUtc = new();
            public int RepliesToday;
            public DateOnly Day;
        }

        private readonly LlmSettings _settings;
        private readonly ILlmGate _gate;
        private readonly LlmPromptBuilder _promptBuilder;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IGuildSettingsService _guildSettings;
        private readonly IChatParticipationGateway _gateway;
        private readonly IMaintenanceMode? _maintenanceMode;
        private readonly TimeProvider _timeProvider;
        private readonly Func<double> _random;
        private readonly string _botName;
        private readonly ILogger<ChatParticipationService> _logger;

        /// <summary>Rolling per-(guild, channel) human-message timestamps; pruned to the activity window on every touch.</summary>
        private readonly ConcurrentDictionary<(ulong GuildId, ulong ChannelId), List<DateTimeOffset>> _activity = new();

        private readonly ConcurrentDictionary<ulong, GuildState> _guilds = new();

        public ChatParticipationService(
            LlmSettings settings,
            ILlmGate gate,
            LlmPromptBuilder promptBuilder,
            IServiceScopeFactory scopeFactory,
            IGuildSettingsService guildSettings,
            IChatParticipationGateway gateway,
            IConfiguration configuration,
            TimeProvider timeProvider,
            ILogger<ChatParticipationService> logger,
            IMaintenanceMode? maintenanceMode = null,
            Func<double>? random = null)
        {
            _settings = settings;
            _gate = gate;
            _promptBuilder = promptBuilder;
            _scopeFactory = scopeFactory;
            _guildSettings = guildSettings;
            _gateway = gateway;
            _maintenanceMode = maintenanceMode;
            _timeProvider = timeProvider;
            _random = random ?? (() => Random.Shared.NextDouble());
            _botName = configuration["BotConfiguration:BotName"] ?? "HamBot";
            _logger = logger;
        }

        /// <summary>Subscribes the message handler to the shared gateway client, beside the pagination attach.</summary>
        public void Attach() =>
            _gateway.AttachMessageReceived(message =>
            {
                // Started, not awaited: the gateway dispatches events one at a time — awaiting here would stall every later message.
                _ = HandleSafelyAsync(message);
                return Task.CompletedTask;
            });

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!_gate.IsConfigured)
            {
                _logger.LogInformation("LLM chat participation is inactive (no Llm:ApiKey, or the daily budget is 0).");
                return;
            }

            _logger.LogInformation("LLM chat participation started (check interval {Interval} minutes).", _settings.Chat.CheckIntervalMinutes);
            await CreateJobHost().RunAsync(stoppingToken);
        }

        /// <summary>The periodic trigger lives on the shared periodic-job host; the interval is re-read every tick. Exposed so tests drive the loop over FakeTimeProvider.</summary>
        internal PeriodicJobHost CreateJobHost() => new(
            "llm-chat-participation",
            () => TimeSpan.FromMinutes(_settings.Chat.CheckIntervalMinutes),
            RunPeriodicAsync,
            _timeProvider,
            _logger,
            _maintenanceMode);

        private async Task HandleSafelyAsync(IMessage message)
        {
            try
            {
                await HandleMessageAsync(message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Never content: the message text stays out of the log.
                _logger.LogError(ex, "Chat participation handling failed for message {MessageId} in channel {ChannelId}.", message.Id, message.Channel.Id);
            }
        }

        /// <summary>One gateway message through the skip rules, the activity counters, and the message trigger; exposed so tests drive the message path directly.</summary>
        internal async Task HandleMessageAsync(IMessage message, CancellationToken cancellationToken = default)
        {
            // Nothing is evaluated during a restore, and nothing is queued for later.
            if (_maintenanceMode?.IsActive == true)
                return;

            // DMs are never read or answered.
            if (message.Channel is not IGuildChannel guildChannel)
                return;

            // Bot and webhook authors, the bot itself included — which also makes a reply loop impossible.
            if (message.Author.IsBot || message.Author.IsWebhook)
                return;

            ulong guildId = guildChannel.GuildId;
            DateTimeOffset now = _timeProvider.GetUtcNow();

            using IServiceScope scope = _scopeFactory.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<IDatabaseContext>();
            var setting = await database.GuildSettings.FindAsync([guildId], cancellationToken);
            LlmChatSettings chat = await ResolveChatSettingsAsync(database, guildId, setting, cancellationToken);

            RecordActivity(guildId, message.Channel.Id, now, chat);

            // Command invocations belong to the pipeline and never trigger a participation reply.
            if (message.Content.StartsWith(_guildSettings.GetCommandIdentifier(guildId), StringComparison.Ordinal))
                return;

            // A guild that has not opted in never triggers, reads chat for, or posts.
            if (setting?.LlmReplyEnabled != true)
                return;

            List<ulong> allowlist = await database.GuildLlmChannels
                .Where(row => row.GuildId == guildId)
                .Select(row => row.ChannelId)
                .ToListAsync(cancellationToken);
            if (allowlist.Count > 0 && !allowlist.Contains(message.Channel.Id))
                return;

            List<string> keywords = await database.GuildLlmKeywords
                .Where(row => row.GuildId == guildId)
                .Select(row => row.Keyword)
                .ToListAsync(cancellationToken);

            TriggerKind? kind = await ClassifyAsync(message, guildId, keywords, cancellationToken);
            if (kind is null)
                return;

            await EvaluateAndRunAsync(guildId, message.Channel, message, kind.Value, message.Author.Id, chat, cancellationToken);
        }

        /// <summary>The effective knobs of a guild: the configured <c>Llm:Chat:*</c> defaults with the guild's override rows and daily-cap override layered on. Read per message and per periodic run, so runtime changes apply from the next evaluation — no restart.</summary>
        private async Task<LlmChatSettings> ResolveChatSettingsAsync(IDatabaseContext database, ulong guildId, DatabaseContext.GuildSetting? setting, CancellationToken cancellationToken)
        {
            List<DatabaseContext.GuildLlmChatSetting> rows = await database.GuildLlmChatSettings
                .Where(row => row.GuildId == guildId)
                .ToListAsync(cancellationToken);
            LlmChatSettings chat = _settings.Chat.ApplyOverrides(rows.Select(row => new KeyValuePair<string, string>(row.Key, row.Value)));
            if (setting?.LlmReplyDailyCap is { } cap)
                chat = chat with { DefaultDailyReplyCap = cap };
            return chat;
        }

        /// <summary>The periodic trigger: every opted-in guild's allowlisted channels that had activity in the window become periodic candidates.</summary>
        internal async Task RunPeriodicAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            if (!_gate.IsConfigured)
                return;

            using IServiceScope scope = _scopeFactory.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<IDatabaseContext>();
            List<DatabaseContext.GuildSetting> optedIn = await database.GuildSettings
                .Where(setting => setting.LlmReplyEnabled)
                .ToListAsync(cancellationToken);
            if (optedIn.Count == 0)
                return;

            var optedInIds = optedIn.Select(setting => setting.GuildId).ToHashSet();
            var allowlists = (await database.GuildLlmChannels
                    .Where(row => optedInIds.Contains(row.GuildId))
                    .ToListAsync(cancellationToken))
                .GroupBy(row => row.GuildId)
                .ToDictionary(group => group.Key, group => (IReadOnlyCollection<ulong>)group.Select(row => row.ChannelId).ToList());
            var overrides = (await database.GuildLlmChatSettings
                    .Where(row => optedInIds.Contains(row.GuildId))
                    .ToListAsync(cancellationToken))
                .GroupBy(row => row.GuildId)
                .ToDictionary(group => group.Key, group => (IReadOnlyCollection<KeyValuePair<string, string>>)group.Select(row => new KeyValuePair<string, string>(row.Key, row.Value)).ToList());

            foreach (var (key, _) in _activity)
            {
                ulong guildId = key.GuildId;
                if (!optedInIds.Contains(guildId))
                    continue;

                var setting = optedIn.First(item => item.GuildId == guildId);
                LlmChatSettings chat = _settings.Chat.ApplyOverrides(overrides.GetValueOrDefault(guildId) ?? []);
                if (setting.LlmReplyDailyCap is { } cap)
                    chat = chat with { DefaultDailyReplyCap = cap };

                var (inWindow, _) = ActivityCounts(guildId, key.ChannelId, now, chat);
                if (inWindow == 0)
                    continue;

                if (allowlists.TryGetValue(guildId, out var allowlist) && allowlist.Count > 0 && !allowlist.Contains(key.ChannelId))
                    continue;

                IMessageChannel? channel = _gateway.GetChannel(guildId, key.ChannelId);
                if (channel is null)
                    continue;

                await EvaluateAndRunAsync(guildId, channel, triggeringMessage: null, TriggerKind.Periodic, authorId: null, chat, cancellationToken);
            }
        }

        /// <summary>Classifies a message into a candidate kind: mention (@, name, reply-to-bot) beats keyword; null when neither matches.</summary>
        private async Task<TriggerKind?> ClassifyAsync(IMessage message, ulong guildId, IReadOnlyList<string> keywords, CancellationToken cancellationToken)
        {
            if (_gateway.BotUserId is { } botId)
            {
                if (message.MentionedUserIds.Contains(botId) || await IsReplyToBotAsync(message, botId, cancellationToken))
                    return TriggerKind.Mention;

                if (IsNameMention(message.Content, BotNames(guildId)))
                    return TriggerKind.Mention;
            }

            if (keywords.Count > 0 && keywords.Any(keyword => KeywordRegex(keyword).IsMatch(message.Content)))
                return TriggerKind.Keyword;

            return null;
        }

        /// <summary>The bot's own current names in the guild — nickname → global display name → username, lowercased — read live per message, no configuration.</summary>
        private IReadOnlyList<string> BotNames(ulong guildId)
        {
            IGuildUser? user = _gateway.GetBotGuildUser(guildId);
            if (user is null)
                return [];

            return new[] { user.Nickname, user.GlobalName, user.Username }
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name!.ToLowerInvariant())
                .Distinct()
                .ToList();
        }

        /// <summary>
        /// A whitespace-delimited word of the message qualifies when its distance (the shared
        /// <see cref="FuzzyMatcher"/>) to the closest name is ≤ 2 and ≤ ⌈name length / 3⌉, so short
        /// names stay strict; a name containing spaces is compared against the contiguous window
        /// of the same word count.
        /// </summary>
        internal static bool IsNameMention(string content, IReadOnlyList<string> names)
        {
            if (names.Count == 0)
                return false;

            string[] words = content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            foreach (string name in names)
            {
                int wordCount = name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
                if (wordCount <= 1)
                {
                    if (words.Any(word => Qualifies(word, name)))
                        return true;
                }
                else
                {
                    for (int start = 0; start + wordCount <= words.Length; start++)
                    {
                        string window = string.Join(' ', words.Skip(start).Take(wordCount));
                        if (Qualifies(window, name))
                            return true;
                    }
                }
            }
            return false;
        }

        private static bool Qualifies(string token, string name)
        {
            int distance = FuzzyMatcher.Distance(token.ToLowerInvariant(), name);
            return distance <= 2 && distance <= (int)Math.Ceiling(name.Length / 3.0);
        }

        /// <summary>Case-insensitive whole-word keyword match.</summary>
        private static Regex KeywordRegex(string keyword) =>
            new(@"\b" + Regex.Escape(keyword) + @"\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

        /// <summary>A Discord reply referencing one of the bot's own messages; an unreadable reference never triggers.</summary>
        private async Task<bool> IsReplyToBotAsync(IMessage message, ulong botId, CancellationToken cancellationToken)
        {
            if (message.Reference is not { MessageId.IsSpecified: true } reference)
                return false;
            ulong referencedId = reference.MessageId.Value;

            try
            {
                IMessage? referenced = message is SocketUserMessage userMessage
                    ? userMessage.ReferencedMessage
                    : await message.Channel.GetMessageAsync(referencedId, CacheMode.CacheOnly, new RequestOptions { CancelToken = cancellationToken }).ConfigureAwait(false);
                return referenced?.Author.Id == botId;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return false;
            }
        }

        private void RecordActivity(ulong guildId, ulong channelId, DateTimeOffset now, LlmChatSettings chat)
        {
            GuildState state = _guilds.GetOrAdd(guildId, _ => new GuildState { Day = DateOnly.FromDateTime(now.UtcDateTime) });
            lock (state.ActivityLock)
                state.MessagesSeen++;

            var timestamps = _activity.GetOrAdd((guildId, channelId), _ => new List<DateTimeOffset>());
            lock (timestamps)
            {
                PruneActivity(timestamps, now, chat.ActivityWindowMinutes);
                timestamps.Add(now);
            }
        }

        private static void PruneActivity(List<DateTimeOffset> timestamps, DateTimeOffset now, int activityWindowMinutes)
        {
            DateTimeOffset cutoff = now - TimeSpan.FromMinutes(activityWindowMinutes);
            int stale = 0;
            while (stale < timestamps.Count && timestamps[stale] < cutoff)
                stale++;
            if (stale > 0)
                timestamps.RemoveRange(0, stale);
        }

        private (int InWindow, int InBurst) ActivityCounts(ulong guildId, ulong channelId, DateTimeOffset now, LlmChatSettings chat)
        {
            var timestamps = _activity.GetOrAdd((guildId, channelId), _ => new List<DateTimeOffset>());
            lock (timestamps)
            {
                PruneActivity(timestamps, now, chat.ActivityWindowMinutes);
                DateTimeOffset burstCutoff = now - TimeSpan.FromMinutes(chat.BurstWindowMinutes);
                return (timestamps.Count, timestamps.Count(at => at >= burstCutoff));
            }
        }

        private double ActivityMultiplier(LlmChatSettings chat, int inWindow, int inBurst)
        {
            if (inBurst >= chat.BurstMessages)
                return HotMultiplier;
            return inWindow >= HotThreshold ? HotMultiplier : inWindow >= QuietThreshold ? NormalMultiplier : QuietMultiplier;
        }

        /// <summary>Hard bounds, all checked before the roll: the global gate state, the per-guild daily cap, the message/minute cadence, and the channel cooldown — all knobs from the guild's effective settings.</summary>
        private bool PassesHardBounds(GuildState state, ulong channelId, DateTimeOffset now, LlmChatSettings chat)
        {
            if (!_gate.IsConfigured || _gate.KillSwitchActive || _gate.BudgetExhausted)
                return false;

            RollDay(state, now);
            int cap = chat.DefaultDailyReplyCap;
            if (cap > 0 && state.RepliesToday >= cap)
                return false;

            if (state.LastReplyAtUtc is { } lastReply)
            {
                if (state.MessagesSeen - state.MessagesAtLastReply < chat.MinMessagesBetweenReplies)
                    return false;
                if (now - lastReply < TimeSpan.FromMinutes(chat.MinMinutesBetweenReplies))
                    return false;
            }

            if (state.LastReplyAtByChannelUtc.TryGetValue(channelId, out DateTimeOffset lastInChannel)
                && now - lastInChannel < TimeSpan.FromMinutes(chat.ChannelCooldownMinutes))
                return false;

            return true;
        }

        /// <summary>Bounds + one uniform roll, then the serialized run. The knobs come from the guild's effective settings (config defaults + per-guild overrides).</summary>
        internal async Task EvaluateAndRunAsync(ulong guildId, IMessageChannel channel, IMessage? triggeringMessage, TriggerKind kind, ulong? authorId, LlmChatSettings chat, CancellationToken cancellationToken = default)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            GuildState state = _guilds.GetOrAdd(guildId, _ => new GuildState { Day = DateOnly.FromDateTime(now.UtcDateTime) });

            if (!PassesHardBounds(state, channel.Id, now, chat))
                return;

            var (inWindow, inBurst) = ActivityCounts(guildId, channel.Id, now, chat);
            double probability = BaseProbability(chat, kind) * ActivityMultiplier(chat, inWindow, inBurst);
            if (kind != TriggerKind.Periodic)
            {
                if (triggeringMessage?.Content.TrimEnd().EndsWith('?') == true)
                    probability *= chat.QuestionBoost;
                if (authorId is { } author
                    && state.LastReplyToAuthorAtUtc.TryGetValue(author, out DateTimeOffset lastToAuthor)
                    && now - lastToAuthor <= TimeSpan.FromMinutes(chat.AuthorRotationMinutes))
                    probability *= chat.AuthorRotationFactor;
            }
            probability = Math.Min(probability, chat.MaxProbability);

            // One uniform random roll per candidate; a trigger never guarantees a message.
            if (_random() >= probability)
                return;

            await RunCandidateAsync(guildId, channel, triggeringMessage, kind, authorId, chat, cancellationToken);
        }

        private static double BaseProbability(LlmChatSettings chat, TriggerKind kind) => kind switch
        {
            TriggerKind.Mention => chat.MentionProbability,
            TriggerKind.Keyword => chat.KeywordProbability,
            _ => chat.PeriodicProbability
        };

        /// <summary>The run path, serialized per guild: gate → prompt → client → validation → send. Nothing is ever retried for the candidate, and nothing crashes the bot.</summary>
        private async Task RunCandidateAsync(ulong guildId, IMessageChannel channel, IMessage? triggeringMessage, TriggerKind kind, ulong? authorId, LlmChatSettings chat, CancellationToken cancellationToken)
        {
            GuildState state = _guilds.GetOrAdd(guildId, _ => new GuildState { Day = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime) });
            await state.RunLock.WaitAsync(cancellationToken);
            try
            {
                DateTimeOffset now = _timeProvider.GetUtcNow();

                // Serialized re-check of the cheap bounds, so two candidates that both rolled pass cannot both post.
                if (!PassesHardBounds(state, channel.Id, now, chat))
                    return;

                string? context;
                string persona;
                using (IServiceScope scope = _scopeFactory.CreateScope())
                {
                    var database = scope.ServiceProvider.GetRequiredService<IDatabaseContext>();
                    // The guild-scoped persona chain (guild override → global override → config → seed).
                    persona = LlmPersona.ResolveEffective(database, guildId, _settings);
                }
                context = await BuildContextAsync(channel, triggeringMessage, chat, cancellationToken);

                var input = new LlmPromptInput(persona, _botName, BotVersion.Current, _timeProvider.GetUtcNow(), context, LlmSurface.Chat);
                LlmResponse? response = await _gate.ChatAsync(LlmSurface.Chat, _promptBuilder.Build(input), cancellationToken);
                if (response is null)
                {
                    // Gate refusal or client error: nothing posted, never retried; the gate already counted a failed call.
                    _logger.LogInformation("Chat participation candidate ({Kind}) in guild {GuildId} channel {ChannelId} produced no reply ({Reason}).",
                        kind, guildId, channel.Id,
                        _gate.KillSwitchActive ? "kill switch on" : _gate.BudgetExhausted ? "daily budget exhausted" : "call failed");
                    return;
                }

                if (!LlmOutputValidator.TryValidateChannelMessage(response.Content, out string text))
                {
                    _logger.LogWarning("LLM returned an invalid chat reply for guild {GuildId}; nothing posted.", guildId);
                    _gate.RecordInvalidOutput();
                    return;
                }

                try
                {
                    // A plain message, no reply reference, never a mention — including @everyone/@role.
                    await channel.SendMessageAsync(text,
                        options: new RequestOptions { CancelToken = cancellationToken },
                        allowedMentions: AllowedMentions.None);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Posting the chat reply in channel {ChannelId} failed.", channel.Id);
                    _gate.RecordInvalidOutput();
                    return;
                }

                RecordReply(state, channel.Id, authorId, now);
                _logger.LogInformation("Chat participation reply ({Kind}) posted in guild {GuildId} channel {ChannelId}: {InputTokens} tokens in / {OutputTokens} out.",
                    kind, guildId, channel.Id, response.InputTokens, response.OutputTokens);
            }
            finally
            {
                state.RunLock.Release();
            }
        }

        /// <summary>Context: the triggering message plus the newest <c>ContextMessages</c> of the same channel via REST, newest-first through the shared formatter, bot lines marked. A REST failure degrades to the triggering message only — it never fails the run.</summary>
        private async Task<string?> BuildContextAsync(IMessageChannel channel, IMessage? triggeringMessage, LlmChatSettings chat, CancellationToken cancellationToken)
        {
            ulong botId = _gateway.BotUserId ?? 0;
            var lines = new List<(DateTimeOffset At, string Author, string Text, bool IsBot)>();
            if (triggeringMessage is not null)
                lines.Add((triggeringMessage.Timestamp, triggeringMessage.Author.Username, triggeringMessage.Content, triggeringMessage.Author.Id == botId));

            try
            {
                await foreach (IReadOnlyCollection<IMessage> page in channel.GetMessagesAsync(chat.ContextMessages, CacheMode.AllowDownload, new RequestOptions { CancelToken = cancellationToken }).ConfigureAwait(false))
                {
                    foreach (IMessage message in page)
                    {
                        if (triggeringMessage is not null && message.Id == triggeringMessage.Id)
                            continue;
                        lines.Add((message.Timestamp, message.Author.Username, message.Content, message.Author.Id == botId));
                    }
                    break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Reading the chat window of channel {ChannelId} failed; using the triggering message only.", channel.Id);
            }

            lines.Sort(static (a, b) => b.At.CompareTo(a.At));
            int maxMessages = chat.ContextMessages + (triggeringMessage is null ? 0 : 1);
            return ChatContextFormatter.Format(lines, maxMessages, _settings.ChatContextMaxCharacters, _settings.ChatContextMaxAgeHours, _timeProvider.GetUtcNow());
        }

        private void RecordReply(GuildState state, ulong channelId, ulong? authorId, DateTimeOffset now)
        {
            lock (state.ActivityLock)
            {
                RollDay(state, now);
                state.RepliesToday++;
                state.MessagesAtLastReply = state.MessagesSeen;
                state.LastReplyAtUtc = now;
                state.LastReplyAtByChannelUtc[channelId] = now;
                if (authorId is { } author)
                    state.LastReplyToAuthorAtUtc[author] = now;
            }
        }

        private void RollDay(GuildState state, DateTimeOffset now)
        {
            DateOnly today = DateOnly.FromDateTime(now.UtcDateTime);
            if (today != state.Day)
            {
                state.Day = today;
                state.RepliesToday = 0;
            }
        }
    }
}
