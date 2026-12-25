using HambotV2.Backups;
using HambotV2.Llm;
using HambotV2.Maintenance;
using HambotV2.Scheduling;

namespace HambotV2.Watchdog
{
    /// <summary>
    /// Alerts the bot owner (DM + notification channel) on operator-relevant degradation: rising-edge alert, re-alert at most once per interval, recovery announced once; without a configured owner, logs only. See docs/software-design.md §3.13.
    /// </summary>
    internal sealed class WatchdogService : BackgroundService
    {
        internal const int DefaultCheckIntervalMinutes = 5;
        internal const int DefaultGatewayDownAlertMinutes = 10;
        internal const int DefaultReAlertMinutes = 60;
        internal const int DefaultOverdueGraceMinutes = 60;

        private readonly IGatewayStatus _gateway;
        private readonly IMaintenanceMode _maintenanceMode;
        private readonly IBackupStatusReader _backupStatus;
        private readonly INotificationPublisher _publisher;
        private readonly IOperatorNotificationSender _sender;
        private readonly IConfiguration _configuration;
        private readonly TimeProvider _timeProvider;
        private readonly ILogger<WatchdogService> _logger;
        private readonly ILlmGate? _llmGate;

        private readonly Dictionary<string, ConditionState> _conditions = new();

        public WatchdogService(
            IGatewayStatus gateway,
            IMaintenanceMode maintenanceMode,
            IBackupStatusReader backupStatus,
            INotificationPublisher publisher,
            IOperatorNotificationSender sender,
            IConfiguration configuration,
            TimeProvider timeProvider,
            ILogger<WatchdogService> logger,
            ILlmGate? llmGate = null)
        {
            _gateway = gateway;
            _maintenanceMode = maintenanceMode;
            _backupStatus = backupStatus;
            _publisher = publisher;
            _sender = sender;
            _configuration = configuration;
            _timeProvider = timeProvider;
            _logger = logger;
            _llmGate = llmGate;

            RegisterCondition("gateway-down",
                "the Discord gateway has been disconnected",
                "the Discord gateway is connected again",
                () => Task.FromResult(IsGatewayDownPastThreshold()));
            RegisterCondition("backup-validation-failed",
                "the most recent backup failed validation",
                "backups are validating again",
                () => Task.FromResult(IsBackupValidationFailed()));
            RegisterCondition("backup-overdue",
                "no successful backup has completed within the scheduled interval",
                "backups are back on schedule",
                () => Task.FromResult(IsBackupOverdue()));
            RegisterCondition("restore-test-failed",
                "the most recent automated restore test failed",
                "the automated restore test passes again",
                () => Task.FromResult(IsRestoreTestFailed()));
            RegisterCondition("restore-test-overdue",
                "no automated restore test has run within the scheduled interval",
                "the automated restore test is back on schedule",
                () => Task.FromResult(IsRestoreTestOverdue()));
            RegisterCondition("maintenance-mode",
                "the bot is in maintenance mode",
                "maintenance mode has ended",
                () => Task.FromResult(_maintenanceMode.IsActive));
            RegisterCondition("notification-channel-unreachable",
                "the notification channel could not be posted to",
                "the notification channel is reachable again",
                () => Task.FromResult(_publisher.ChannelDeliveryFailed));

            if (llmGate is not null)
            {
                RegisterCondition("llm-budget-exhausted",
                    "the LLM daily request budget is exhausted",
                    "the LLM daily budget has rolled over to a new UTC day",
                    () => Task.FromResult(llmGate.BudgetExhausted));
                RegisterCondition("llm-consecutive-failures",
                    "the LLM has failed 3 times in a row",
                    "the LLM is succeeding again",
                    () => Task.FromResult(llmGate.Snapshot().ConsecutiveFailures >= 3));
            }
        }

        private DateTimeOffset? _gatewayDownSince;

        /// <summary>Runs on the shared periodic-job host (see docs/software-design.md §3.8); internal so tests drive the loop over FakeTimeProvider.</summary>
        internal PeriodicJobHost CreateJobHost() => new(
            "watchdog",
            () => TimeSpan.FromMinutes(CheckIntervalMinutes),
            (_, stoppingToken) => CheckOnceAsync(stoppingToken),
            _timeProvider,
            _logger);

        protected override Task ExecuteAsync(CancellationToken stoppingToken) => CreateJobHost().RunAsync(stoppingToken);

        /// <summary>Exposed so tests drive the cadence with a fake time provider.</summary>
        public async Task CheckOnceAsync(CancellationToken cancellationToken = default)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();

            foreach ((string key, ConditionState state) in _conditions)
            {
                bool active;
                try
                {
                    active = await state.Detect();
                }
                catch (Exception ex)
                {
                    // A broken detector never escalates into a false alert or a crash.
                    _logger.LogError(ex, "Watchdog condition '{ConditionKey}' failed to evaluate.", key);
                    continue;
                }

                if (active && !state.Active)
                {
                    state.Active = true;
                    await AlertAsync(state, $"Watchdog alert: {state.AlertDescription}.");
                }
                else if (active && now - state.LastAlertUtc >= ReAlertInterval)
                {
                    await AlertAsync(state, $"Watchdog alert (still active): {state.AlertDescription}.");
                }
                else if (!active && state.Active)
                {
                    state.Active = false;
                    await AlertAsync(state, $"Watchdog recovery: {state.RecoveryDescription}.");
                }
            }
        }

        private async Task AlertAsync(ConditionState state, string message)
        {
            state.LastAlertUtc = _timeProvider.GetUtcNow();

            // Alerts always reach the log — the owner/channel delivery is best-effort.
            _logger.LogWarning("Watchdog condition '{ConditionKey}': {Message}", state.Key, message);

            if (!ulong.TryParse(_configuration["Permissions:BotOwnerDiscordId"], out ulong ownerId))
            {
                return;
            }

            try
            {
                await _sender.SendOwnerDmAsync(ownerId, message);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to DM the bot owner about watchdog condition '{ConditionKey}'.", state.Key);
            }

            try
            {
                // Also posted to the configured channel when one is set; the publisher rate-limits, collapses duplicates, and never throws.
                await _publisher.PublishAsync(message);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to publish the watchdog alert for '{ConditionKey}' to the notification channel.", state.Key);
            }
        }

        private void RegisterCondition(string key, string alertDescription, string recoveryDescription, Func<Task<bool>> detect)
        {
            _conditions[key] = new ConditionState(key, alertDescription, recoveryDescription, detect);
        }

        private bool IsGatewayDownPastThreshold()
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (_gateway.IsConnected)
            {
                _gatewayDownSince = null;
                return false;
            }

            // Measured from the first observation of the outage, so brief Discord.Net reconnect cycles do not alert.
            _gatewayDownSince ??= now;
            return now - _gatewayDownSince >= GatewayDownAlertInterval;
        }

        private bool IsBackupValidationFailed()
        {
            BackupStatus? status = _backupStatus.Read();
            return status?.LastValidationError is { } validation
                && (status.LastSuccessfulBackup is not { } success || validation.Timestamp > success.Timestamp);
        }

        private bool IsBackupOverdue()
        {
            BackupStatus? status = _backupStatus.Read();
            if (status is null)
                return false; // no backup sidecar deployed: not a degradation of the bot itself

            // The sidecar reports its own schedule; the grace margin absorbs one slow pass.
            if (status.LastSuccessfulBackup is not { } success)
                return true;

            int intervalSeconds = status.BackupIntervalSeconds ?? 0;
            if (intervalSeconds <= 0)
                return false;

            return _timeProvider.GetUtcNow() > success.Timestamp + TimeSpan.FromSeconds(intervalSeconds) + OverdueGraceInterval;
        }

        private bool IsRestoreTestFailed()
        {
            BackupStatus? status = _backupStatus.Read();
            return status?.LastRestoreTest is { Succeeded: false };
        }

        private bool IsRestoreTestOverdue()
        {
            BackupStatus? status = _backupStatus.Read();
            if (status is null)
                return false;

            int intervalSeconds = status.RestoreTestIntervalSeconds ?? 0;
            if (intervalSeconds <= 0)
                return false;

            if (status.LastRestoreTest is not { } test)
            {
                // No test recorded yet: grant the interval-plus-grace window from the sidecar's own last status update, so a restart or fresh deployment cannot trip a false alert.
                return _timeProvider.GetUtcNow() > status.UpdatedAt + TimeSpan.FromSeconds(intervalSeconds) + OverdueGraceInterval;
            }

            return _timeProvider.GetUtcNow() > test.Timestamp + TimeSpan.FromSeconds(intervalSeconds) + OverdueGraceInterval;
        }

        private int CheckIntervalMinutes => ReadPositiveMinutes("Watchdog:CheckIntervalMinutes", DefaultCheckIntervalMinutes);
        private TimeSpan GatewayDownAlertInterval => TimeSpan.FromMinutes(ReadPositiveMinutes("Watchdog:GatewayDownAlertMinutes", DefaultGatewayDownAlertMinutes));
        private TimeSpan ReAlertInterval => TimeSpan.FromMinutes(ReadPositiveMinutes("Watchdog:ReAlertMinutes", DefaultReAlertMinutes));
        private TimeSpan OverdueGraceInterval => TimeSpan.FromMinutes(ReadPositiveMinutes("Watchdog:OverdueGraceMinutes", DefaultOverdueGraceMinutes));

        private int ReadPositiveMinutes(string key, int fallback)
        {
            return int.TryParse(_configuration[key], out int minutes) && minutes > 0 ? minutes : fallback;
        }

        private sealed class ConditionState
        {
            public ConditionState(string key, string alertDescription, string recoveryDescription, Func<Task<bool>> detect)
            {
                Key = key;
                AlertDescription = alertDescription;
                RecoveryDescription = recoveryDescription;
                Detect = detect;
            }

            public string Key { get; }

            public string AlertDescription { get; }

            public string RecoveryDescription { get; }

            public Func<Task<bool>> Detect { get; }

            public bool Active { get; set; }

            public DateTimeOffset LastAlertUtc { get; set; }
        }
    }
}
