using Discord;
using HambotV2.Backups;
using HambotV2.Maintenance;
using HambotV2.SlashCommands;
using HambotV2.Watchdog;
using Npgsql;

namespace HambotV2.Commands.BackupCommands
{
    /// <summary>
    /// Restores a listed backup as a two-step, explicitly confirmed operation (<c>!restorebackup &lt;name&gt; confirm</c>); the bot is in maintenance mode during the restore, and scripts/restore-backup.sh remains the authoritative recovery path.
    /// </summary>
    internal sealed class RestoreBackupCommand : ICommand
    {
        internal const string CommandName = "restorebackup";

        private readonly IBackupManager? _backupManager;
        private readonly IMaintenanceMode? _maintenanceMode;
        private readonly INotificationPublisher? _notificationPublisher;

        public RestoreBackupCommand(IBackupManager? backupManager = null, IMaintenanceMode? maintenanceMode = null, INotificationPublisher? notificationPublisher = null)
        {
            _backupManager = backupManager;
            _maintenanceMode = maintenanceMode;
            _notificationPublisher = notificationPublisher;
        }

        public string Name => CommandName;
        public string Description => "Restores a database backup (destructive — requires an explicit confirm step)";
        public string Usage => "restorebackup <name> [confirm]";
        public int DefaultPermissionTier => PermissionTier.BotOwner;
        public CommandCategory Category => CommandCategory.BackupsAndStability;

        /// <summary>Slash surface: free-form so &lt;name&gt; confirm parses exactly as on the text surface.</summary>
        public ApplicationCommandDeclaration? ApplicationCommand =>
            ApplicationCommandDeclaration.FreeForm("The backup name from the backups list, plus confirm on the confirming invocation");

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            if (_backupManager is null || _maintenanceMode is null)
            {
                await message.Channel.SendMessageAsync("Backups are not configured on this installation.");
                return;
            }

            var arguments = CommandArguments.Parse(message.Content);
            string? name = arguments.Get(0);
            if (string.IsNullOrWhiteSpace(name))
            {
                await message.Channel.SendMessageAsync("Name the backup to restore — usage: !restorebackup <name> (run !backups to list them)");
                return;
            }

            if (_backupManager.ListBackups().All(backup => backup.Name != name))
            {
                await message.Channel.SendMessageAsync($"There is no backup named '{name}' — run !backups to list the available backups");
                return;
            }

            if (arguments.Get(1) is not { } secondArgument)
            {
                await message.Channel.SendMessageAsync(
                    $"Restoring backup '{name}' will REPLACE ALL CURRENT DATA with the backup's contents. " +
                    $"The bot will be in maintenance mode during the restore. " +
                    $"If you are sure, run: !restorebackup {name} confirm");
                return;
            }

            if (secondArgument != "confirm")
            {
                await message.Channel.SendMessageAsync($"To actually restore, repeat the invocation with 'confirm' appended: !restorebackup {name} confirm");
                return;
            }

            await RestoreAsync(message, context, name, _backupManager, _maintenanceMode);
        }

        private async Task RestoreAsync(IMessage message, ICommandContext context, string name, IBackupManager backupManager, IMaintenanceMode maintenanceMode)
        {
            if (!maintenanceMode.TryEnter())
            {
                await message.Channel.SendMessageAsync("Another restore is already in progress — wait for it to finish before starting a new one.");
                return;
            }
            await TryPublishAsync($"Maintenance mode: restoring backup '{name}' — commands are temporarily unavailable.");

            try
            {
                // Clear the pools so the sidecar's pg_restore can drop and recreate the objects.
                NpgsqlConnection.ClearAllPools();

                await backupManager.RestoreBackupAsync(name);

                // Caches derived from the database may hold pre-restore state.
                context.GuildSettings.InvalidateCache();

                await message.Channel.SendMessageAsync($"Backup '{name}' restored successfully. The bot is back in normal operation.");
                await TryPublishAsync($"Restore complete: backup '{name}' was restored; maintenance mode ended.");
            }
            catch (Exception)
            {
                // Exception details go to the log only — never to Discord.
                await message.Channel.SendMessageAsync("The restore failed — the database may be in an inconsistent state. " +
                    "Check the sidecar logs and consider scripts/restore-backup.sh for recovery.");
                await TryPublishAsync($"Restore FAILED for backup '{name}' — operator attention required; maintenance mode ended.");
            }
            finally
            {
                maintenanceMode.Exit();
            }
        }

        private async Task TryPublishAsync(string notification)
        {
            // Notifications must never affect the restore; the publisher never throws by contract, but the restore must not depend on it.
            try
            {
                if (_notificationPublisher is not null)
                    await _notificationPublisher.PublishAsync(notification);
            }
            catch
            {
                // Never propagated: the restore outcome is reported in-channel regardless.
            }
        }
    }
}
