using System.Globalization;

namespace HambotV2.Llm
{
    /// <summary>
    /// The optional <c>Llm</c> configuration section. A missing or invalid entry falls back to
    /// the shipped default — a typo degrades to the default instead of breaking startup. The API
    /// key is the only value that gates activity: an absent key (or a zero daily budget) means
    /// every LLM feature is inactive.
    /// </summary>
    internal sealed record LlmSettings
    {
        internal const string DefaultModel = "mistral-small-latest";
        internal const int DefaultIntervalMinutes = 60;
        internal const int DefaultMaxChatMessages = 20;
        internal const int DefaultMaxChatCharacters = 4000;
        internal const int DefaultMaxAgeHours = 24;
        internal const int DefaultDailyRequestBudget = 500;

        /// <summary>The Mistral API key (a secret — never in appsettings.json); null = inactive.</summary>
        public string? ApiKey { get; init; }

        public string Model { get; init; } = DefaultModel;

        /// <summary>The chat-participation model from <c>Llm:Chat:Model</c>; null = inherit the global chain.</summary>
        public string? ChatModel { get; init; }

        /// <summary>The presence-update model from <c>Llm:PresenceUpdates:Model</c>; null = inherit the global chain.</summary>
        public string? PresenceUpdatesModel { get; init; }

        /// <summary>The bio-update model from <c>Llm:BioUpdates:Model</c>; null = inherit the global chain.</summary>
        public string? BioUpdatesModel { get; init; }

        /// <summary>The personal-assist model from <c>Llm:Assist:Model</c>; null = inherit the global chain.</summary>
        public string? DotModel { get; init; }

        /// <summary>This surface's configured model, or null when unset (inherit the global model chain).</summary>
        public string? SurfaceModel(LlmSurface surface) => surface switch
        {
            LlmSurface.Chat => ChatModel,
            LlmSurface.Presence => PresenceUpdatesModel,
            LlmSurface.Assist => DotModel,
            _ => BioUpdatesModel
        };

        /// <summary>The persona override from configuration; null = the shipped default seed.</summary>
        public string? Persona { get; init; }

        public bool PresenceUpdatesEnabled { get; init; }

        public int PresenceUpdatesIntervalMinutes { get; init; } = DefaultIntervalMinutes;

        public int ChatContextMaxMessages { get; init; } = DefaultMaxChatMessages;

        public int ChatContextMaxCharacters { get; init; } = DefaultMaxChatCharacters;

        /// <summary>Messages older than this many hours (UTC now) are dropped from the chat context before the caps; floor 1.</summary>
        public int ChatContextMaxAgeHours { get; init; } = DefaultMaxAgeHours;

        public bool BioUpdatesEnabled { get; init; }

        public int BioUpdatesIntervalMinutes { get; init; } = DefaultIntervalMinutes;

        /// <summary>Per-UTC-day request hard stop; 0 disables the feature set like an absent key.</summary>
        public int DailyRequestBudget { get; init; } = DefaultDailyRequestBudget;

        /// <summary>The chat-participation knobs (<c>Llm:Chat:*</c>, §3.21); absent/invalid → defaults.</summary>
        public LlmChatSettings Chat { get; init; } = new();

        /// <summary>True when an API key is configured and the daily budget is not zero.</summary>
        public bool Active => !string.IsNullOrWhiteSpace(ApiKey) && DailyRequestBudget > 0;

        public static LlmSettings FromConfiguration(IConfiguration? configuration)
        {
            string model = configuration?["Llm:Model"] is { Length: > 0 } configuredModel
                ? configuredModel
                : DefaultModel;

            int intervalMinutes = DefaultIntervalMinutes;
            if (int.TryParse(configuration?["Llm:PresenceUpdates:IntervalMinutes"], out int configuredInterval) && configuredInterval > 0)
                intervalMinutes = configuredInterval;

            int maxMessages = DefaultMaxChatMessages;
            if (int.TryParse(configuration?["Llm:ChatContext:MaxMessages"], out int configuredMessages) && configuredMessages > 0)
                maxMessages = configuredMessages;

            int bioIntervalMinutes = DefaultIntervalMinutes;
            if (int.TryParse(configuration?["Llm:BioUpdates:IntervalMinutes"], out int configuredBioInterval) && configuredBioInterval > 0)
                bioIntervalMinutes = configuredBioInterval;

            int maxCharacters = DefaultMaxChatCharacters;
            if (int.TryParse(configuration?["Llm:ChatContext:MaxCharacters"], out int configuredCharacters) && configuredCharacters > 0)
                maxCharacters = configuredCharacters;

            int maxAgeHours = DefaultMaxAgeHours;
            if (int.TryParse(configuration?["Llm:ChatContext:MaxAgeHours"], out int configuredAge) && configuredAge > 0)
                maxAgeHours = configuredAge;

            int budget = DefaultDailyRequestBudget;
            if (int.TryParse(configuration?["Llm:DailyRequestBudget"], out int configuredBudget) && configuredBudget >= 0)
                budget = configuredBudget;

            return new LlmSettings
            {
                ApiKey = configuration?["Llm:ApiKey"],
                Model = model,
                ChatModel = configuration?["Llm:Chat:Model"] is { Length: > 0 } chatModel ? chatModel : null,
                PresenceUpdatesModel = configuration?["Llm:PresenceUpdates:Model"] is { Length: > 0 } presenceModel ? presenceModel : null,
                BioUpdatesModel = configuration?["Llm:BioUpdates:Model"] is { Length: > 0 } bioModel ? bioModel : null,
                DotModel = configuration?["Llm:Assist:Model"] is { Length: > 0 } dotModel ? dotModel : null,
                Persona = configuration?["Llm:Persona"],
                PresenceUpdatesEnabled = bool.TryParse(configuration?["Llm:PresenceUpdates:Enabled"], out bool presence) && presence,
                PresenceUpdatesIntervalMinutes = intervalMinutes,
                ChatContextMaxMessages = maxMessages,
                ChatContextMaxCharacters = maxCharacters,
                ChatContextMaxAgeHours = maxAgeHours,
                BioUpdatesEnabled = bool.TryParse(configuration?["Llm:BioUpdates:Enabled"], out bool bio) && bio,
                BioUpdatesIntervalMinutes = bioIntervalMinutes,
                DailyRequestBudget = budget,
                Chat = LlmChatSettings.FromConfiguration(configuration)
            };
        }
    }

    /// <summary>
    /// The <c>Llm:Chat:*</c> configuration of the chat-participation feature (§3.21): the periodic
    /// check interval, the probability model, the activity window/burst, the hard bounds, the
    /// context size, and the default per-guild daily reply cap. Absent or invalid → shipped default.
    /// </summary>
    internal sealed record LlmChatSettings
    {
        public const int DefaultCheckIntervalMinutes = 15;
        public const double DefaultMentionProbability = 0.6;
        public const double DefaultKeywordProbability = 0.4;
        public const double DefaultPeriodicProbability = 0.08;
        public const double DefaultMaxProbability = 0.9;
        public const double DefaultQuestionBoost = 1.5;
        public const int DefaultAuthorRotationMinutes = 60;
        public const double DefaultAuthorRotationFactor = 0.5;
        public const int DefaultActivityWindowMinutes = 60;
        public const int DefaultBurstMessages = 5;
        public const int DefaultBurstWindowMinutes = 2;
        public const int DefaultMinMessagesBetweenReplies = 10;
        public const int DefaultMinMinutesBetweenReplies = 30;
        public const int DefaultChannelCooldownMinutes = 10;
        public const int DefaultContextMessages = 5;
        public const int ShippedDailyReplyCap = 20;

        /// <summary>Periodic-trigger job interval; floor 1 minute.</summary>
        public int CheckIntervalMinutes { get; init; } = DefaultCheckIntervalMinutes;

        /// <summary>Base probability for a mention (@/name/reply-to-bot) candidate.</summary>
        public double MentionProbability { get; init; } = DefaultMentionProbability;

        /// <summary>Base probability for a keyword candidate.</summary>
        public double KeywordProbability { get; init; } = DefaultKeywordProbability;

        /// <summary>Base probability for a periodic candidate.</summary>
        public double PeriodicProbability { get; init; } = DefaultPeriodicProbability;

        /// <summary>Cap on the rolled probability.</summary>
        public double MaxProbability { get; init; } = DefaultMaxProbability;

        /// <summary>Multiplier when the triggering message ends with a question mark.</summary>
        public double QuestionBoost { get; init; } = DefaultQuestionBoost;

        public int AuthorRotationMinutes { get; init; } = DefaultAuthorRotationMinutes;

        /// <summary>Multiplier when the bot replied to the same author within <see cref="AuthorRotationMinutes"/>.</summary>
        public double AuthorRotationFactor { get; init; } = DefaultAuthorRotationFactor;

        /// <summary>Rolling activity window; a restart resets the in-memory counters.</summary>
        public int ActivityWindowMinutes { get; init; } = DefaultActivityWindowMinutes;

        public int BurstMessages { get; init; } = DefaultBurstMessages;

        public int BurstWindowMinutes { get; init; } = DefaultBurstWindowMinutes;

        public int MinMessagesBetweenReplies { get; init; } = DefaultMinMessagesBetweenReplies;

        public int MinMinutesBetweenReplies { get; init; } = DefaultMinMinutesBetweenReplies;

        public int ChannelCooldownMinutes { get; init; } = DefaultChannelCooldownMinutes;

        /// <summary>Newest same-channel messages added to the prompt besides the triggering message.</summary>
        public int ContextMessages { get; init; } = DefaultContextMessages;

        /// <summary>Default of the per-guild daily reply cap; 0 = unlimited.</summary>
        public int DefaultDailyReplyCap { get; init; } = ShippedDailyReplyCap;

        public static LlmChatSettings FromConfiguration(IConfiguration? configuration)
        {
            return new LlmChatSettings
            {
                CheckIntervalMinutes = Int(configuration, "Llm:Chat:CheckIntervalMinutes", DefaultCheckIntervalMinutes, minimum: 1),
                MentionProbability = Probability(configuration, "Llm:Chat:MentionProbability", DefaultMentionProbability),
                KeywordProbability = Probability(configuration, "Llm:Chat:KeywordProbability", DefaultKeywordProbability),
                PeriodicProbability = Probability(configuration, "Llm:Chat:PeriodicProbability", DefaultPeriodicProbability),
                MaxProbability = Probability(configuration, "Llm:Chat:MaxProbability", DefaultMaxProbability),
                QuestionBoost = Factor(configuration, "Llm:Chat:QuestionBoost", DefaultQuestionBoost),
                AuthorRotationMinutes = Int(configuration, "Llm:Chat:AuthorRotationMinutes", DefaultAuthorRotationMinutes, minimum: 1),
                AuthorRotationFactor = Factor(configuration, "Llm:Chat:AuthorRotationFactor", DefaultAuthorRotationFactor),
                ActivityWindowMinutes = Int(configuration, "Llm:Chat:ActivityWindowMinutes", DefaultActivityWindowMinutes, minimum: 1),
                BurstMessages = Int(configuration, "Llm:Chat:BurstMessages", DefaultBurstMessages, minimum: 1),
                BurstWindowMinutes = Int(configuration, "Llm:Chat:BurstWindowMinutes", DefaultBurstWindowMinutes, minimum: 1),
                MinMessagesBetweenReplies = Int(configuration, "Llm:Chat:MinMessagesBetweenReplies", DefaultMinMessagesBetweenReplies, minimum: 1),
                MinMinutesBetweenReplies = Int(configuration, "Llm:Chat:MinMinutesBetweenReplies", DefaultMinMinutesBetweenReplies, minimum: 1),
                ChannelCooldownMinutes = Int(configuration, "Llm:Chat:ChannelCooldownMinutes", DefaultChannelCooldownMinutes, minimum: 1),
                ContextMessages = Int(configuration, "Llm:Chat:ContextMessages", DefaultContextMessages, minimum: 1),
                DefaultDailyReplyCap = Int(configuration, "Llm:Chat:DefaultDailyReplyCap", ShippedDailyReplyCap, minimum: 0)
            };
        }

        /// <summary>
        /// The tweakable participation knobs — every <c>Llm:Chat:*</c> value except
        /// <see cref="CheckIntervalMinutes"/> (the global job cadence, not per-guild) and
        /// <see cref="DefaultDailyReplyCap"/> (has its own command, <c>llmreplycap</c>). Names are lowercase.
        /// </summary>
        public static readonly IReadOnlyList<LlmChatKnob> Knobs = new LlmChatKnob[]
        {
            new("mentionprobability", "Base probability for a mention (@/name/reply-to-bot) candidate (0-1].", LlmChatKnobKind.Probability, 0, chat => chat.MentionProbability, (chat, value) => chat with { MentionProbability = value }),
            new("keywordprobability", "Base probability for a keyword candidate (0-1].", LlmChatKnobKind.Probability, 0, chat => chat.KeywordProbability, (chat, value) => chat with { KeywordProbability = value }),
            new("periodicprobability", "Base probability for a periodic candidate (0-1].", LlmChatKnobKind.Probability, 0, chat => chat.PeriodicProbability, (chat, value) => chat with { PeriodicProbability = value }),
            new("maxprobability", "Cap on the rolled probability (0-1].", LlmChatKnobKind.Probability, 0, chat => chat.MaxProbability, (chat, value) => chat with { MaxProbability = value }),
            new("questionboost", "Multiplier when the triggering message ends with a question mark (>0).", LlmChatKnobKind.Factor, 0, chat => chat.QuestionBoost, (chat, value) => chat with { QuestionBoost = value }),
            new("authorrotationminutes", "Minutes after replying to an author before that author is dampened no more (>=1).", LlmChatKnobKind.Int, 1, chat => chat.AuthorRotationMinutes, (chat, value) => chat with { AuthorRotationMinutes = (int)value }),
            new("authorrotationfactor", "Multiplier when the bot replied to the same author within the rotation window (>0).", LlmChatKnobKind.Factor, 0, chat => chat.AuthorRotationFactor, (chat, value) => chat with { AuthorRotationFactor = value }),
            new("activitywindowminutes", "Rolling activity window; a restart resets the in-memory counters (>=1).", LlmChatKnobKind.Int, 1, chat => chat.ActivityWindowMinutes, (chat, value) => chat with { ActivityWindowMinutes = (int)value }),
            new("burstmessages", "Messages within the burst window that force the hot activity tier (>=1).", LlmChatKnobKind.Int, 1, chat => chat.BurstMessages, (chat, value) => chat with { BurstMessages = (int)value }),
            new("burstwindowminutes", "Burst detection window in minutes (>=1).", LlmChatKnobKind.Int, 1, chat => chat.BurstWindowMinutes, (chat, value) => chat with { BurstWindowMinutes = (int)value }),
            new("minmessagesbetweenreplies", "Minimum human messages between two participation replies (>=1).", LlmChatKnobKind.Int, 1, chat => chat.MinMessagesBetweenReplies, (chat, value) => chat with { MinMessagesBetweenReplies = (int)value }),
            new("minminutesbetweenreplies", "Minimum minutes between two participation replies (>=1).", LlmChatKnobKind.Int, 1, chat => chat.MinMinutesBetweenReplies, (chat, value) => chat with { MinMinutesBetweenReplies = (int)value }),
            new("channelcooldownminutes", "Minimum minutes since the bot's last reply in that channel (>=1).", LlmChatKnobKind.Int, 1, chat => chat.ChannelCooldownMinutes, (chat, value) => chat with { ChannelCooldownMinutes = (int)value }),
            new("contextmessages", "Newest same-channel messages added to the prompt besides the triggering message (>=1).", LlmChatKnobKind.Int, 1, chat => chat.ContextMessages, (chat, value) => chat with { ContextMessages = (int)value })
        };

        /// <summary>The knob with the given name (case-insensitive), or null when no such knob exists.</summary>
        public static LlmChatKnob? FindKnob(string? name) =>
            name is null ? null : Knobs.FirstOrDefault(knob => string.Equals(knob.Name, name, StringComparison.OrdinalIgnoreCase));

        /// <summary>Lays per-guild override rows (knob name → raw value) over these configured defaults; rows with an unknown knob or an out-of-range value are ignored.</summary>
        public LlmChatSettings ApplyOverrides(IEnumerable<KeyValuePair<string, string>> overrides)
        {
            LlmChatSettings result = this;
            foreach (var (key, raw) in overrides)
            {
                if (FindKnob(key) is { } knob && knob.Parse(raw) is { } value)
                    result = knob.Apply(result, value);
            }
            return result;
        }

        private static int Int(IConfiguration? configuration, string key, int defaultValue, int minimum) =>
            int.TryParse(configuration?[key], out int value) && value >= minimum ? value : defaultValue;

        private static double Probability(IConfiguration? configuration, string key, double defaultValue) =>
            double.TryParse(configuration?[key], out double value) && value > 0 && value <= 1 ? value : defaultValue;

        private static double Factor(IConfiguration? configuration, string key, double defaultValue) =>
            double.TryParse(configuration?[key], out double value) && value > 0 ? value : defaultValue;
    }

    /// <summary>The value kind of a participation knob — drives parsing and formatting.</summary>
    internal enum LlmChatKnobKind
    {
        /// <summary>A whole number ≥ the knob's minimum.</summary>
        Int,
        /// <summary>A probability in (0, 1].</summary>
        Probability,
        /// <summary>A multiplier &gt; 0.</summary>
        Factor
    }

    /// <summary>
    /// One tweakable participation knob: its lowercase name, a help line, the valid range, and how
    /// to read it from — and apply an override on — an <see cref="LlmChatSettings"/>.
    /// </summary>
    internal sealed record LlmChatKnob(
        string Name,
        string Description,
        LlmChatKnobKind Kind,
        int Min,
        Func<LlmChatSettings, double> Get,
        Func<LlmChatSettings, double, LlmChatSettings> Apply)
    {
        /// <summary>The value parsed against the kind's range (invariant culture), or null when invalid.</summary>
        public double? Parse(string? text)
        {
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                return null;
            return Kind switch
            {
                LlmChatKnobKind.Int => value >= Min && value == Math.Floor(value) ? value : null,
                LlmChatKnobKind.Probability => value > 0 && value <= 1 ? value : null,
                _ => value > 0 ? value : null
            };
        }

        /// <summary>The invariant-culture string form stored as the override value.</summary>
        public string Format(double value) =>
            Kind == LlmChatKnobKind.Int
                ? ((int)value).ToString(CultureInfo.InvariantCulture)
                : value.ToString(CultureInfo.InvariantCulture);
    }
}
