using Microsoft.EntityFrameworkCore;

namespace HambotV2.Connections
{
    public class DatabaseContext : DbContext, IDatabaseContext
    {
        public DatabaseContext(DbContextOptions<DatabaseContext> options) : base(options) { }

        public DbSet<User> Users { get; set; }

        public DbSet<CommandMetaData> Commands { get; set; }

        public DbSet<GuildSetting> GuildSettings { get; set; }

        public DbSet<Quote> Quotes { get; set; }

        public DbSet<CustomResponse> CustomResponses { get; set; }

        public DbSet<Reminder> Reminders { get; set; }

        public DbSet<BotSetting> BotSettings { get; set; }

        public DbSet<BotBan> BotBans { get; set; }

        public DbSet<GuildLlmChannel> GuildLlmChannels { get; set; }

        public DbSet<GuildLlmKeyword> GuildLlmKeywords { get; set; }

        public DbSet<GuildLlmChatSetting> GuildLlmChatSettings { get; set; }

        public DbSet<LinkFixMapping> LinkFixMappings { get; set; }

        public DbSet<TrackedReactionEmoji> TrackedReactionEmojis { get; set; }

        public DbSet<TrackedReactionEmojiAlias> TrackedReactionEmojiAliases { get; set; }

        public DbSet<ExcludedReactionMessage> ExcludedReactionMessages { get; set; }

        public DbSet<ReactionScore> ReactionScores { get; set; }

        public DbSet<ReactionHighscore> ReactionHighscores { get; set; }

        public DbSet<AssistAllowedUser> AssistAllowedUsers { get; set; }

        public DbSet<AssistUserSetting> AssistUserSettings { get; set; }

        public DbSet<AssistMessage> AssistMessages { get; set; }

        public DbSet<AssistMemory> AssistMemories { get; set; }

        public DbSet<AssistWatchTask> AssistWatchTasks { get; set; }

        public DbSet<AssistConnector> AssistConnectors { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            // Per-guild scoping: tiers and settings are keyed per guild.
            // Rows written before this change sit at the sentinel GuildId 0, which matches no
            // real guild id, so legacy rows are inert (see the PerGuildScoping migration).
            modelBuilder.Entity<User>().HasKey(user => new { user.GuildId, user.DiscordId });
            modelBuilder.Entity<CommandMetaData>().HasKey(command => new { command.GuildId, command.CommandName });
            modelBuilder.Entity<GuildSetting>().HasKey(setting => setting.GuildId);
            modelBuilder.Entity<Quote>().HasKey(quote => new { quote.GuildId, quote.Number });
            modelBuilder.Entity<CustomResponse>().HasKey(response => new { response.GuildId, response.Name });
            modelBuilder.Entity<Reminder>().HasKey(reminder => new { reminder.OwnerDiscordId, reminder.Number });
            // Global key-value settings: the global analog of GuildSetting.
            modelBuilder.Entity<BotSetting>().HasKey(setting => setting.Key);
            modelBuilder.Entity<BotBan>().HasKey(ban => new { ban.GuildId, ban.DiscordId });
            modelBuilder.Entity<GuildLlmChannel>().HasKey(row => new { row.GuildId, row.ChannelId });
            modelBuilder.Entity<GuildLlmKeyword>().HasKey(row => new { row.GuildId, row.Keyword });
            modelBuilder.Entity<GuildLlmKeyword>().Property(row => row.Keyword).HasMaxLength(GuildLlmKeyword.MaxKeywordLength);
            modelBuilder.Entity<GuildLlmChatSetting>().HasKey(row => new { row.GuildId, row.Key });
            modelBuilder.Entity<GuildLlmChatSetting>().Property(row => row.Key).HasMaxLength(GuildLlmChatSetting.MaxKeyLength);
            modelBuilder.Entity<GuildLlmChatSetting>().Property(row => row.Value).HasMaxLength(GuildLlmChatSetting.MaxValueLength);
            modelBuilder.Entity<LinkFixMapping>().HasKey(mapping => mapping.OriginHost);
            modelBuilder.Entity<TrackedReactionEmoji>().HasKey(row => new { row.GuildId, row.EmojiKey });
            modelBuilder.Entity<TrackedReactionEmojiAlias>().HasKey(row => new { row.GuildId, row.AliasKey });
            modelBuilder.Entity<TrackedReactionEmojiAlias>().HasIndex(row => new { row.GuildId, row.GroupKey });
            modelBuilder.Entity<ExcludedReactionMessage>().HasKey(row => new { row.GuildId, row.MessageId });
            modelBuilder.Entity<ReactionScore>().HasKey(row => new { row.GuildId, row.MessageId, row.EmojiKey, row.ReactorId });
            modelBuilder.Entity<ReactionHighscore>().HasKey(row => new { row.GuildId, row.EmojiKey, row.MessageId });
            modelBuilder.Entity<AssistAllowedUser>().HasKey(row => row.DiscordId);
            modelBuilder.Entity<AssistUserSetting>().HasKey(row => row.DiscordId);
            modelBuilder.Entity<AssistMessage>().HasKey(row => row.Id);
            modelBuilder.Entity<AssistMessage>().HasIndex(row => new { row.DiscordId, row.TimestampUtc });
            modelBuilder.Entity<AssistMemory>().HasKey(row => new { row.DiscordId, row.Key });
            modelBuilder.Entity<AssistMemory>().Property(row => row.Key).HasMaxLength(AssistMemory.MaxKeyLength);
            modelBuilder.Entity<AssistMemory>().Property(row => row.Value).HasMaxLength(AssistMemory.MaxValueLength);
            modelBuilder.Entity<AssistWatchTask>().HasKey(row => row.Id);
            modelBuilder.Entity<AssistWatchTask>().HasIndex(row => row.DiscordId);
            modelBuilder.Entity<AssistConnector>().HasKey(row => row.Name);
            modelBuilder.Entity<AssistConnector>().Property(row => row.Name).HasMaxLength(AssistConnector.MaxNameLength);
            modelBuilder.Entity<AssistConnector>().Property(row => row.Url).HasMaxLength(AssistConnector.MaxUrlLength);
        }

        public class User
        {
            public ulong GuildId { get; set; }
            public ulong DiscordId { get; set; }
            public int PermissionTier { get; set; }
        }

        public class CommandMetaData
        {
            public ulong GuildId { get; set; }
            public string CommandName { get; set; } = string.Empty;
            public int PermissionTier { get; set; }
        }

        public class GuildSetting
        {
            public ulong GuildId { get; set; }

            /// <summary>The guild's command identifier override; null means the global default applies.</summary>
            public string? CommandIdentifier { get; set; }

            /// <summary>The tier the MCP operator agent acts at in this guild; null = the lowest-tier default.</summary>
            public int? OperatorAgentTier { get; set; }

            /// <summary>The channel the scheduled quote of the day publishes to; null = the feature is off for this guild.</summary>
            public ulong? QuoteOfTheDayChannelId { get; set; }

            /// <summary>The publication message template; null = the default wording.</summary>
            public string? QuoteOfTheDayTemplate { get; set; }

            /// <summary>The publication interval in minutes; null = 24 hours.</summary>
            public int? QuoteOfTheDayIntervalMinutes { get; set; }

            /// <summary>The UTC instant the schedule is anchored to; null = 00:00 UTC (epoch-aligned).</summary>
            public DateTimeOffset? QuoteOfTheDayAnchorUtc { get; set; }

            /// <summary>Per-tier cooldown overrides in seconds; null = inherit the global default.</summary>
            public int? CooldownSecondsTier0 { get; set; }
            public int? CooldownSecondsTier1 { get; set; }
            public int? CooldownSecondsTier2 { get; set; }
            public int? CooldownSecondsTier3 { get; set; }

            /// <summary>The guild's LLM persona override; null = inherit the global persona chain.</summary>
            public string? Persona { get; set; }

            /// <summary>Opt-in: LLM updates triggered from this guild include recent chat from this guild's readable channels; false = no chat is read.</summary>
            public bool LlmIncludeChat { get; set; }

            /// <summary>Opt-in: this guild gets link reposts with fixed-embed mirror links; false = no message is scanned.</summary>
            public bool LinkFixEnabled { get; set; }

            /// <summary>Opt-in: this guild gets occasional LLM participation replies in its allowlisted channels; false = never triggers, reads chat for, or posts.</summary>
            public bool LlmReplyEnabled { get; set; }

            /// <summary>Per-guild daily participation reply cap; null = the configured <c>Llm:Chat:DefaultDailyReplyCap</c>; 0 = unlimited.</summary>
            public int? LlmReplyDailyCap { get; set; }

            /// <summary>The channel new reaction highscores are announced in; null = no announcements.</summary>
            public ulong? ReactionHighscoreChannelId { get; set; }

            /// <summary>The channel the permanent reaction-highscore board post lives in; null = no permanent post.</summary>
            public ulong? ReactionHighscoreBoardChannelId { get; set; }

            /// <summary>The permanent board post's message id, so later board changes edit it in place; null = not created yet.</summary>
            public ulong? ReactionHighscoreBoardMessageId { get; set; }

            /// <summary>The guild's cooldown override for the given tier (0–3, the per-guild configurable tiers); null = inherit the global default.</summary>
            public int? GetCooldownOverride(int tier) => tier switch
            {
                0 => CooldownSecondsTier0,
                1 => CooldownSecondsTier1,
                2 => CooldownSecondsTier2,
                3 => CooldownSecondsTier3,
                _ => null
            };

            /// <summary>Writes the guild's cooldown override for the given tier (no effect outside 0–3; tier 4 is global, configuration-only).</summary>
            public void SetCooldownOverride(int tier, int? seconds)
            {
                switch (tier)
                {
                    case 0: CooldownSecondsTier0 = seconds; break;
                    case 1: CooldownSecondsTier1 = seconds; break;
                    case 2: CooldownSecondsTier2 = seconds; break;
                    case 3: CooldownSecondsTier3 = seconds; break;
                }
            }
        }

        /// <summary>A stored quote, scoped per guild; <see cref="Quote.Number"/> is the per-guild sequential index.</summary>
        public class Quote
        {
            public ulong GuildId { get; set; }

            /// <summary>Per-guild sequential number: MAX(Number) + 1 at creation; never renumbered on removal.</summary>
            public int Number { get; set; }

            public string Text { get; set; } = string.Empty;

            /// <summary>Discord ID of the user who added the quote.</summary>
            public ulong AddedByDiscordId { get; set; }

            /// <summary>Timestamp of the adding message.</summary>
            public DateTime CreatedAt { get; set; }
        }

        /// <summary>A user-defined text response, scoped per guild; dispatched when its name matches an otherwise unknown command token.</summary>
        public class CustomResponse
        {
            public ulong GuildId { get; set; }

            /// <summary>The response name: a single lowercase token of 1–32 characters — lowercase letters, digits, hyphen, underscore.</summary>
            public string Name { get; set; } = string.Empty;

            /// <summary>The reply text (1–1000 characters): plain text only — links are stored verbatim, files are never stored.</summary>
            public string Content { get; set; } = string.Empty;

            /// <summary>Discord ID of the user who last modified the response.</summary>
            public ulong LastModifiedByDiscordId { get; set; }

            public DateTime CreatedAt { get; set; }

            public DateTime UpdatedAt { get; set; }
        }

        /// <summary>A pending reminder, scoped per user: the key carries the owner, so reminders follow them across guilds and direct messages.</summary>
        public class Reminder
        {
            /// <summary>Discord ID of the user the reminder belongs to and is delivered to.</summary>
            public ulong OwnerDiscordId { get; set; }

            /// <summary>Per-owner sequential number: MAX(Number) + 1 at creation; never renumbered on cancellation.</summary>
            public int Number { get; set; }

            /// <summary>The reminder text (1–500 characters).</summary>
            public string Message { get; set; } = string.Empty;

            /// <summary>Due time, always UTC.</summary>
            public DateTimeOffset DueAtUtc { get; set; }

            /// <summary>Recurrence interval for recurring reminders; null = one-shot (the pre-existing rows' value).</summary>
            public TimeSpan? RecurrenceInterval { get; set; }

            /// <summary>Guild the reminder was created in; null when created in a direct message.</summary>
            public ulong? GuildId { get; set; }

            public DateTime CreatedAt { get; set; }

            /// <summary>Set when delivery failed after the bounded retries; null = pending. Failed rows stay for audit but leave the pending set.</summary>
            public DateTimeOffset? FailedAtUtc { get; set; }
        }

        /// <summary>
        /// A global key-value setting: bot-owner-scope state that is not guild- or user-scoped,
        /// persisted across restarts. First key: the operator notification channel id.
        /// </summary>
        public class BotSetting
        {
            public string Key { get; set; } = string.Empty;
            public string? Value { get; set; }
        }

        /// <summary>
        /// A user's ban from using the bot, scoped per guild: while an unexpired record exists,
        /// the pipeline drops the user's invocations in that guild. Expiry null = permanent.
        /// </summary>
        public class BotBan
        {
            public ulong GuildId { get; set; }

            public ulong DiscordId { get; set; }

            /// <summary>Discord ID of the user who created (or last updated) the ban.</summary>
            public ulong BannedByDiscordId { get; set; }

            public DateTime CreatedAt { get; set; }

            /// <summary>When a temporary ban lifts itself; null = permanent.</summary>
            public DateTimeOffset? ExpiresAtUtc { get; set; }
        }

        /// <summary>
        /// One channel of a guild's LLM chat-context allowlist: while a guild has rows, the LLM chat
        /// reader reads only these channels of that guild; no rows = all readable channels.
        /// </summary>
        public class GuildLlmChannel
        {
            public ulong GuildId { get; set; }

            public ulong ChannelId { get; set; }
        }

        /// <summary>
        /// One keyword of a guild's LLM participation keyword trigger, scoped per guild: stored
        /// lowercase and matched case-insensitively as a whole word. The key carries the keyword,
        /// so an already-configured keyword cannot be added twice.
        /// </summary>
        public class GuildLlmKeyword
        {
            public const int MaxKeywordLength = 100;

            public ulong GuildId { get; set; }

            /// <summary>The keyword, lowercase, non-empty, at most 100 characters.</summary>
            public string Keyword { get; set; } = string.Empty;
        }

        /// <summary>
        /// One per-guild override of an <c>Llm:Chat:*</c> participation knob: the key is the knob
        /// name (lowercase), the value the invariant-culture number — validated against the knob's
        /// range when written. The key carries the knob, so one override per knob per guild; a row
        /// absent means the configured default applies.
        /// </summary>
        public class GuildLlmChatSetting
        {
            public const int MaxKeyLength = 64;
            public const int MaxValueLength = 32;

            public ulong GuildId { get; set; }

            /// <summary>The knob name, lowercase, at most 64 characters.</summary>
            public string Key { get; set; } = string.Empty;

            /// <summary>The override value as an invariant-culture number, at most 32 characters.</summary>
            public string Value { get; set; } = string.Empty;
        }

        /// <summary>
        /// A runtime override of the link-repost origin→mirror mapping, global across guilds:
        /// written only by the bot owner (<c>!linkfixmap</c>), layered over the shipped defaults.
        /// </summary>
        public class LinkFixMapping
        {
            /// <summary>The origin host, normalized to lowercase bare form (e.g. <c>x.com</c>).</summary>
            public string OriginHost { get; set; } = string.Empty;

            /// <summary>The mirror host the origin's links are rewritten to (e.g. <c>vxtwitter.com</c>).</summary>
            public string MirrorHost { get; set; } = string.Empty;
        }

        /// <summary>
        /// One tracked emoji of a guild's reaction-highscore board, scoped per guild. The key is the
        /// unicode emoji itself, or the custom emoji's id as a string.
        /// </summary>
        public class TrackedReactionEmoji
        {
            public ulong GuildId { get; set; }

            /// <summary>Unicode emoji string, or the custom emoji id as a string.</summary>
            public string EmojiKey { get; set; } = string.Empty;
        }

        /// <summary>
        /// An alias emoji grouped under a tracked emoji, scoped per guild: reactions with the alias key score
        /// on the group's canonical emoji. The alias may be a custom emoji of another server (usable via nitro).
        /// </summary>
        public class TrackedReactionEmojiAlias
        {

            public ulong GuildId { get; set; }

            /// <summary>Unicode emoji string, or a custom emoji mention form <c>&lt;:name:id&gt;</c> (any server's).</summary>
            public string AliasKey { get; set; } = string.Empty;

            /// <summary>The canonical tracked emoji key this alias scores into.</summary>
            public string GroupKey { get; set; } = string.Empty;
        }

        /// <summary>A message excluded from reaction highscores, scoped per guild; its score rows are retained and suppressed at read.</summary>
        public class ExcludedReactionMessage
        {
            public ulong GuildId { get; set; }

            public ulong MessageId { get; set; }
        }

        /// <summary>
        /// One reaction counted on the highscore board, scoped per guild: adds insert, removals delete.
        /// The emoji key is the raw reacted emoji (an alias stays an alias) — a group's live score counts
        /// distinct reactors over all its keys, so one reactor is one vote per (message, group).
        /// No message content is stored — ids and the emoji key only.
        /// </summary>
        public class ReactionScore
        {
            public ulong GuildId { get; set; }

            public ulong ChannelId { get; set; }

            public ulong MessageId { get; set; }

            /// <summary>The reacted-to message's author; self-reactions never score, so the row is never written for them.</summary>
            public ulong AuthorId { get; set; }

            /// <summary>Unicode emoji string, or the custom emoji id as a string.</summary>
            public string EmojiKey { get; set; } = string.Empty;

            public ulong ReactorId { get; set; }
        }

        /// <summary>
        /// A message's reaction-highscore record per (guild, emoji): the peak score every display shows
        /// (never decreases) and, once the message has held the lead, the bot's announcement post id.
        /// </summary>
        public class ReactionHighscore
        {
            public ulong GuildId { get; set; }

            public string EmojiKey { get; set; } = string.Empty;

            public ulong MessageId { get; set; }

            public ulong ChannelId { get; set; }

            public ulong AuthorId { get; set; }

            /// <summary>Maximum live score the message ever reached for this emoji; updated on adds only.</summary>
            public int PeakScore { get; set; }

            /// <summary>The announcement post's message id in the highscore channel; null while the message has never led.</summary>
            public ulong? AnnouncementPostId { get; set; }
        }

        /// <summary>
        /// A user designated by the bot owner to have a personal assist (§3.26, FR-231): the assist is
        /// not self-service — only allowed users can opt in with <c>!assist on</c>. Keyed by Discord
        /// id, global across guilds (the assist is a 1:1 DM relationship, not guild-scoped).
        /// </summary>
        public class AssistAllowedUser
        {
            /// <summary>Discord ID of the allowed user.</summary>
            public ulong DiscordId { get; set; }

            /// <summary>Discord ID of the bot owner who granted access.</summary>
            public ulong GrantedByDiscordId { get; set; }

            public DateTimeOffset GrantedAtUtc { get; set; }
        }

        /// <summary>
        /// Per-user assist settings (§3.26): opt-in state, persona override, read-only mode,
        /// daily-digest opt-in, and memory-exclusion topics. Keyed by Discord id, global.
        /// </summary>
        public class AssistUserSetting
        {
            public ulong DiscordId { get; set; }

            /// <summary>Opt-in: the assist converses in this user's DMs; false = DMs are never read for the assist.</summary>
            public bool Enabled { get; set; }

            /// <summary>Per-user persona override shaping the assist's personality; null = the global persona chain.</summary>
            public string? Persona { get; set; }

            /// <summary>Read-only mode: the assist converses but takes no actions (no commands, no connectors).</summary>
            public bool ReadOnly { get; set; }

            /// <summary>Opt-in: the assist sends a morning digest DM with reminders, watch tasks, and an observation.</summary>
            public bool DailyDigestEnabled { get; set; }

            /// <summary>UTC hour (0-23) at which the daily digest is sent; null = the configured default.</summary>
            public int? DailyDigestHourUtc { get; set; }

            /// <summary>Comma-separated memory keys/topics the assist must never remember ("never remember X").</summary>
            public string? MemoryExclusions { get; set; }

            /// <summary>Opt-in: the assist may read the user's recent messages in mutual guilds for context (FR-251).</summary>
            public bool CrossGuildAware { get; set; }

            /// <summary>Opt-in: the assist may invoke tools on registered MCP connectors for this user (FR-252). Default off — connector invocation is reachable from untrusted DM content via model-emitted markers, so it is gated per user.</summary>
            public bool ConnectorsEnabled { get; set; }
        }

        /// <summary>
        /// One message of a user's assist DM thread (§3.26, FR-234): the conversation history the assist
        /// reads for context. Raw DM content is persisted here as the conversation record — the
        /// FR-159 exception is that LLM-derived summaries (AssistMemory) may also be persisted.
        /// </summary>
        public class AssistMessage
        {
            public long Id { get; set; }

            /// <summary>Discord ID of the user whose DM thread this message belongs to.</summary>
            public ulong DiscordId { get; set; }

            public DateTimeOffset TimestampUtc { get; set; }

            /// <summary>"user" or "assistant".</summary>
            public string Role { get; set; } = string.Empty;

            /// <summary>The message content; for attachments, a description of what was shared.</summary>
            public string Content { get; set; } = string.Empty;

            /// <summary>The Discord message id, for reaction-feedback correlation; null for proactive assist messages.</summary>
            public ulong? DiscordMessageId { get; set; }

            /// <summary>Feedback signal from reactions: +1 for 👍, -1 for 👎, 0 for none. Feeds the summarization job.</summary>
            public int FeedbackSignal { get; set; }
        }

        /// <summary>
        /// One remembered fact or preference of a user's assist (§3.26, FR-235): LLM-derived summaries
        /// persisted across conversations. The FR-159 exception — raw DM content is never stored as
        /// memory, only model-derived summaries.
        /// </summary>
        public class AssistMemory
        {
            public const int MaxKeyLength = 100;
            public const int MaxValueLength = 2000;

            /// <summary>Discord ID of the user this memory belongs to.</summary>
            public ulong DiscordId { get; set; }

            /// <summary>The memory key (a short lowercase label, e.g. "likes-coffee").</summary>
            public string Key { get; set; } = string.Empty;

            /// <summary>The remembered fact or preference.</summary>
            public string Value { get; set; } = string.Empty;

            public DateTimeOffset UpdatedAtUtc { get; set; }
        }

        /// <summary>
        /// One proactive watch/monitoring task of a user's assist (§3.26, D3): "watch for X",
        /// "follow up on Y", "check this site for updates". The assist acts on these without being asked.
        /// </summary>
        public class AssistWatchTask
        {
            public long Id { get; set; }

            /// <summary>Discord ID of the user this task belongs to.</summary>
            public ulong DiscordId { get; set; }

            /// <summary>The task description (what to watch or follow up on).</summary>
            public string Description { get; set; } = string.Empty;

            /// <summary>"watch" (periodic re-check) or "followup" (one-shot reach-out).</summary>
            public string Kind { get; set; } = string.Empty;

            /// <summary>For "watch" tasks: the URL to periodically re-fetch; null for non-web tasks.</summary>
            public string? WatchUrl { get; set; }

            /// <summary>For "watch" tasks: the last fetched content hash, to detect changes.</summary>
            public string? LastContentHash { get; set; }

            /// <summary>How often a "watch" task re-checks, in minutes.</summary>
            public int CheckIntervalMinutes { get; set; } = 60;

            public DateTimeOffset CreatedAtUtc { get; set; }

            public DateTimeOffset? LastCheckedAtUtc { get; set; }

            /// <summary>Set when the task is done or cancelled; null = active.</summary>
            public DateTimeOffset? CompletedAtUtc { get; set; }
        }

        /// <summary>
        /// One external MCP server registered by the bot owner (§3.26, D4): tools the assist can call
        /// on the user's behalf. Tokens are stored as secrets, never in this row.
        /// </summary>
        public class AssistConnector
        {
            public const int MaxNameLength = 64;
            public const int MaxUrlLength = 500;

            /// <summary>The connector name (lowercase, unique).</summary>
            public string Name { get; set; } = string.Empty;

            /// <summary>The MCP server URL.</summary>
            public string Url { get; set; } = string.Empty;

            /// <summary>Reference to the secret holding the auth token (a BotSetting key); null = no auth.</summary>
            public string? TokenSecretKey { get; set; }

            /// <summary>Comma-separated tool names the owner has disabled on this connector (case-insensitive); null/empty = every tool allowed.</summary>
            public string? DisabledTools { get; set; }

            public DateTimeOffset CreatedAtUtc { get; set; }

            /// <summary>Whether the owner has disabled this tool on the connector (FR-243).</summary>
            public bool IsToolDisabled(string toolName) =>
                DisabledTools?
                    .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Contains(toolName, StringComparer.OrdinalIgnoreCase) == true;

            /// <summary>Adds or removes a tool name in the disabled set (FR-243).</summary>
            public void SetToolDisabled(string toolName, bool disabled)
            {
                var tools = DisabledTools?
                    .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .ToList() ?? [];
                tools.RemoveAll(row => string.Equals(row, toolName, StringComparison.OrdinalIgnoreCase));
                if (disabled)
                    tools.Add(toolName);
                DisabledTools = tools.Count == 0 ? null : string.Join(",", tools);
            }
        }
    }
}
