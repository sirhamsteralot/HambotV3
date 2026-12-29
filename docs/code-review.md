# Code Review — 2026-12-25

Full-repo review of `HambotV2/`, `BotTests/`, `scripts/`, the Jenkinsfiles, Docker/compose files, and `docs/`. Method: seven parallel area reviewers plus cross-cutting scans (dead-type detection, async anti-patterns, DI wiring, configuration patterns); the highest-severity claims were spot-verified directly. Findings reported by multiple independent reviewers are marked **(×N)**.

Convention: **outstanding findings only** — remove a row when it is fixed or explicitly accepted (mirrors [`roadmap.md`](roadmap.md)); fold any as-built behavior change into [`software-design.md`](software-design.md) / [`software-requirements.md`](software-requirements.md) at sign-off. File:line references are to the code as of the review date. The roadmap task tracking this document lives in [`roadmap.md`](roadmap.md) (§ Maintenance).

What was checked and found clean: no TODO/FIXME markers, no `async void`, no `.Result`/`.Wait()` in production code, no unused internal types (repo-wide scan), no `Task.Run` abuse.

## 1. Security & data integrity

No outstanding findings — every row of this chapter was resolved on 2026-12-25 (fixes) or explicitly accepted (see *Accepted findings* at the end): the secrets file is excluded from build/publish output; on-demand backup/restore is delegated to the sidecar over request files (the bot runs no pg tools, so no credential travels in process arguments); the sidecar loop runs as an unprivileged user on a group-shared volume with mktemp+rename publishing; both restore paths take a safety dump and the shared restore lock; maintenance-mode entry is atomic; deploys take a pre-deploy safety dump that rollback restores.

## 2. Correctness

| Severity | Location | Finding → fix |
|---|---|---|
| medium | `Watchdog/OperatorNotificationSender.cs:40-46` | owner DM path threw a `NullReferenceException` inside Discord.Net's `RestDMChannel` constructor during a live watchdog alert (observed in field testing, 2026-12-25); the publisher fell back to the operator channel, so owner DMs silently never arrive → reproduce, isolate the trigger (cached vs REST user), and fix or document the fallback |
| high | `Commands/SystemCommands/CommandPermission.cs:55` **(×2, verified)** | escalation guard treats a missing override row as tier 0 (`?? PermissionTier.Everyone`) instead of the command's built-in tier — a tier-2 admin can lower an unmodified tier-4 command (`health`, `restorebackup`) and invoke it → resolve `DefaultPermissionTier` via `ICommandService`; add a no-override regression test |
| high | `Connections/DiscordClient.cs:130`; `Commands/VirtualCommandRunner.cs:52-56` **(×2)** | disposable transient handlers resolved from the root provider — MS.DI retains every handler and `DatabaseContext` until shutdown (per-message memory growth) → `IServiceScopeFactory`, one scope per message |
| high | `Llm/ChatContextCollector.cs:85-92` **(×2)** | character-cap loop subtracts line lengths without removing lines — over-budget context returned, single oversized line passed through, `RemoveAt` branch unreachable → evict oldest lines inside the loop |
| high | `ReactionHighscores/ReactionHighscoreService.cs:77-93,171-216` **(×2, verified)** | `ReactionEvent.Added` is populated but never read — removal events can create/edit announcements and an initial zero-score can announce "New highscore: 0", contrary to design §3.25 → gate announcements on `Added && peakRose && PeakScore > 0` |
| high | `Llm/PresenceUpdateService.cs:177-187,194` **(×2)** | `ApplyActivityAsync`/`ApplyBioAsync` results ignored (always reports `Applied`); guild-scoped runs always resolve the global persona, ignoring `GuildSetting.Persona` → return `Failed`; resolve the effective persona per guild |
| high | `Backups/IBackupManager.cs:55-70,106-152` **(×2-3)** | stdout redirected but never drained (pipe-fill deadlock); cancellation neither kills the child process nor propagates; failed `pg_dump` leaves a partial `.dump` listed as valid; second-resolution filenames collide between on-demand and sidecar backups → drain both streams, kill the process tree on cancellation, delete partials on every failure, unique names in both writers |
| high | `SlashCommands/SlashCommandService.cs:33-36,114-140` | gateway event handler awaits the entire command pipeline (slow commands block later gateway events); an empty `Replies` (reachable for banned invocations) leaves the deferred interaction spinning forever → acknowledge immediately + observed background queue; delete the deferred response for silent outcomes |
| high | `ReactionHighscores/ReactionHighscoreService.cs:49-60,144-162,364-420` | fire-and-forget reaction handlers with no per-guild/post locking (duplicate announcements, PK races, stale post-ID writes); blanket catches turn partial reactor reads into authoritative results and valid `ReactionScore` rows get deleted; failed edits still update `LastContent` so retries are skipped → keyed async locks, explicit success/failure results, commit state only on success |
| medium | `Llm/ILlmGate.cs:92-110` | daily budget checked before an `await` but incremented after — concurrent calls can exceed the cap; failed requests never consume it → atomic reservation |
| medium | `Llm/ILlmUsageTracker.cs:36-79` | singleton mutates a plain `Dictionary` without synchronization and exposes the live dictionary → one lock, immutable snapshots |
| medium | `Llm/ChatParticipationService.cs:62-64,152-177,383-405,538-559` **(×2)** | every human message opens a DB scope before the cheap gate checks; activity/guild/author entries never evicted; `PassesHardBounds`/`RollDay` access state outside `ActivityLock`; fire-and-forget handling with no shutdown token → early returns, pruning, one lock, tracked tasks |
| medium | `Commands/CooldownService.cs:44-54` **(×2)** | cooldown check-and-set is non-atomic (`TryGetValue` then indexer); expired entries never evicted despite the "bounded" comment → per-key atomic update, `MemoryCache` with size limit |
| medium | `Commands/CommandService.cs:109-117,144-147` **(×2)** | lazy registration of the singleton registry is not thread-safe; a failed registration leaves a partial registry → eager registration or `Lazy<T>`/lock with publish-after-success |
| medium | `Commands/QuoteCommands/QuoteCommand.cs:95-96` **(×2)** | negative out-of-range quote numbers wrap into valid `int` keys (`-4294967296` → quote `#0`); only the positive bound is checked → require `>= int.MinValue and <= int.MaxValue` |
| medium | `LinkFix/ILinkPreviewProbe.cs:92-99` | truncated/oversized preview response accepted as `Video` when a video tag appears inside the cap, contradicting FR-200's fail-closed rule; the test codifies the wrong behavior → check truncation first, assert no repost and no cached verdict |
| medium | `Commands/QuoteCommands/QuoteCommand.cs:115-128`; `ImportQuotesCommand.cs:83-101`; `RemindMeCommand.cs:79-106` | number allocation (`MAX+1`) and reminder-cap enforcement are check-then-insert races → DB counter/sequence in a transaction, retry unique-key conflicts |
| medium | `Commands/GuildSettingsService.cs:54-101`; `Connections/GuildSettingStore.cs:8-13` **(×2)** | setters duplicate the upsert logic, update the cache before the caller saves (failed save leaves the cache advertising uncommitted state), and bypass the documented `GuildSettingStore` path; the store's find-then-add upsert is not atomic across contexts → single async upsert path, cache refresh only after successful save, `INSERT ... ON CONFLICT` |
| medium | `LinkFix/LinkMappingStore.cs:90-157` | concurrent `SetAsync`/`ClearAsync` can install an older snapshot after a newer write — stale mappings indefinitely → write semaphore or snapshot versioning |
| medium | `Mcp/McpServerService.cs:54-74` | the optional Kestrel host has no exception containment and is marked "listening" before `RunAsync` — a bind failure can stop the whole bot → `StartAsync`/`WaitForShutdownAsync` with try/catch/finally |
| medium | `Mcp/McpTools.cs:233-452` | only four lookup tools check maintenance mode, contradicting the design doc's "every tool declines" → centralize the check in the invocation wrappers |
| medium | `Mcp/McpTools.cs:108-116`; `Commands/CommandService.cs:109-117` | `list_commands` can race the gateway's first command through the same unguarded lazy-registration flag → see CommandService registration fix |
| medium | `Watchdog/NotificationPublisher.cs:69-106` | failed sends consume rate-limit slots and set `_lastPostedMessage` before delivery — a retry is collapsed as a duplicate although no post succeeded → commit dedupe/rate-limit state only after success |
| medium | `Watchdog/WatchdogService.cs:205-213` | `IsBackupOverdue` returns true immediately when a status exists without a successful backup, before reading interval/grace — contradicts the documented behavior → measure from `UpdatedAt + interval + grace` |
| medium | `Backups/BackupStatusFile.cs:44-58`; `Watchdog/WatchdogService.cs:201-226` | a corrupt/unreadable status file collapses into `null`, which the watchdog reads as "no sidecar" — silently disabling overdue monitoring → distinguish missing/unreadable/valid |
| medium | `Scheduling/ScheduledMessageDeliveryService.cs:86-92` | the empty-set branch awaits only the local signal — the advertised ten-second fallback poll is never armed, so out-of-band inserts can remain undelivered indefinitely → race the signal against the fallback delay |
| medium | many command replies can exceed Discord's 2,000-character limit **(×2)** — `RemindersCommand.cs:38-47`, `ListResponsesCommand.cs:24-36`, `LinkFixMapCommand.cs:48-102`, `LlmChannelsCommand.cs:39-46`, `LlmKeywordsCommand.cs:31-38`, `PersonaCommand.cs:58-72`, `ReactionHighscoresCommand.cs:83-84`, `ReactionHighscoreBoard.cs:18-38` | no size bound or pagination → one shared Unicode-safe formatter/paginator with a deterministic budget |
| medium | `Commands/QuoteCommands/QuoteCommand.cs:52-54`; `RemindMeCommand.cs:127-130`; `RemindersCommand.cs:38-47` | tier-0 users' stored text is echoed with Discord's default allowed mentions — `@everyone` in a quote/reminder pings when listed or recalled → `AllowedMentions.None` for user-generated content |
| medium | `Llm/LlmSettings.cs:242-284`; `Commands/LlmCommands/LlmParticipationCommand.cs:101-115` **(×2)** | knob validation uses the current culture, accepts non-finite values, and casts unchecked integral doubles to `int` (`1e300` wraps) → `InvariantCulture`, `double.IsFinite`, range checks |
| medium | `Llm/ChatParticipationService.cs:262,318-319` | `\b` keyword wrapping makes configured keywords like `C++` or `.net` unable to match → `(?<!\w)`/`(?!\w)` around `Regex.Escape` |
| low | `Mcp/McpBearerAuthentication.cs:16-18` | auth-scheme comparison is case-sensitive although HTTP schemes are case-insensitive → `AuthenticationHeaderValue.TryParse` + `OrdinalIgnoreCase` |
| low | `Llm/MistralLmClient.cs:39-69` | transport/JSON exceptions escape as `HttpRequestException`/`JsonException` despite the `LlmClientException` contract → wrap non-cancellation failures |
| low | `BotVersion.cs:47` **(×2)** | `TrimStart('v')` removes every leading `v` while `scripts/deploy.sh:73` removes exactly one — repeated-`v` tags fail deploy verification → remove at most one prefix, align both |
| low | `Commands/SystemCommands/ProfileImageCommandBase.cs:132-143` | `catch (Exception)` silently converts every failure into the same user reply, unlogged → catch expected exceptions, log, let cancellation propagate |

## 3. Architecture (systemic)

| # | Finding → fix |
|---|---|
| 1 | **Cancellation tokens are absent across the whole pipeline** **(×4)**: `ICommand.ExecuteCommand`/`ICommandHandler`, all MCP async APIs, and the operational Discord senders (quote/reminder/watchdog/notification) accept no token, so shutdown and client disconnects cannot cancel EF queries, HTTP calls, process runs, or Discord REST ops → flow a token from gateway/interaction/MCP request through every layer into `SaveChangesAsync(ct)`, `RequestOptions.CancelToken`, and process waits |
| 2 | **Synchronous EF Core queries on async paths** **(×3)**: `FirstOrDefault`/`ToList` inside async handlers, including on the gateway path (`DiscordClient.cs:123-125` → blocking DB read on cache miss via `GuildSettingsService.cs:47-50`) and inside LLM model-call paths (`LlmRuntimeSettings.cs:68-72`) → `FindAsync`/`FirstOrDefaultAsync`/`ToListAsync` with the pipeline token |
| 3 | **Fire-and-forget event handlers with no shutdown story** **(×3)**: `ChatParticipationService`, `EmbedLinkRepostService`, `ReactionHighscoreService` detach no handlers, track no tasks, own no `CancellationTokenSource`; timers are never disposed → disposable singletons owning a shutdown token, handler detachment, timer disposal, bounded concurrency |
| 4 | **Hand-rolled configuration parsing; the Options pattern is used nowhere**: ~10 settings classes each implement `FromConfiguration`/`TryParse` with duplicated int/bool parsing and fallback logic → `AddOptions<T>().Bind(...).ValidateDataAnnotations().ValidateOnStart()` deletes hundreds of lines and fails fast at startup |
| 5 | **Manual DI construction in `Program.cs`** where the container could inject: `McpTools`, `LlmGate`, `ScheduledMessageDeliveryService<T>`, `PresenceService`, `GuildSettingsService` are `new`'d with 6-9 argument lists that must be maintained on every constructor change; `GuildSettingsService` additionally takes the root `IServiceProvider` (service locator) → plain `AddSingleton<I, Impl>()` registrations; inject `IServiceScopeFactory` instead of `IServiceProvider` |
| 6 | **Unbounded in-memory state in singletons** **(×4)**: cooldown entries, `QuoteSearchBacklog` (every searcher retained with up to 100 entities), `LinkVideoProbe` cache, chat-participation activity/guild/author dictionaries, link-fix cooldowns, per-announcement edit states → `MemoryCache` with expiration/size limits or explicit eviction |
| 7 | **Test-only code in production**: many command constructors take optional dependencies so tests can build incomplete registries, and several commands contain production-unreachable "not configured" null branches that tests explicitly assert (`PresenceCommand.cs`, `ProfileImageCommandBase.cs`, `HealthCommand.cs`, `LinkFixMapCommand.cs`, `LlmStatusCommand.cs`) — tests pass while production DI registrations could be missing → require dependencies, fail fast, supply fakes through test fixtures |
| 8 | **`CommandService`/`RegisterAllCommands` god-class registration chain** (~20 constructor dependencies; every feature addition edits the center) → compose via `IEnumerable<ICommand>`/module DI, keep `RegisterCommand` as the contract chokepoint |
| 9 | `Program.cs:55` — `AddSingleton(new DiscordSocketClient(...))` registers an externally created instance that MS.DI does **not** dispose, contradicting the ownership comments → factory registration |
| 10 | `Program.cs:26-30` — `CreateApplicationBuilder` already registers command-line configuration; appending `appsecrets.json` and environment variables afterwards lets files/env override explicit command-line arguments and registers env vars twice → explicit provider order, command-line last |
| 11 | The single-implementation "gateway seam" interfaces (`IPresenceGateway`, `IReactionHighscoreGateway`, etc.) are a deliberate, mostly justified testability pattern — keep, but note `ILlmUpdateService` (an alias registration of `PresenceUpdateService`) and `ICommandContext` add indirection without a second implementation |

## 4. Dead code

| Location | Finding → fix |
|---|---|
| `Connections/DatabaseContext.cs:321,326` | `ReactionScore.ChannelId`/`AuthorId` are write-only (only assignments in `ReactionHighscoreService.cs:154-156`); reads use duplicate fields on `ReactionHighscore` → remove the columns via migration or consume them |
| `Reminders/ScheduledReminderMessage.cs:8-12` | DTO `RecurrenceInterval` is populated but never read (recurrence uses the reloaded entity) → remove the property and projection argument |
| `Backups/BackupStatusFile.cs:7`; `Watchdog/HealthReport.cs:112-118` | `BackupValidationError.Message` has no production reader; health ignores `LastValidationError` and reports "no backup status available" when a validation-failure status exists → expose through `HealthSnapshot`/`HealthCommand` |
| `ReactionHighscores/ReactionHighscoreService.cs:346-355` | `TrackPostEdit`'s `postId` parameter is unused → remove it or store the generation in `PostEditState` |
| `Mcp/IMcpTools.cs:1` | unused `using Discord;` → remove |
| `docs/manual-test-plan.md:148`; `.env.example:109-113`; `docker-compose.yml:125-126` | rollout checklist sets `RETENTION`/`TEST_INTERVAL` but Compose reads `BACKUP_RETENTION`/`BACKUP_TEST_INTERVAL` — dead assignments → rename |
| `sandbox/agent/compose.yaml:35-41`; `entrypoint.sh:11-20` | `AGENT=none` still installs the CLI at startup; the unversioned `uv tool upgrade/install` defeats the pinned `AGENT_CLI_VERSION` → skip install for `none`, install exactly the pinned version |
| `BotTests/TestBackupSidecar.cs:443,463,505` | fake restore-failure and rclone-offsite switches are disconnected from every test → add tests or remove the knobs |
| `BotTests/` (17 files) | per-command tests re-assert the registration contract (tiers, categories, slash metadata) that AGENTS.md explicitly forbids re-asserting per command → delete; keep the central contract tests in `TestCommandInfrastructure`/`TestSlashCommands` |
| `BotTests/TestBackups.cs:56`; `TestChatParticipation.cs:337`; `TestReminders.cs:499-500`; `TestLlm.cs:1085-1086,1185` | unused publisher property, unused local, duplicated assertion, abandoned gate creation → remove |

## 5. Duplication

| Locations | Duplicated logic → fix |
|---|---|
| `Connections/DiscordClient.cs:127` vs `Commands/CommandParsing.cs:18-36` **(×2)** | command-prefix parsing with different trimming/whitespace semantics — leading-whitespace commands pass the parser but never reach the handler → one shared `HasIdentifier` predicate/tokenizer |
| `Commands/CommandContext.cs:28-38` vs `PermissionsService.cs:32-38` | effective-tier resolution reimplemented (sync vs async copies that can drift) → inject one resolver |
| `Commands/SystemCommands/HelpCommand.cs:84-98` vs `CommandSuggestions.cs:25-30` | tier overrides resolved with an N+1 query loop in help vs a bulk query in suggestions → one shared bulk resolver |
| `QuoteOfTheDayChannelSender.cs:26-31`; `OperatorNotificationSender.cs:12-46`; `ReminderDmSender.cs:21-24`; `NotificationPublisher.cs:51-55` **(×2)** | channel/user resolution (cache→REST fallback) and send reimplemented per sender with inconsistent null handling and cancellation → one shared cancellable resolver/DM helper |
| `Mcp/McpTools.cs:132-164` vs `Llm/LlmOutputValidator.cs:11-24` vs presence/bio command classes | presence/bio validation in at least three places with different trimming order — the same input is accepted by one surface and rejected by another → one shared validator in `Connections/` |
| `scripts/backup/run-backup.sh:38-158` vs `Backups/IBackupManager.cs:24-118` **(×2)** | dump naming, size validation, catalog validation, restore behavior implemented independently in shell and C# and already drifted → shared helper or delegate on-demand operations to the sidecar |
| `Jenkinsfile:39-65`; `Jenkinsfile.security:52-65`; `Jenkinsfile.security-fix:105-142` **(×2)** | build/tool-install logic copied across three pipelines and drifted (main detects ARM; security pipelines hardcode `jq-linux-amd64`) → Jenkins shared library + one arch-detecting, checksum-verifying install script |
| `scripts/deploy.sh:64-76` vs `BotVersion.cs:45-55` **(×2)** | `BotVersion.Format` reimplemented in shell despite the "exactly one place" comment → expose a `--print-version` mode backed by `BotVersion.Format` |
| `LinkFix/LinkFixSettings.cs:36-62`; `ReactionHighscores/ReactionHighscoresSettings.cs:29-47` (+ the other settings records) | positive-int/bool config parsing and fallback duplicated per settings class → shared configuration readers (or the Options pattern, §3.4) |
| `ReactionHighscoreChannelCommand.cs:35-77`; `ReactionHighscoreBoardCommand.cs:38-87` | near-identical show/off/parse/validate/save flow → shared channel-setting command base |
| `LlmStatusCommand.cs:40-45`; `ModelCommand.cs:48-53`; `LlmRuntimeSettings.cs:36-46` | global model resolution repeated per surface → resolve the global layer once per report |
| `BotTests/` — `TestChatParticipation.cs:84-88`, `TestLinkFix.cs:134-138`, `TestLlm.cs:78-82`, `TestReactionHighscores.cs:199-203` | `ScopeFactoryFor` duplicated in four fixtures, each registering one singleton `DbContext` across scopes (unlike production, unsafe for concurrent EF work) → one shared fixture with transient contexts (the `TestMcp`/`TestReminders` pattern) |
| `BotTests/` — `TestBackups.cs:507`; `TestReminders.cs:669`; `DiscordTestDoubles.cs:87,114-132`; `TestBotBans.cs:143-167`; `TestCommandHandler.cs:101-121` | clock-pumping/wait helpers and Discord send-recorder setup reimplemented repeatedly → consolidate in `DiscordTestDoubles` |
| `BotTests/TestHelp.cs:29-34`; `TestPermissionCommands.cs:32-49`; `TestAgentTier.cs:54`; `TestGuildSettings.cs:59` | test helpers choose DM-vs-guild from `guildOwnerId` or always build guild messages instead of using `guildId` — contradictory message/context pairs, cross-guild tests with mismatched IDs → one shared command-execution fixture keyed on `guildId` |
| 14 command files (e.g. `CommandPermission.cs:33`, `BanUserCommand.cs:62`, `RestoreBackupCommand.cs:56-71`, `LlmContextCommand.cs:34,48`) | user-facing instructions hard-code `!` instead of the effective guild identifier — wrong in guilds with a custom identifier → use `context.CommandIdentifier` everywhere |

## 6. Replaceable with library calls

| Hand-rolled | Library replacement | Location |
|---|---|---|
| custom search backlog, video-probe cache, cooldown store **(×3)** | `MemoryCache` (expiration + size limit; per-key single-flight for the probe) | `QuoteSearchPagination.cs:16-38`; `LinkVideoProbe.cs:15,28-84`; `CooldownService.cs` |
| materialize-then-`RemoveRange` clear/expire paths | EF Core `ExecuteDeleteAsync` (keep an InMemory-compatible path for tests) | `LlmKeywordsCommand.cs:42-45`; `ReactionTrackClearCommand.cs:35-41`; `ReactionHighscoreIgnoreCommand.cs:62-67`; `BanListCommand.cs:31-38` |
| sync `FirstOrDefault` primary-key lookups **(×2)** | `Find`/`FindAsync` + `SaveChangesAsync(ct)` | `Llm/BotSettingOverride.cs:10-31` and the sync-EF paths of §3.2 |
| manual `NpgsqlConnection` health check | `DatabaseFacade.CanConnectAsync` over a scoped `DatabaseContext` | `Watchdog/HealthReport.cs:40,50,60,82-94` |
| materialize all quotes, apply the 50-cap in memory | `CountAsync` + ordered `Take(50).ToListAsync(ct)` | `Mcp/McpTools.cs:351-363` |
| manual URI authority/port/query/fragment parsing | `Uri.TryCreate` for validation/host extraction | `LinkFix/LinkRewriter.cs:105-132` |
| manual emoji mention splitting | `Emote.Parse` (already used in the same class) | `ReactionHighscores/ReactionEmojiKey.cs:17-19` |
| UTF-16 range slicing (can split a surrogate pair) | `Rune`/`StringInfo` text-element truncation, reused by the §2 message-size fix | `Commands/QuoteCommands/QuoteCommand.cs:58-62` |
| hand-rolled per-class config parsing (~10 classes) | Options pattern with validation (§3.4) | project-wide |
| same-line XML parsing in bash (cannot read the multiline EF Core reference, yet records bumps that never happened) | `xmlstarlet`/`XDocument`, verify the real diff | `scripts/security/autofix-criticals.sh:91-143` |
| manual auth-header comparison | `AuthenticationHeaderValue.TryParse` | `Mcp/McpBearerAuthentication.cs:16-18` |
| `dotnet build` then `dotnet publish` (build chain runs twice) | single restore-and-publish or `--no-build` | `HambotV2/Dockerfile:21-32` |
| hand-rolled retry/polling loops in `PresenceUpdateService` | the shared `PeriodicJobHost` (roadmap already tracks the migrate-or-document decision) | `Llm/PresenceUpdateService.cs` |

## 7. Docs vs. code

| Location | Mismatch → fix |
|---|---|
| `software-design.md:48,56,527-559` **(×4, verified absent)** | §3.20 presents `ContextPipelineHost`/`IContextTrigger`/`IContextCollector`/`LlmPipeline` as as-built with DI registrations; no such types, registrations, or tests exist (the roadmap itself still calls the pipeline planned) → move §3.20 to roadmap-only until implemented |
| `software-design.md:28,48,695-744,803,828`; `software-requirements.md:303-320,380` **(×3, verified absent)** | FuelUsageMonitor/Torque ingestion is documented as implemented (DI, health rows, tests, `FUELUSAGEMONITOR_*` mappings, a second published port); no directory, types, registrations, tests, or compose keys exist → correct the as-built claims or implement |
| `roadmap.md` Phase #2/#3 entries **(×2)** | the roadmap lists LLM chat participation and emoji reaction highscores as "specified, ready to implement", but both are implemented with tests (`ChatParticipationService.cs`, `ReactionHighscores/`, `TestChatParticipation.cs`, `TestReactionHighscores.cs`) → reconcile sign-off status per the roadmap's own rule |
| `manual-test-plan.md:71-76` | restore drill uses nonexistent `!quote add`/`!quote remove` subcommands → use `!quote <marker>`, `!removequote <n>`, `!quote <n>` |
| `manual-test-plan.md:126-128` | operator restore drill leaves an invalid token configured, then requires the gateway-connected startup line — a guaranteed timeout → restore the valid token first or stop the container instead |
| `manual-test-plan.md:9-40`; `docker-compose.yml:9,38,121` | the copyable test `.env` omits mandatory `POSTGRES_PASSWORD` — `compose up` fails required-variable checks → include it |
| `software-design.md:794,800`; `docker-compose.yml:46-96`; `.env.example:22-74` | advertised wildcard mappings incomplete: `Watchdog:OverdueGraceMinutes` and `Llm:Chat:Model` have no `WATCHDOG_OVERDUE_GRACE_MINUTES`/`LLM_CHAT_MODEL` entries → add the mappings or narrow the docs |
| `AGENTS.md:22` vs `Program.cs:55-59` | AGENTS.md's gateway-intent list omits `GuildMessageReactions`, which the composition root and design include → add it |
| `appsettings.json:36-85` vs the settings parsers **(×2)** | shipped defaults duplicated in JSON and parser constants (e.g. `LinkFixSettings.cs:11-12`) — production config and no-config fallback can drift → one source of truth |
| `Commands/SystemCommands/SettingsCommand.cs:146` **(×2)** | settings output directs users to a nonexistent unified `llm` command (design §3.12 specifies separate top-level commands) → name the actual commands |
| `Commands/CommandHandler.cs:234-236` | dispatch does not enforce the documented custom-response attachment rejection (design §3.7) — creation rejects attachments but dispatch sends the stored text regardless → check `Attachments.Count` before dispatch |

## 8. Test suite (`BotTests/`, ~16k lines — larger than the product)

| Severity | Finding → fix |
|---|---|
| high | helpers choose DM-vs-guild from `guildOwnerId` instead of `guildId`, producing contradictory message/context pairs (§5) → one shared fixture |
| high | tests assert production-unreachable null branches and optional-dependency paths (§3.7) → require dependencies, fakes via fixtures |
| medium | the real gateway intake path (`DiscordClient.OnMessageReceived`) is untested — suites invoke the handler directly → expose a narrow dispatcher seam; test bot/webhook messages, prefixes, custom identifiers, DMs |
| medium | the watchdog's `llm-budget-exhausted`/`llm-consecutive-failures` alerts are never exercised (rigs construct the service without an `ILlmGate`) → inject a fake gate; test rising edge, re-alert, recovery |
| medium | the real `HttpContentDownloader` is never tested (consumers replace it with fakes) — caps, non-success handling, cancellation untested → allow internal `HttpClient` injection |
| medium | four fixtures register one singleton `DbContext` across scopes (§5) → shared fixture, transient contexts |
| medium | audit assertions match rendered log-message strings instead of structured fields; cooldown tests inspect mocked callback arguments instead of observable throttling → shared `RecordingLogger<T>`; use the real `CooldownService` |
| medium | `TestConfigurationValidator.cs:100-117` mutates process-global environment state under parallelization and tests the BCL `ConfigurationBuilder`, not the validator → remove or isolate |
| low | avoidable `.Result`/`.Wait()`/blocking disposal in tests (`TestReactionHighscores.cs:170,679,711,743`; `TestBackups.cs:494`; `TestReminders.cs:654`); non-atomic static fake post IDs under parallelization (`TestReactionHighscores.cs:41,56` → `Interlocked.Increment`); `TestAgentTier.cs:57-59` `ContinueWith` swallows command faults → await directly |
| low | duplicate tests: `TestHelp.cs:131,142,153` (three tests, one subsumes the others); `TestCustomResponses.cs:439-446` (matrix retested at two levels) → parameterize/keep one level |

## 9. Suggested order of attack

1. §2 permission-escalation guard and the root-provider transient leak (exploitable/accumulating today).
2. §3.1-3.3 systemic pass: cancellation tokens, async EF, shutdown stories — touches every layer.
3. §6 library replacements — the biggest pure code-deletion wins (Options pattern, `MemoryCache`, EF async/delete APIs).
4. §7 docs reconciliation — four independent reviewers tripped over the same phantom features.

## Accepted findings

Decision record (not outstanding work) — rows removed from the catalogs above after explicit acceptance on 2026-12-25:

| Severity | Location | Finding | Acceptance rationale |
|---|---|---|---|
| medium | `Jenkinsfile.security-fix:28-32,151-169` | autofix job requests a classic repo-scoped PAT, far broader than the single-repo contents/PR access it needs | Accepted: the credential lives in the Jenkins credential store, the job is operator-triggered, and the token owner's repo access is the blast radius; switching to a fine-grained PAT remains a cheap future hardening, not a tracked finding. |
| medium | `Jenkinsfile:60-61`; `Jenkinsfile.security:63-65`; `Jenkinsfile.security-fix:106-114`; `sandbox/agent/Dockerfile:53-58` | CI and the agent image execute downloaded tools without checksum verification (Trivy installer via `curl \| sh` from moving `main`) | Accepted: exploiting this requires compromising the vendor/GitHub or breaking TLS; the weekly scan already re-installs and re-runs the tools, so a compromised artifact would also have to survive that. Pinning remains a cheap future hardening. |
