using System.Text.Json;

namespace HambotV2.Backups
{
    internal sealed record BackupInfo(string Name, DateTimeOffset Timestamp, long SizeBytes);

    /// <summary>Backup management over the shared volume. On-demand work is delegated to the sidecar (design §5.2); tests fake this interface.</summary>
    internal interface IBackupManager
    {
        /// <summary>Asks the sidecar for a dump like the scheduled ones. Throws on failure or timeout.</summary>
        Task<BackupInfo> CreateBackupAsync(CancellationToken cancellationToken = default);

        /// <summary>The dump files in the shared directory, newest first.</summary>
        IReadOnlyList<BackupInfo> ListBackups();

        /// <summary>Asks the sidecar to restore the named dump. Throws on failure or timeout.</summary>
        Task RestoreBackupAsync(string name, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Delegates on-demand work to the sidecar over request files in .requests/ (design §5.2).
    /// The bot runs no pg tools. The sidecar answers at its next wake; this polls the result
    /// file until the configured timeout.
    /// </summary>
    internal sealed class SidecarBackupManager : IBackupManager
    {
        internal const string DumpFilePrefix = "hambotv2-";
        internal const string DumpFileSuffix = ".dump";
        internal const string RequestsDirectoryName = ".requests";
        internal const int DefaultRequestTimeoutSeconds = 300;

        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
        private static readonly JsonSerializerOptions ResultJsonOptions = new() { PropertyNameCaseInsensitive = true };

        private readonly string _backupDirectory;
        private readonly string _requestsDirectory;
        private readonly TimeSpan _requestTimeout;
        private readonly ILogger<SidecarBackupManager> _logger;

        public SidecarBackupManager(IConfiguration configuration, ILogger<SidecarBackupManager> logger)
        {
            _backupDirectory = configuration["Backups:Directory"] ?? "backups";
            _requestsDirectory = Path.Combine(_backupDirectory, RequestsDirectoryName);
            _requestTimeout = TimeSpan.FromSeconds(ReadRequestTimeoutSeconds(configuration));
            _logger = logger;
        }

        private static int ReadRequestTimeoutSeconds(IConfiguration configuration)
        {
            string? raw = configuration["Backups:RequestTimeoutSeconds"];
            return int.TryParse(raw, out int parsed) && parsed > 0 ? parsed : DefaultRequestTimeoutSeconds;
        }

        public async Task<BackupInfo> CreateBackupAsync(CancellationToken cancellationToken = default)
        {
            string id = Guid.NewGuid().ToString("N");
            await WriteRequestAsync(id, new { operation = "backup" }, cancellationToken);
            BackupResult result = await AwaitResultAsync(id, cancellationToken);
            if (!result.Ok)
                throw new InvalidOperationException(result.Message);
            if (result.BackupName is null)
                throw new InvalidOperationException("The sidecar reported a successful backup without a name.");
            return new BackupInfo(result.BackupName, result.Timestamp ?? DateTimeOffset.UtcNow, result.SizeBytes);
        }

        public IReadOnlyList<BackupInfo> ListBackups()
        {
            if (!Directory.Exists(_backupDirectory))
                return Array.Empty<BackupInfo>();

            return Directory.EnumerateFiles(_backupDirectory, $"{DumpFilePrefix}*{DumpFileSuffix}")
                .Select(path =>
                {
                    var info = new FileInfo(path);
                    return new BackupInfo(info.Name, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero), info.Length);
                })
                .OrderByDescending(backup => backup.Timestamp)
                .ToList();
        }

        public async Task RestoreBackupAsync(string name, CancellationToken cancellationToken = default)
        {
            string id = Guid.NewGuid().ToString("N");
            await WriteRequestAsync(id, new { operation = "restore", name }, cancellationToken);
            BackupResult result = await AwaitResultAsync(id, cancellationToken);
            if (!result.Ok)
                throw new InvalidOperationException(result.Message);
        }

        // Temp name + rename: the sidecar never reads a half-written file.
        private async Task WriteRequestAsync<T>(string id, T request, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(_requestsDirectory);
            string finalPath = Path.Combine(_requestsDirectory, $"{id}.req");
            string tempPath = Path.Combine(_requestsDirectory, $".{id}.tmp");
            await File.WriteAllTextAsync(tempPath, JsonSerializer.Serialize(request), cancellationToken);
            File.Move(tempPath, finalPath);
        }

        private async Task<BackupResult> AwaitResultAsync(string id, CancellationToken cancellationToken)
        {
            string resultPath = Path.Combine(_requestsDirectory, $"{id}.result");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_requestTimeout);
            try
            {
                while (true)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    if (File.Exists(resultPath))
                    {
                        // The sidecar publishes results by rename, so a visible file is complete.
                        string json = await File.ReadAllTextAsync(resultPath, timeout.Token);
                        TryDelete(resultPath);
                        return JsonSerializer.Deserialize<BackupResult>(json, ResultJsonOptions)
                            ?? throw new InvalidOperationException("The sidecar's result file could not be read.");
                    }
                    await Task.Delay(PollInterval, timeout.Token);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"The backup sidecar did not answer within {_requestTimeout.TotalSeconds:0} seconds; " +
                    "the request may still complete — check !backups and the sidecar logs.");
            }
        }

        private void TryDelete(string path)
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not remove the sidecar result file {ResultFile}.", Path.GetFileName(path));
            }
        }

        /// <summary>The result file the sidecar writes for a request (<c>.requests/&lt;id&gt;.result</c>).</summary>
        internal sealed record BackupResult(bool Ok, string Message, string? BackupName, long SizeBytes, DateTimeOffset? Timestamp);
    }

    internal static class BackupSize
    {
        public static string Format(long bytes) => bytes >= 1024 * 1024
            ? $"{bytes / (double)(1024 * 1024):0.##} MB"
            : bytes >= 1024
                ? $"{bytes / 1024.0:0.##} KB"
                : $"{bytes} B";
    }
}
