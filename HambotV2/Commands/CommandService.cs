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

        private readonly IBackupManager? _backupManager;
        private readonly IMaintenanceMode? _maintenanceMode;
        private readonly INotificationPublisher? _notificationPublisher;
        private readonly INotificationChannelStore? _notificationChannelStore;
        private readonly IHealthSnapshotProvider? _healthSnapshotProvider;

        private readonly IPresenceService? _presenceService;
        private readonly IHttpContentDownloader? _httpContentDownloader;

        /// <summary>Parsed from the optional <c>Reminders</c> section; defaults apply when no configuration is supplied (tests).</summary>
        private readonly ReminderSettings _reminderSettings;

        /// <summary>Parsed from the optional <c>QuoteOfTheDay</c> section; defaults apply when no configuration is supplied (tests).</summary>
        private readonly QuoteOfTheDaySettings _quoteOfTheDaySettings;

        /// <summary>The quote search backlog shared with the pagination button handler; production DI supplies the one singleton.</summary>
        private readonly QuoteSearchBacklog _quoteSearchBacklog;

        /// <summary>Null keeps the registry usable in tests (channel validation is then skipped).</summary>
        private readonly IGuildChannelLookup? _guildChannelLookup;

        /// <summary>Null keeps the registry usable in tests (the LLM commands then report "not configured").</summary>
        private readonly ILlmGate? _llmGate;

        /// <summary>Parsed from the optional <c>Llm</c> section; defaults apply when no configuration is supplied (tests).</summary>
        private readonly LlmSettings _llmSettings;

        /// <summary>The manual <c>!llmupdate</c> trigger; null keeps the registry usable in tests.</summary>
        private readonly ILlmUpdateService? _llmUpdateService;

        /// <summary>Null keeps the registry usable in tests (the command then derives the intervals from the settings).</summary>
        private readonly LlmRuntimeOptions? _runtimeOptions;

        /// <summary>Null keeps the registry usable in tests (the command then reports "not configured").</summary>
        private readonly ILinkMappingStore? _linkMappingStore;

        /// <summary>Parsed from the optional <c>LinkFix</c> section; defaults apply when no configuration is supplied (tests).</summary>
        private readonly LinkFixSettings _linkFixSettings;

        /// <summary>Parsed from the optional <c>ReactionHighscores</c> section; defaults apply when no configuration is supplied (tests).</summary>
        private readonly ReactionHighscoresSettings _reactionHighscoresSettings;

        /// <summary>Null keeps the registry usable in tests (the commands then report "not configured").</summary>
        private readonly ReactionHighscoreService? _reactionHighscoreService;

        /// <summary>Optional dependencies default to null (the signal to an isolated instance), keeping the registry usable in tests; affected commands report "not configured" if executed.</summary>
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
            ReactionHighscoreService? reactionHighscoreService = null)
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
        }

        public Dictionary<string, ICommand> Commands { get; } = new();

        /// <summary>True once the built-in commands have been registered; guards the lazy registration in <see cref="TryGetCommand"/>.</summary>
        public bool CommandsRegistered { get; private set; }

        public void RegisterCommands()
        {
            RegisterAllCommands.RegisterCommands(this, _deliverySignal, _backupManager, _maintenanceMode, _notificationPublisher, _notificationChannelStore, _healthSnapshotProvider, _presenceService, _httpContentDownloader, _reminderSettings, _quoteOfTheDaySettings, _quoteSearchBacklog, _guildChannelLookup, _llmGate, _llmSettings, _llmUpdateService, _runtimeOptions, _linkMappingStore, _linkFixSettings, _reactionHighscoresSettings, _reactionHighscoreService);
            CommandsRegistered = true;
        }

        public void RegisterCommand(string commandName, ICommand command)
        {
            // The single chokepoint for the command contract before a command enters the registry.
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
