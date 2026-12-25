using System.Diagnostics.CodeAnalysis;
using HambotV2.Backups;
using HambotV2.Commands.QuoteCommands;
using HambotV2.Commands.ReminderCommands;
using HambotV2.Connections;
using HambotV2.LinkFix;
using HambotV2.Llm;
using HambotV2.Maintenance;
using HambotV2.QuoteOfTheDay;
using HambotV2.ReactionHighscores;
using HambotV2.Scheduling;
using HambotV2.Watchdog;

namespace HambotV2.Commands
{
    internal class CommandService : ICommandService
    {
        /// <summary>Shared with the scheduled-message commands and the delivery loops; production DI supplies the one singleton.</summary>
        private readonly IScheduledDeliverySignal _deliverySignal;

        /// <summary>Backup & stability dependencies, resolved by production DI and passed through the registration chain.</summary>
        private readonly IBackupManager? _backupManager;
        private readonly IMaintenanceMode? _maintenanceMode;
        private readonly INotificationPublisher? _notificationPublisher;
        private readonly INotificationChannelStore? _notificationChannelStore;
        private readonly IHealthSnapshotProvider? _healthSnapshotProvider;

        /// <summary>Presence & profile identity dependencies, same treatment as the backup & stability set.</summary>
        private readonly IPresenceService? _presenceService;
        private readonly IHttpContentDownloader? _httpContentDownloader;

        /// <summary>
        /// The recurring-reminder limits, parsed from the optional <c>Reminders</c>
        /// configuration section; defaults apply when no configuration is supplied (tests).
        /// </summary>
        private readonly ReminderSettings _reminderSettings;

        /// <summary>
        /// The quote-of-the-day deployment limit, parsed from the optional <c>QuoteOfTheDay</c>
        /// configuration section; defaults apply when no configuration is supplied (tests).
        /// </summary>
        private readonly QuoteOfTheDaySettings _quoteOfTheDaySettings;

        /// <summary>The quote search backlog shared with the pagination button handler; production DI supplies the one singleton.</summary>
        private readonly QuoteSearchBacklog _quoteSearchBacklog;

        /// <summary>Channel lookup over the shared gateway client, resolved by production DI; null keeps the registry usable in tests (channel validation is then skipped).</summary>
        private readonly IGuildChannelLookup? _guildChannelLookup;

        /// <summary>The LLM gate, resolved by production DI; null keeps the registry usable in tests (the LLM commands then report "not configured").</summary>
        private readonly ILlmGate? _llmGate;

        /// <summary>The parsed <c>Llm</c> configuration section; defaults apply when no configuration is supplied (tests).</summary>
        private readonly LlmSettings _llmSettings;

        /// <summary>The LLM update loop (manual <c>!llmupdate</c> trigger), resolved by production DI; null keeps the registry usable in tests.</summary>
        private readonly ILlmUpdateService? _llmUpdateService;

        /// <summary>The runtime LLM job intervals, resolved by production DI; null keeps the registry usable in tests (the command then derives them from the settings).</summary>
        private readonly LlmRuntimeOptions? _runtimeOptions;

        /// <summary>The link-repost mapping store, resolved by production DI; null keeps the registry usable in tests (the command then reports "not configured").</summary>
        private readonly ILinkMappingStore? _linkMappingStore;

        /// <summary>The link-repost bounds, parsed from the optional <c>LinkFix</c> configuration section; defaults apply when no configuration is supplied (tests).</summary>
        private readonly LinkFixSettings _linkFixSettings;

        /// <summary>The reaction-highscore bounds, parsed from the optional <c>ReactionHighscores</c> configuration section; defaults apply when no configuration is supplied (tests).</summary>
        private readonly ReactionHighscoresSettings _reactionHighscoresSettings;

        /// <summary>The reaction-highscore intake/poster service, resolved by production DI; null keeps the registry usable in tests (the commands then report "not configured").</summary>
        private readonly ReactionHighscoreService? _reactionHighscoreService;

        /// <summary>The parsed <c>Llm:Assist</c> configuration section; defaults apply when no configuration is supplied (tests).</summary>
        private readonly AssistSettings _assistSettings;

        /// <summary>The MCP connector client, resolved by production DI; null keeps the registry usable in tests (session invalidation on connector removal is then skipped).</summary>
        private readonly IAssistConnectorClient? _connectorClient;

        /// <summary>
        /// The signal defaults to an isolated instance, and the backup & stability and presence dependencies to null, which
        /// keeps the registry usable in tests that do not exercise those features (the affected
        /// commands then report "not configured" if actually executed).
        /// </summary>
        public CommandService(
            IScheduledDeliverySignal? deliverySignal = null,
            IBackupManager? backupManager = null,
            IMaintenanceMode? maintenanceMode = null,
            INotificationPublisher? notificationPublisher = null,
            INotificationChannelStore? notificationChannelStore = null,
            IHealthSnapshotProvider? healthSnapshotProvider = null,
            IPresenceService? presenceService = null,
            IHttpContentDownloader? httpContentDownloader = null,
            IConfiguration? configuration = null,
            QuoteSearchBacklog? quoteSearchBacklog = null,
            IGuildChannelLookup? guildChannelLookup = null,
            ILlmGate? llmGate = null,
            ILlmUpdateService? llmUpdateService = null,
            LlmRuntimeOptions? runtimeOptions = null,
            ILinkMappingStore? linkMappingStore = null,
            LinkFixSettings? linkFixSettings = null,
            ReactionHighscoresSettings? reactionHighscoresSettings = null,
            ReactionHighscoreService? reactionHighscoreService = null,
            IAssistConnectorClient? connectorClient = null)
        {
            _deliverySignal = deliverySignal ?? new ScheduledDeliverySignal();
            _backupManager = backupManager;
            _maintenanceMode = maintenanceMode;
            _notificationPublisher = notificationPublisher;
            _notificationChannelStore = notificationChannelStore;
            _healthSnapshotProvider = healthSnapshotProvider;
            _presenceService = presenceService;
            _httpContentDownloader = httpContentDownloader;
            _reminderSettings = ReminderSettings.FromConfiguration(configuration);
            _quoteOfTheDaySettings = QuoteOfTheDaySettings.FromConfiguration(configuration);
            _quoteSearchBacklog = quoteSearchBacklog ?? new QuoteSearchBacklog();
            _guildChannelLookup = guildChannelLookup;
            _llmGate = llmGate;
            _llmSettings = LlmSettings.FromConfiguration(configuration);
            _llmUpdateService = llmUpdateService;
            _runtimeOptions = runtimeOptions;
            _linkMappingStore = linkMappingStore;
            _linkFixSettings = linkFixSettings ?? LinkFixSettings.FromConfiguration(configuration);
            _reactionHighscoresSettings = reactionHighscoresSettings ?? ReactionHighscoresSettings.FromConfiguration(configuration);
            _reactionHighscoreService = reactionHighscoreService;
            _assistSettings = AssistSettings.FromConfiguration(configuration);
            _connectorClient = connectorClient;
        }

        public Dictionary<string, ICommand> Commands { get; } = new();

        /// <summary>True once the built-in commands have been registered; guards the lazy registration in <see cref="TryGetCommand"/>.</summary>
        public bool CommandsRegistered { get; private set; }

        public void RegisterCommands()
        {
            RegisterAllCommands.RegisterCommands(this, _deliverySignal, _backupManager, _maintenanceMode, _notificationPublisher, _notificationChannelStore, _healthSnapshotProvider, _presenceService, _httpContentDownloader, _reminderSettings, _quoteOfTheDaySettings, _quoteSearchBacklog, _guildChannelLookup, _llmGate, _llmSettings, _llmUpdateService, _runtimeOptions, _linkMappingStore, _linkFixSettings, _reactionHighscoresSettings, _reactionHighscoreService, _assistSettings, _connectorClient);
            CommandsRegistered = true;
        }

        public void RegisterCommand(string commandName, ICommand command)
        {
            // The single chokepoint for the command contract: a command without help text, with a
            // non-lowercase name, or with an invalid default tier never enters the registry.
            if (string.IsNullOrWhiteSpace(commandName))
                throw new ArgumentException("Command names must not be empty.", nameof(commandName));

            if (commandName != commandName.ToLowerInvariant())
                throw new ArgumentException($"Command name '{commandName}' must be lowercase (lookup lowercases input).", nameof(commandName));

            if (string.IsNullOrWhiteSpace(command.Description))
                throw new ArgumentException($"Command '{commandName}' must declare a non-empty Description for the help system.", nameof(command));

            if (string.IsNullOrWhiteSpace(command.Usage))
                throw new ArgumentException($"Command '{commandName}' must declare a non-empty Usage for the help system.", nameof(command));

            if (!PermissionTier.IsValid(command.DefaultPermissionTier))
                throw new ArgumentException($"Command '{commandName}' declares invalid default permission tier {command.DefaultPermissionTier}.", nameof(command));

            if (!CommandCategories.IsValid(command.Category))
                throw new ArgumentException($"Command '{commandName}' declares an undefined category.", nameof(command));

            Commands.Add(commandName, command);
        }

        public bool TryGetCommand(string content, string identifier, [NotNullWhen(true)] out ICommand? command)
        {
            if (!CommandsRegistered)
                RegisterCommands();

            command = null;
            return CommandParsing.TryGetCommandName(content, identifier, out string commandName)
                && Commands.TryGetValue(commandName, out command);
        }

        public bool IsIdentifierOnlyMessage(string content, string identifier)
        {
            return CommandParsing.IsIdentifierOnly(content, identifier);
        }
    }
}
