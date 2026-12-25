using Discord;
using HambotV2.Connections;
using HambotV2.Maintenance;
using HambotV2.Watchdog;
using System.Diagnostics;

namespace HambotV2.Commands
{
    /// <summary>
    /// Per-message command pipeline; any failure is contained to this message — logged and answered
    /// with a generic reply, and the pipeline stays usable for the next one.
    /// </summary>
    internal sealed class CommandHandler : ICommandHandler
    {
        /// <summary>The reply other commands get while a backup restore is in progress.</summary>
        internal const string MaintenanceNotice = "The bot is in maintenance mode (a backup restore is in progress) — please try again in a moment.";

        private readonly ICommandService _commandService;
        private readonly IGuildSettingsService _guildSettingsService;
        private readonly IPermissionsService _permissionsService;
        private readonly ICooldownService _cooldownService;
        private readonly IDatabaseContext _databaseContext;
        private readonly IConfiguration _configuration;
        private readonly ILogger<CommandHandler> _logger;
        private readonly IMaintenanceMode? _maintenanceMode;
        private readonly INotificationPublisher? _notificationPublisher;
        private readonly TimeProvider _timeProvider;

        public CommandHandler(
            ICommandService commandService,
            IGuildSettingsService guildSettingsService,
            IPermissionsService permissionsService,
            ICooldownService cooldownService,
            IDatabaseContext databaseContext,
            IConfiguration configuration,
            ILogger<CommandHandler> logger,
            IMaintenanceMode? maintenanceMode = null,
            INotificationPublisher? notificationPublisher = null,
            TimeProvider? timeProvider = null)
        {
            _commandService = commandService;
            _guildSettingsService = guildSettingsService;
            _permissionsService = permissionsService;
            _cooldownService = cooldownService;
            _databaseContext = databaseContext;
            _configuration = configuration;
            _logger = logger;
            _maintenanceMode = maintenanceMode;
            _notificationPublisher = notificationPublisher;
            _timeProvider = timeProvider ?? TimeProvider.System;
        }

        public async Task<CommandOutcome> HandleCommand(IMessage message)
        {
            ICommand? command = null;

            // Set when a custom response was dispatched, so the audit event names it.
            string? responseName = null;

            var outcome = CommandOutcome.Ignored;
            var stopwatch = Stopwatch.StartNew();
            ulong? guildId = null;

            try
            {
                // A null guild id marks the DM scope: owner-tier user, built-in default tiers, no per-guild state read or written.
                var guildChannel = message.Channel as IGuildChannel;
                guildId = guildChannel?.GuildId;

                string identifier = guildId is ulong guild
                    ? _guildSettingsService.GetCommandIdentifier(guild)
                    : _guildSettingsService.GlobalCommandIdentifier;

                // The guild owner and the configured bot owner hold implicit tiers that need no database entry.
                var overrides = new TierOverrides
                {
                    GuildOwnerId = guildChannel?.Guild.OwnerId,
                    BotOwnerId = ParseConfiguredDiscordId(_configuration["Permissions:BotOwnerDiscordId"])
                };

                // The MCP run_command invocation is the operator's agent: its virtual user acts at the guild's operator-agent tier — the lowest tier unless the guild raised it.
                if (message is VirtualCommandMessage { OperatorAgentUserId: { } operatorAgentUserId })
                {
                    overrides = overrides with
                    {
                        OperatorAgentId = operatorAgentUserId,
                        OperatorAgentTier = guildId is ulong agentGuild
                            ? _guildSettingsService.GetOperatorAgentTier(agentGuild)
                            : null
                    };
                }

                // A bot ban drops the invocation before any resolution or reply, so an abuser gets no surface; the implicit owner tiers and the operator agent are exempt so a lockout stays fixable from chat.
                if (guildId is ulong banGuildId
                    && message is not VirtualCommandMessage { OperatorAgentUserId: not null }
                    && message.Author.Id != overrides.GuildOwnerId
                    && message.Author.Id != overrides.BotOwnerId
                    && await BotBans.FindActiveAsync(_databaseContext, banGuildId, message.Author.Id, _timeProvider.GetUtcNow()) is not null)
                {
                    outcome = CommandOutcome.Banned;
                    return outcome;
                }

                if (_commandService.TryGetCommand(message.Content, identifier, out command))
                {
                    // Maintenance mode: while a backup restore replaces the database, every command declines except the restore command finishing its own confirmation.
                    if (_maintenanceMode?.IsActive == true && command.Name != BackupCommands.RestoreBackupCommand.CommandName)
                    {
                        await message.Channel.SendMessageAsync(MaintenanceNotice);
                        outcome = CommandOutcome.MaintenanceMode;
                        return outcome;
                    }

                    outcome = await ExecuteBuiltInCommandAsync(message, guildId, identifier, overrides, command);
                    return outcome;
                }

                // Identifier-only messages (a bare "!") are ignored; only unknown command names are answered.
                if (_commandService.IsIdentifierOnlyMessage(message.Content, identifier))
                    return outcome;

                // Custom-response fallback: only after the built-in lookup failed and only in guilds — built-ins always win, DMs keep the plain "unavailable" reply.
                if (CommandParsing.TryGetCommandName(message.Content, identifier, out string token))
                {
                    if (guildId is ulong guildIdValue)
                    {
                        CommandOutcome? responseOutcome = await TryDispatchCustomResponseAsync(message, guildIdValue, overrides, token);
                        if (responseOutcome is not null)
                        {
                            outcome = responseOutcome.Value;
                            responseName = token;
                            return outcome;
                        }
                    }

                    // One close runnable candidate is suggested, tier-filtered so nothing above the invoker's tier is revealed; the audit event stays UnknownCommand.
                    string? suggestion = await CommandSuggestions.FindBestAsync(guildId, message.Author.Id, overrides, token, _commandService, _permissionsService, _databaseContext);
                    await message.Channel.SendMessageAsync(suggestion is null
                        ? "The requested command is unavailable"
                        : $"The requested command is unavailable\nDid you mean {identifier}{suggestion}?");
                }
                else
                {
                    await message.Channel.SendMessageAsync("The requested command is unavailable");
                }

                outcome = CommandOutcome.UnknownCommand;
                return outcome;
            }
            catch (Exception ex)
            {
                // Exception details go to the log only — never to Discord.
                outcome = CommandOutcome.Failed;
                _logger.LogError(ex, "Command '{commandName}' failed while processing message: {content}", command?.Name ?? responseName ?? "unknown", message.Content);

                // The failure is also posted to the operator notification channel when one is configured; the publisher rate-limits and never throws back.
                if (_notificationPublisher is not null)
                {
                    await _notificationPublisher.PublishAsync(
                        $"Command execution failure: command '{command?.Name ?? responseName ?? "unknown"}' invoked by user {message.Author.Id} in guild {guildId?.ToString() ?? "DMs"} failed.");
                }

                try
                {
                    await message.Channel.SendMessageAsync("An unexpected error occurred while executing the command. Please try again later.");
                }
                catch (Exception replyEx)
                {
                    _logger.LogError(replyEx, "Failed to send error reply for message: {content}", message.Content);
                }

                return outcome;
            }
            finally
            {
                // The single audit event per message; message content is deliberately absent (only the failure path logs it), and a dispatched custom response logs its name as the CommandName.
                _logger.LogInformation(
                    "Command {CommandName} handled with outcome {Outcome} for user {UserId} in guild {GuildId}, channel {ChannelId} within {DurationMs} ms",
                    command?.Name ?? responseName, outcome, message.Author.Id, guildId, message.Channel.Id, stopwatch.Elapsed.TotalMilliseconds);
            }
        }

        private async Task<CommandOutcome> ExecuteBuiltInCommandAsync(IMessage message, ulong? guildId, string identifier, TierOverrides overrides, ICommand command)
        {
            var permissionCheck = await _permissionsService.CheckUserPermissions(message.Author.Id, guildId, overrides, command, _databaseContext);
            if (!permissionCheck.IsAllowed)
            {
                await message.Channel.SendMessageAsync("You are not permitted to use that command");
                return CommandOutcome.DeniedPermission;
            }

            // Runs after the permission check and reuses the effective tier it already computed, so the cooldown window cannot be bypassed via the tier lookups.
            var cooldownCheck = _cooldownService.TryBeginInvocation(guildId, message.Author.Id, command.Name, permissionCheck.UserEffectiveTier, _databaseContext);
            if (!cooldownCheck.IsAllowed)
            {
                await SendThrottleReplyAsync(message, cooldownCheck);
                return CommandOutcome.Throttled;
            }

            await command.ExecuteCommand(message, new CommandContext(_databaseContext, guildId, identifier, _guildSettingsService, overrides));
            return CommandOutcome.Executed;
        }

        /// <summary>
        /// Dispatches a custom response when the guild defines one under the given name; returns null when it does not. Same checks as a built-in, in the same order, with the cooldown keyed on the response name so it throttles independently of any built-in.
        /// </summary>
        private async Task<CommandOutcome?> TryDispatchCustomResponseAsync(IMessage message, ulong guildId, TierOverrides overrides, string responseName)
        {
            // Maintenance mode: custom responses touch database state too.
            if (_maintenanceMode?.IsActive == true)
            {
                await message.Channel.SendMessageAsync(MaintenanceNotice);
                return CommandOutcome.MaintenanceMode;
            }

            var response = await _databaseContext.CustomResponses.FindAsync(guildId, responseName);
            if (response is null)
                return null;

            var permissionCheck = await _permissionsService.CheckUserPermissions(message.Author.Id, guildId, overrides, responseName, PermissionTier.Everyone, _databaseContext);
            if (!permissionCheck.IsAllowed)
            {
                await message.Channel.SendMessageAsync("You are not permitted to use that command");
                return CommandOutcome.DeniedPermission;
            }

            var cooldownCheck = _cooldownService.TryBeginInvocation(guildId, message.Author.Id, responseName, permissionCheck.UserEffectiveTier, _databaseContext);
            if (!cooldownCheck.IsAllowed)
            {
                await SendThrottleReplyAsync(message, cooldownCheck);
                return CommandOutcome.Throttled;
            }

            // Plain text only: the stored content is sent verbatim; the bot uploads no files.
            await message.Channel.SendMessageAsync(response.Content);
            return CommandOutcome.Executed;
        }

        private static async Task SendThrottleReplyAsync(IMessage message, CooldownCheck cooldownCheck)
        {
            int remainingSeconds = Math.Max(1, (int)Math.Ceiling(cooldownCheck.RemainingWait.TotalSeconds));
            string unit = remainingSeconds == 1 ? "second" : "seconds";
            await message.Channel.SendMessageAsync($"You're using commands too quickly — please wait {remainingSeconds} more {unit}.");
        }

        public void Dispose()
        {
            // The handler is created per message; without this its transient DatabaseContext would be disposed only at root-provider shutdown, leaking connections across messages.
            _databaseContext.Dispose();
        }

        private static ulong? ParseConfiguredDiscordId(string? configuredId)
        {
            return ulong.TryParse(configuredId, out ulong parsedId) ? parsedId : null;
        }
    }
}
