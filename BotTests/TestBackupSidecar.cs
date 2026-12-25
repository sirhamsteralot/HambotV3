using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;

namespace BotTests
{
    /// <summary>End-to-end tests for the backup sidecar scheduler (scripts/backup/run-backup.sh): the script runs under bash with the pg tools, rclone, date, and sleep replaced by test doubles on PATH that log every call, a fake clock file drives all time so multi-day schedules play out in milliseconds, and the sleep double ends the script via set -e with exit code 42 once the configured wake cap is reached.</summary>
    [TestClass]
    [SupportedOSPlatform("linux")]
    public sealed class TestBackupSidecar
    {
        private const long T0 = 1767225600; // 2026-01-01T00:00:00Z
        private const int WakeCapExitCode = 42;
        private const string LiveDatabase = "hambotdb";
        private const string ScratchDatabase = "hambotv2_verify";

        private static readonly string ScriptPath = Path.Combine(AppContext.BaseDirectory, "run-backup.sh");

        private SidecarHarness _harness = null!;

        [TestInitialize]
        public void SetUp()
        {
            if (!OperatingSystem.IsLinux()
                || !File.Exists(ScriptPath)
                || FindOnPath("bash") is null
                || FindOnPath("jq") is null
                || FindOnPath("date") is null)
            {
                Assert.Inconclusive("The sidecar tests need Linux with bash, jq, and date on PATH.");
            }
            _harness = new SidecarHarness(T0, FindOnPath("date")!);
        }


        [TestCleanup]
        public void TearDown() => _harness?.Dispose();

        [TestMethod]
        public void Restore_Test_Becoming_Due_Mid_Interval_Starts_At_The_Next_Scheduler_Wake()
        {
            // Last test 950s ago, test interval 1000s: due 50s in, while the next backup is ~100000s away — the old loop would have slept through the due time.
            _harness.SeedMarker(T0 - 950);
            var result = _harness.Run(maxWakes: 10);

            AssertCompleted(result);
            CollectionAssert.AreEqual(new[] { T0 }, _harness.BackupTimes(), "only the immediate startup backup may run");
            CollectionAssert.AreEqual(new[] { T0 + 60 }, _harness.RestoreTimes(), "the due test runs at the first wake after the due time");
            Assert.AreEqual((T0 + 60).ToString(CultureInfo.InvariantCulture), _harness.Marker());
            Assert.IsTrue(_harness.MarkerAsLong() - (T0 + 50) <= 60, "the test starts within one check interval of its due time");

            using var status = _harness.Status();
            Assert.AreEqual(Iso(T0 + 60), status.RootElement.GetProperty("lastRestoreTest").GetProperty("timestamp").GetString());
            Assert.IsTrue(status.RootElement.GetProperty("lastRestoreTest").GetProperty("succeeded").GetBoolean());
            Assert.AreEqual(Iso(T0), status.RootElement.GetProperty("lastSuccessfulBackup").GetProperty("timestamp").GetString());
            _harness.AssertScratchDatabaseOnly();
        }

        [TestMethod]
        public void Startup_With_An_Already_Due_Restore_Test_Runs_It_On_The_First_Wake()
        {
            _harness.SeedMarker(T0 - 5000);
            var result = _harness.Run(maxWakes: 3);

            AssertCompleted(result);
            CollectionAssert.AreEqual(new[] { T0 }, _harness.BackupTimes());
            CollectionAssert.AreEqual(new[] { T0 }, _harness.RestoreTimes(), "an already-due test runs on the first wake, right after the immediate backup");
            Assert.AreEqual(T0.ToString(CultureInfo.InvariantCulture), _harness.Marker());

            var calls = _harness.Calls();
            Assert.IsTrue(calls.FindIndex(l => l.StartsWith("pg_dump ")) < calls.FindIndex(l => l.StartsWith("createdb ")),
                "the immediate backup runs before the restore test, so a fresh dump exists to test");
            _harness.AssertScratchDatabaseOnly();
        }

        [TestMethod]
        public void Startup_Shortly_Before_The_Due_Time_Runs_The_Test_Within_One_Check_Interval()
        {
            // Due 10s after startup; the 60s check interval means the test starts at T0+60, 50s late — far inside the watchdog's 60-minute grace, where the old loop would have slept a full backup interval past the due time.
            _harness.SeedMarker(T0 - 990);
            var result = _harness.Run(maxWakes: 4);

            AssertCompleted(result);
            CollectionAssert.AreEqual(new[] { T0 }, _harness.BackupTimes());
            CollectionAssert.AreEqual(new[] { T0 + 60 }, _harness.RestoreTimes());
            Assert.IsTrue(_harness.MarkerAsLong() - (T0 + 10) <= 60, "the test starts within one check interval of its due time");
            Assert.AreEqual((T0 + 60).ToString(CultureInfo.InvariantCulture), _harness.Marker());
            _harness.AssertScratchDatabaseOnly();
        }

        [TestMethod]
        public void A_Failed_Backup_Does_Not_Block_A_Due_Restore_Test_And_Attempts_Continue()
        {
            _harness.SeedDump("hambotv2-20251201-000000.dump");
            _harness.SeedMarker(T0 - 2000);
            var result = _harness.Run(maxWakes: 5, new Dictionary<string, string>
            {
                ["FAKE_PG_DUMP_FAIL"] = "1",
                ["BACKUP_INTERVAL"] = "120",
            });

            AssertCompleted(result);
            Assert.AreEqual(3, _harness.Count("pg_dump_count"), "backup attempts continue on schedule after failures");
            CollectionAssert.AreEqual(new[] { T0 }, _harness.RestoreTimes(), "the due restore test still runs on the wake where the backup failed");
            Assert.AreEqual(T0.ToString(CultureInfo.InvariantCulture), _harness.Marker());

            using var status = _harness.Status();
            Assert.IsTrue(status.RootElement.GetProperty("lastValidationError").GetProperty("message").GetString()!.Contains("pg_dump failed"),
                "the backup failure is recorded next to the successful test");
            Assert.IsTrue(status.RootElement.GetProperty("lastRestoreTest").GetProperty("succeeded").GetBoolean());
            Assert.IsTrue(File.Exists(Path.Combine(_harness.BackupsDir, "hambotv2-20251201-000000.dump")),
                "a failed backup never deletes the existing good dump");
            _harness.AssertScratchDatabaseOnly();
        }

        [TestMethod]
        public void Restore_Tests_Never_Run_Concurrently_Or_Duplicate()
        {
            // No marker: due on the first wake, then every 150s; with 60s wakes the due times land between wakes, so each test must run exactly once, at the first wake at or after its due time: T0, T0+180, T0+360.
            var result = _harness.Run(maxWakes: 8, new Dictionary<string, string>
            {
                ["BACKUP_TEST_INTERVAL"] = "150",
            });

            AssertCompleted(result);
            CollectionAssert.AreEqual(new[] { T0, T0 + 180, T0 + 360 }, _harness.RestoreTimes(),
                "each due time produces exactly one test, at the first wake after it");
            CollectionAssert.AreEqual(new[] { T0 }, _harness.BackupTimes());
            Assert.AreEqual((T0 + 360).ToString(CultureInfo.InvariantCulture), _harness.Marker());

            var inRestoreTest = false;
            foreach (var call in _harness.Calls())
            {
                if (call.StartsWith("createdb ")) inRestoreTest = true;
                if (inRestoreTest)
                {
                    Assert.IsFalse(call.StartsWith("pg_dump "), "a backup never interleaves with a running restore test");
                    if (call.StartsWith("dropdb ")) inRestoreTest = false;
                }
            }
            _harness.AssertScratchDatabaseOnly();
        }

        [TestMethod]
        public void Status_File_And_Marker_Survive_A_Sidecar_Restart()
        {
            var first = _harness.Run(maxWakes: 2);
            AssertCompleted(first);
            CollectionAssert.AreEqual(new[] { T0 }, _harness.BackupTimes());
            CollectionAssert.AreEqual(new[] { T0 }, _harness.RestoreTimes(), "a fresh deployment proves restorability immediately");
            Assert.AreEqual(T0.ToString(CultureInfo.InvariantCulture), _harness.Marker());

            using (var status = _harness.Status())
            {
                var root = status.RootElement;
                Assert.AreEqual(DumpName(T0), root.GetProperty("lastSuccessfulBackup").GetProperty("name").GetString());
                Assert.AreEqual(Iso(T0), root.GetProperty("lastSuccessfulBackup").GetProperty("timestamp").GetString());
                Assert.AreEqual(2048, root.GetProperty("lastSuccessfulBackup").GetProperty("sizeBytes").GetInt32());
                Assert.AreEqual(JsonValueKind.Null, root.GetProperty("lastValidationError").ValueKind);
                Assert.AreEqual(Iso(T0), root.GetProperty("lastRestoreTest").GetProperty("timestamp").GetString());
                Assert.IsTrue(root.GetProperty("lastRestoreTest").GetProperty("succeeded").GetBoolean());
                StringAssert.Contains(root.GetProperty("lastRestoreTest").GetProperty("detail").GetString(), "every table");
                Assert.AreEqual(100000, root.GetProperty("backupIntervalSeconds").GetInt32());
                Assert.AreEqual(1000, root.GetProperty("restoreTestIntervalSeconds").GetInt32());
                Assert.AreEqual(Iso(T0), root.GetProperty("updatedAt").GetString());
            }

            // Restart: the immediate backup runs again, but the seeded restore-test state must survive — the watchdog reads the file, not the sidecar's memory.
            var second = _harness.Run(maxWakes: 1);
            AssertCompleted(second);
            CollectionAssert.AreEqual(new[] { T0, T0 + 120 }, _harness.BackupTimes(), "the restart keeps the immediate-startup-backup behavior");
            CollectionAssert.AreEqual(new[] { T0 }, _harness.RestoreTimes(), "the restart does not re-run a test that is not due");
            Assert.AreEqual(T0.ToString(CultureInfo.InvariantCulture), _harness.Marker(), "the marker is untouched when no test runs");

            using (var status = _harness.Status())
            {
                var root = status.RootElement;
                Assert.AreEqual(Iso(T0 + 120), root.GetProperty("lastSuccessfulBackup").GetProperty("timestamp").GetString());
                Assert.AreEqual(Iso(T0), root.GetProperty("lastRestoreTest").GetProperty("timestamp").GetString(),
                    "the seeded last restore test survives the restart");
                Assert.IsTrue(root.GetProperty("lastRestoreTest").GetProperty("succeeded").GetBoolean());
                Assert.AreEqual(JsonValueKind.Null, root.GetProperty("lastValidationError").ValueKind);
            }
            _harness.AssertScratchDatabaseOnly();
        }

        [TestMethod]
        public void On_Demand_Backup_Request_Is_Processed_At_The_Next_Wake_And_Answered()
        {
            _harness.SeedRequest("req-backup", """{"operation":"backup"}""");

            var result = _harness.Run(maxWakes: 1);

            AssertCompleted(result);
            using (var answer = _harness.ReadResult("req-backup"))
            {
                Assert.IsNotNull(answer, "the sidecar must answer the request with a result file");
                Assert.IsTrue(answer.RootElement.GetProperty("ok").GetBoolean());
                Assert.AreEqual(DumpName(T0), answer.RootElement.GetProperty("backupName").GetString(),
                    "the request is processed before the scheduled pass, so it takes the plain timestamped name");
                Assert.AreEqual(2048, answer.RootElement.GetProperty("sizeBytes").GetInt32());
                Assert.AreEqual(Iso(T0), answer.RootElement.GetProperty("timestamp").GetString());
            }
            Assert.IsFalse(_harness.RequestFileExists("req-backup"), "a processed request file is removed");
            CollectionAssert.AreEqual(new[] { T0, T0 }, _harness.BackupTimes(),
                "the on-demand backup and the due scheduled backup both run at the first wake");
            using (var status = _harness.Status())
            {
                Assert.AreEqual(DumpName(T0).Replace(".dump", "-2.dump"),
                    status.RootElement.GetProperty("lastSuccessfulBackup").GetProperty("name").GetString(),
                    "the scheduled pass runs second and takes the suffixed name — same-second names never collide");
            }
        }

        [TestMethod]
        public void Restore_Request_Restores_Into_The_Live_Database_Under_The_Lock()
        {
            _harness.SeedDump(DumpName(T0));
            _harness.SeedRequest("req-restore", $"{{\"operation\":\"restore\",\"name\":\"{DumpName(T0)}\"}}");

            var result = _harness.Run(maxWakes: 1);

            AssertCompleted(result);
            using (var answer = _harness.ReadResult("req-restore"))
            {
                Assert.IsNotNull(answer);
                Assert.IsTrue(answer.RootElement.GetProperty("ok").GetBoolean());
            }
            Assert.IsFalse(_harness.LockExists(), "the sidecar releases the restore lock after the restore");
            Assert.IsTrue(_harness.Calls().Any(call => call.Contains("pg_restore --clean --if-exists --exit-on-error --dbname=" + LiveDatabase)),
                "the delegated restore runs pg_restore against the live database");
            Assert.AreEqual(LiveDatabase, _harness.RestoreDbs()[0], "the request restore hits the live database first");
            Assert.AreEqual(ScratchDatabase, _harness.RestoreDbs()[1], "the scheduled restore test still only touches the scratch database");
            Assert.IsTrue(_harness.PsqlDbs().Contains("postgres"), "remaining backends are terminated before the restore");
        }

        [TestMethod]
        public void Restore_Request_With_A_Traversal_Name_Is_Rejected_Without_Touching_The_Database()
        {
            _harness.SeedRequest("req-evil", """{"operation":"restore","name":"hambotv2-../../../etc.dump"}""");

            var result = _harness.Run(maxWakes: 1);

            AssertCompleted(result);
            using (var answer = _harness.ReadResult("req-evil"))
            {
                Assert.IsNotNull(answer);
                Assert.IsFalse(answer.RootElement.GetProperty("ok").GetBoolean());
                Assert.AreEqual("invalid backup name", answer.RootElement.GetProperty("message").GetString());
            }
            Assert.IsFalse(_harness.Calls().Any(call => call.Contains("--clean")), "no restore may run for an invalid name");
            Assert.IsFalse(_harness.RestoreDbs().Contains(LiveDatabase), "the live database is never touched");
        }

        [TestMethod]
        public void While_The_Restore_Lock_Is_Held_The_Loop_Idles_Completely()
        {
            _harness.SeedLock();
            _harness.SeedRequest("req-backup", """{"operation":"backup"}""");

            var result = _harness.Run(maxWakes: 2);

            AssertCompleted(result);
            Assert.AreEqual(0, _harness.BackupTimes().Count, "no scheduled backup runs while the lock is held");
            Assert.IsNull(_harness.ReadResult("req-backup"), "no request is processed while the lock is held");
            Assert.IsTrue(_harness.RequestFileExists("req-backup"), "the request waits for the lock to clear");
            Assert.IsTrue(_harness.LockExists(), "the sidecar never removes a lock it did not take");
        }

        [TestMethod]
        public void Unknown_Operation_And_Invalid_Json_Get_Failure_Results()
        {
            _harness.SeedRequest("req-unknown", """{"operation":"delete-everything"}""");
            _harness.SeedRequest("req-badjson", "this is not json");

            var result = _harness.Run(maxWakes: 1);

            AssertCompleted(result);
            using (var unknown = _harness.ReadResult("req-unknown"))
            {
                Assert.IsNotNull(unknown);
                Assert.IsFalse(unknown.RootElement.GetProperty("ok").GetBoolean());
                StringAssert.Contains(unknown.RootElement.GetProperty("message").GetString(), "unknown operation");
            }
            using (var badJson = _harness.ReadResult("req-badjson"))
            {
                Assert.IsNotNull(badJson);
                Assert.IsFalse(badJson.RootElement.GetProperty("ok").GetBoolean());
                StringAssert.Contains(badJson.RootElement.GetProperty("message").GetString(), "not JSON");
            }
        }

        [TestMethod]
        public void Stale_Request_Files_Expire_Without_Executing()
        {
            _harness.SeedRequest("req-stale", """{"operation":"backup"}""");
            File.SetLastWriteTimeUtc(Path.Combine(_harness.BackupsDir, ".requests", "req-stale.req"), DateTime.UtcNow.AddHours(-2));

            var result = _harness.Run(maxWakes: 1);

            AssertCompleted(result);
            Assert.IsFalse(_harness.RequestFileExists("req-stale"), "a request older than the expiry window is swept");
            Assert.IsNull(_harness.ReadResult("req-stale"), "an expired request never executes");
            CollectionAssert.AreEqual(new[] { T0 }, _harness.BackupTimes(), "only the due scheduled backup runs");
        }

        private static void AssertCompleted(RunResult result)
        {
            Assert.AreEqual(WakeCapExitCode, result.ExitCode,
                $"the script must end via the wake cap, not a crash.\nstdout:\n{result.StdOut}\nstderr:\n{result.StdErr}");
        }

        private static string Iso(long epoch) =>
            DateTimeOffset.FromUnixTimeSeconds(epoch).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        private static string DumpName(long epoch) =>
            "hambotv2-" + DateTimeOffset.FromUnixTimeSeconds(epoch).UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".dump";

        private static string? FindOnPath(string command)
        {
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var directory in path.Split(Path.PathSeparator))
            {
                var candidate = Path.Combine(directory, command);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            return null;
        }

        private sealed record RunResult(int ExitCode, string StdOut, string StdErr);

        /// <summary>
        /// A sidecar sandbox: stub bin directory, backups volume, fake clock, and call log.
        /// </summary>
        private sealed class SidecarHarness : IDisposable
        {
            private readonly string _root;
            private readonly string _realDate;

            public string BackupsDir { get; }
            private string BinDir { get; }
            private string StateDir { get; }
            private string ClockFile { get; }

            public SidecarHarness(long startEpoch, string realDate)
            {
                _realDate = realDate;
                _root = CreateExecutableTempDirectory();
                BinDir = Directory.CreateDirectory(Path.Combine(_root, "bin")).FullName;
                BackupsDir = Directory.CreateDirectory(Path.Combine(_root, "backups")).FullName;
                StateDir = Directory.CreateDirectory(Path.Combine(_root, "state")).FullName;
                ClockFile = Path.Combine(StateDir, "clock");
                File.WriteAllText(ClockFile, startEpoch.ToString(CultureInfo.InvariantCulture) + "\n");
                WriteStubs();
            }

            public RunResult Run(int maxWakes, IDictionary<string, string>? overrides = null)
            {
                var environment = new Dictionary<string, string>
                {
                    ["PATH"] = BinDir + Path.PathSeparator + (Environment.GetEnvironmentVariable("PATH") ?? ""),
                    ["FAKE_CLOCK_FILE"] = ClockFile,
                    ["FAKE_STATE_DIR"] = StateDir,
                    ["FAKE_MAX_WAKES"] = maxWakes.ToString(CultureInfo.InvariantCulture),
                    ["REAL_DATE"] = _realDate,
                    ["PGHOST"] = "db",
                    ["PGPORT"] = "5432",
                    ["PGUSER"] = "hambot",
                    ["PGPASSWORD"] = "test-password",
                    ["PGDATABASE"] = LiveDatabase,
                    ["BACKUP_DIR"] = BackupsDir,
                    ["BACKUP_INTERVAL"] = "100000",
                    ["BACKUP_CHECK_INTERVAL"] = "60",
                    ["BACKUP_TEST_INTERVAL"] = "1000",
                    ["BACKUP_RETENTION"] = "7",
                    ["BACKUP_MIN_SIZE"] = "1",
                    ["BACKUP_RCLONE_REMOTE"] = "",
                    ["BACKUP_SCRATCH_DB"] = ScratchDatabase,
                };
                if (overrides is not null)
                {
                    foreach (var pair in overrides)
                    {
                        environment[pair.Key] = pair.Value;
                    }
                }

                var startInfo = new ProcessStartInfo
                {
                    FileName = FindOnPath("bash")!,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                };
                startInfo.ArgumentList.Add(ScriptPath);
                foreach (var pair in environment)
                {
                    startInfo.Environment[pair.Key] = pair.Value;
                }

                using var process = Process.Start(startInfo)!;
                var stdOut = process.StandardOutput.ReadToEndAsync();
                var stdErr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(60_000))
                {
                    process.Kill(entireProcessTree: true);
                    Assert.Fail($"the sidecar did not terminate within 60s.\nstdout:\n{stdOut.Result}\nstderr:\n{stdErr.Result}");
                }
                process.WaitForExit();
                return new RunResult(process.ExitCode, stdOut.Result, stdErr.Result);
            }

            public void SeedMarker(long epoch) =>
                File.WriteAllText(Path.Combine(BackupsDir, ".last-restore-test"), epoch.ToString(CultureInfo.InvariantCulture));

            public void SeedDump(string name) =>
                File.WriteAllBytes(Path.Combine(BackupsDir, name), new byte[2048]);

            public void SeedRequest(string id, string json)
            {
                Directory.CreateDirectory(Path.Combine(BackupsDir, ".requests"));
                File.WriteAllText(Path.Combine(BackupsDir, ".requests", $"{id}.req"), json);
            }

            public bool RequestFileExists(string id) =>
                File.Exists(Path.Combine(BackupsDir, ".requests", $"{id}.req"));

            public JsonDocument? ReadResult(string id)
            {
                var path = Path.Combine(BackupsDir, ".requests", $"{id}.result");
                return File.Exists(path) ? JsonDocument.Parse(File.ReadAllText(path)) : null;
            }

            public void SeedLock() =>
                Directory.CreateDirectory(Path.Combine(BackupsDir, ".restore-lock"));

            public bool LockExists() =>
                Directory.Exists(Path.Combine(BackupsDir, ".restore-lock"));

            public List<string> RestoreDbs() => ReadLines("restore_dbs");

            public List<string> PsqlDbs() => ReadLines("psql_dbs");

            public string? Marker() => ReadStateFile(Path.Combine(BackupsDir, ".last-restore-test"));

            public long MarkerAsLong() => long.Parse(Marker()!, CultureInfo.InvariantCulture);

            public int Count(string name) => int.Parse(ReadStateFile(Path.Combine(StateDir, name)) ?? "0", CultureInfo.InvariantCulture);

            public List<long> BackupTimes() => ReadTimes("backup_times");

            public List<long> RestoreTimes() => ReadTimes("restore_times");

            public List<string> Calls() =>
                File.Exists(Path.Combine(StateDir, "calls"))
                    ? File.ReadAllLines(Path.Combine(StateDir, "calls")).ToList()
                    : new List<string>();

            public JsonDocument Status() =>
                JsonDocument.Parse(File.ReadAllText(Path.Combine(BackupsDir, ".backup-status")));

            /// <summary>Restore tests must only ever touch the scratch database, never the live one.</summary>
            public void AssertScratchDatabaseOnly()
            {
                foreach (var name in new[] { "created_dbs", "restore_dbs", "psql_dbs", "dropped_dbs" })
                {
                    foreach (var line in ReadLines(name))
                    {
                        Assert.AreEqual(ScratchDatabase, line, $"{name} must only ever name the scratch database");
                    }
                }
                foreach (var call in Calls())
                {
                    Assert.IsFalse(call.Contains(LiveDatabase), $"no call may reference the live database: {call}");
                }
            }

            private List<long> ReadTimes(string name) =>
                ReadLines(name).Select(l => long.Parse(l, CultureInfo.InvariantCulture)).ToList();

            private List<string> ReadLines(string name)
            {
                var path = Path.Combine(StateDir, name);
                return File.Exists(path) ? File.ReadAllLines(path).Where(l => l.Length > 0).ToList() : new List<string>();
            }

            private static string? ReadStateFile(string path) => File.Exists(path) ? File.ReadAllText(path).Trim() : null;

            public void Dispose()
            {
                try { Directory.Delete(_root, recursive: true); } catch { /* best-effort cleanup */ }
            }

            private static string CreateExecutableTempDirectory()
            {
                foreach (var baseDirectory in new[]
                 {
                     Path.GetTempPath(),
                     Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                 })
                {
                    var candidate = Path.Combine(baseDirectory, "hambotv2-sidecar-test-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(candidate);
                    if (CanExecute(candidate))
                    {
                        return candidate;
                    }
                    Directory.Delete(candidate, recursive: true);
                }
                throw new InvalidOperationException("No executable temporary directory is available for the sidecar tests.");
            }

            private static bool CanExecute(string directory)
            {
                var probe = Path.Combine(directory, "probe.sh");
                File.WriteAllText(probe, "#!/usr/bin/env bash\nexit 0\n");
                File.SetUnixFileMode(probe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                try
                {
                    using var process = Process.Start(new ProcessStartInfo(probe) { UseShellExecute = false })!;
                    return process.WaitForExit(10_000) && process.ExitCode == 0;
                }
                catch
                {
                    return false;
                }
            }

            private void WriteStubs()
            {
                WriteStub("date", """
                    #!/usr/bin/env bash
                    # Test double: formats the fake clock epoch with the real date.
                    epoch=$(cat "$FAKE_CLOCK_FILE")
                    format="${!#}"
                    exec "$REAL_DATE" -u -d "@$epoch" "$format"
                    """);

                WriteStub("sleep", """
                    #!/usr/bin/env bash
                    # Test double: advances the fake clock by the requested seconds. Past the
                    # wake cap it exits 42, which ends the sidecar loop via set -e.
                    count=0
                    [ -f "$FAKE_STATE_DIR/wakes" ] && count=$(cat "$FAKE_STATE_DIR/wakes")
                    count=$((count + 1))
                    echo "$count" > "$FAKE_STATE_DIR/wakes"
                    if [ "$count" -gt "$FAKE_MAX_WAKES" ]; then
                        exit 42
                    fi
                    epoch=$(cat "$FAKE_CLOCK_FILE")
                    echo $((epoch + $1)) > "$FAKE_CLOCK_FILE"
                    exit 0
                    """);

                WriteStub("pg_dump", """
                    #!/usr/bin/env bash
                    echo "pg_dump $*" >> "$FAKE_STATE_DIR/calls"
                    cat "$FAKE_CLOCK_FILE" >> "$FAKE_STATE_DIR/backup_times"
                    count=0
                    [ -f "$FAKE_STATE_DIR/pg_dump_count" ] && count=$(cat "$FAKE_STATE_DIR/pg_dump_count")
                    echo $((count + 1)) > "$FAKE_STATE_DIR/pg_dump_count"
                    if [ -n "${FAKE_PG_DUMP_FAIL:-}" ]; then
                        echo "pg_dump: simulated failure" >&2
                        exit 1
                    fi
                    path=""
                    for arg in "$@"; do
                        case "$arg" in
                            --file=*) path="${arg#--file=}" ;;
                        esac
                    done
                    if [ -z "$path" ]; then
                        echo "pg_dump: missing --file argument" >&2
                        exit 1
                    fi
                    head -c 2048 /dev/zero > "$path"
                    exit 0
                    """);

                WriteStub("pg_restore", """
                    #!/usr/bin/env bash
                    echo "pg_restore $*" >> "$FAKE_STATE_DIR/calls"
                    if [ "${1:-}" = "--list" ]; then
                        if [ -n "${FAKE_PG_RESTORE_LIST_FAIL:-}" ]; then
                            echo "pg_restore: simulated catalog failure" >&2
                            exit 1
                        fi
                        printf '%s\n' \
                            '3121; 12345 12346 TABLE public quotes hambot' \
                            '3122; 12347 12348 TABLE public guildsettings hambot'
                        exit 0
                    fi
                    db=""
                    for arg in "$@"; do
                        case "$arg" in
                            --dbname=*) db="${arg#--dbname=}" ;;
                        esac
                    done
                    echo "$db" >> "$FAKE_STATE_DIR/restore_dbs"
                    cat "$FAKE_CLOCK_FILE" >> "$FAKE_STATE_DIR/restore_times"
                    count=0
                    [ -f "$FAKE_STATE_DIR/restore_test_count" ] && count=$(cat "$FAKE_STATE_DIR/restore_test_count")
                    echo $((count + 1)) > "$FAKE_STATE_DIR/restore_test_count"
                    if [ -n "${FAKE_PG_RESTORE_FAIL:-}" ]; then
                        echo "pg_restore: simulated restore failure" >&2
                        exit 1
                    fi
                    exit 0
                    """);

                WriteStub("psql", """
                    #!/usr/bin/env bash
                    echo "psql $*" >> "$FAKE_STATE_DIR/calls"
                    db=""
                    previous=""
                    for arg in "$@"; do
                        if [ "$previous" = "-d" ]; then
                            db="$arg"
                        fi
                        previous="$arg"
                    done
                    echo "$db" >> "$FAKE_STATE_DIR/psql_dbs"
                    echo "1"
                    exit 0
                    """);

                WriteStub("createdb", """
                    #!/usr/bin/env bash
                    echo "createdb $*" >> "$FAKE_STATE_DIR/calls"
                    echo "${!#}" >> "$FAKE_STATE_DIR/created_dbs"
                    exit 0
                    """);

                WriteStub("dropdb", """
                    #!/usr/bin/env bash
                    echo "dropdb $*" >> "$FAKE_STATE_DIR/calls"
                    echo "${!#}" >> "$FAKE_STATE_DIR/dropped_dbs"
                    exit 0
                    """);

                WriteStub("pg_isready", """
                    #!/usr/bin/env bash
                    exit 0
                    """);

                WriteStub("rclone", """
                    #!/usr/bin/env bash
                    echo "rclone $*" >> "$FAKE_STATE_DIR/calls"
                    exit 0
                    """);
            }

            private void WriteStub(string name, string content)
            {
                var path = Path.Combine(BinDir, name);
                File.WriteAllText(path, content.Replace("\r\n", "\n") + "\n");
                File.SetUnixFileMode(path,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
        }
    }
}
