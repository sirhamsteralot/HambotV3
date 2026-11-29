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

        private static int Int(IConfiguration? configuration, string key, int defaultValue, int minimum) =>
            int.TryParse(configuration?[key], out int value) && value >= minimum ? value : defaultValue;

        private static double Probability(IConfiguration? configuration, string key, double defaultValue) =>
            double.TryParse(configuration?[key], out double value) && value > 0 && value <= 1 ? value : defaultValue;

        private static double Factor(IConfiguration? configuration, string key, double defaultValue) =>
            double.TryParse(configuration?[key], out double value) && value > 0 ? value : defaultValue;
    }
}
