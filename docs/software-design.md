# Software Design

The design of HambotV2, as implemented. Sections marked **(planned)** describe roadmap work not yet built; everything else is as-built. Requirements are numbered in [`software-requirements.md`](software-requirements.md) (FR/NFR).

## 1. System Overview

Discord chat bot on .NET 10 (generic host): **Discord.Net 3.20.2** gateway, **PostgreSQL** via **EF Core 10 / Npgsql**, custom command pipeline with per-guild tiered permissions.

```
                    ┌─────────────┐  gateway   ┌──────────────────────────────────────┐
   Discord users ◄──►│   Discord   │◄──────────►│  HambotV2 — .NET 10 generic host     │◄── MCP tools (opt-in, bearer key, §3.11)
                    │    cloud    │            │  DiscordClient + hosted loops +      │    operator agent
                    └─────────────┘            │  command pipeline (§2, §3)           │
                                               └──────────┬───────────────┬─────────────┘
                                                          │ EF Core/Npgsql   │ pg_dump / pg_restore
                                                          ▼                  ▼
                                                  ┌───────────────┐  ┌───────────────────┐
                                                  │ PostgreSQL 17 │  │ backup sidecar    │──► offsite via rclone (optional)
                                                  │ (db-data vol) │  │ (backups vol +    │    writes .backup-status (§5.2)
                                                  └───────────────┘  │  .backup-status)  │
                                                                     └───────────────────┘
   Jenkins: Build + Test on every push; Deploy on v* tags only (§5.1); weekly security scan (§5.3)
```

| Project | Purpose |
|---|---|
| `HambotV2/` | The bot: hosted services, command pipeline, EF Core model and migrations. |
| `BotTests/` | MSTest + Moq unit tests (`InternalsVisibleTo`); run without a database or token. |

Key dependencies: Discord.Net, EF Core/Npgsql, Microsoft.Extensions.Hosting, Serilog (console + file sinks), ModelContextProtocol.AspNetCore (MCP), MSTest + Moq (tests).

External surfaces: the Discord gateway (inbound messages) and REST (outbound), PostgreSQL, the notification channel, and two opt-in inbound HTTP endpoints — the MCP operator-agent API (§3.11) and the Torque telemetry receiver (§3.24, **(planned)**).

## 2. Runtime Architecture

```
┌────────────────┐  message   ┌─────────────────────┐
│ Discord gateway│ ──────────►│ DiscordClient       │ BackgroundService, logs in with
│ (Discord.Net)  │            │ Connections/        │ Secrets:BotToken, subscribes MessageReceived
└────────────────┘            └──────────┬──────────┘
                                         │ messages starting with the guild's command identifier
                                         ▼
                              ┌─────────────────────┐      ┌───────────────────┐
                              │ CommandHandler      │─────►│ PermissionsService│ (verdict + effective tier)
                              │ transient, per msg  │      └───────────────────┘
                              └──────────┬──────────┘
                                         │ resolve + execute
                              ┌──────────▼──────────┐      ┌───────────────────┐
                              │ CommandService      │      │ DatabaseContext   │ EF Core/Npgsql, transient,
                              │ singleton registry  │      │ (→IDatabaseContext)│ disposed after every message
                              └─────────────────────┘      └───────────────────┘

Hosted services (all in the same process):
  DiscordClient · ScheduledMessageDeliveryService<ScheduledReminderMessage> (§3.8)
  · QuoteOfTheDayPublicationService (§3.17) · WatchdogService (§3.13) · McpServerService (§3.11, opt-in)
  · PresenceUpdateService (§3.12, LLM loop; inactive without `Llm:ApiKey`) · ContextPipelineHost (§3.20, **(planned)**)
  · ChatParticipationService (§3.21; LLM chat replies; inactive without `Llm:ApiKey`)
  · AssistService (§3.26; personal assist DM assistant; inactive without `Llm:ApiKey`)
  · FuelUsageIngestionService (§3.24, **(planned)**; Torque upload receive path; inactive without
    `FuelUsageMonitor:Enabled` + a token)
```

### 2.1 Composition root — `HambotV2/Program.cs`

Registers `appsecrets.json` then environment variables (env wins), replaces logging with Serilog (`ReadFrom.Configuration`), wires DI, validates required keys and applies migrations before starting the gateway (§4, §5). DI lifetimes:

| Lifetime | Registrations |
|---|---|
| Singleton | Shared `DiscordSocketClient` (intents below; container-disposed; also used by the reminder DM sender and the quote-of-the-day sender); `CommandService`; `GuildSettingsService` (per-guild identifier/tier cache); `IVirtualCommandRunner` + `SlashCommandService` (§3.15); `QuoteSearchBacklog` + `ButtonPaginationService` (§3.19); `ICooldownService` + `TimeProvider.System`; `IScheduledDeliverySignal` + reminder source/sender (§3.8); quote-of-the-day sender (§3.17); `IPresenceService` + gateway seam + `IHttpContentDownloader` (§3.10, §3.6); maintenance/backup/notification/health/gateway-status set (§3.13, §5.2); MCP client/tools/status set (§3.11); LLM foundation set (§3.12): `LlmSettings`, `ILlmClient` (only when `Llm:ApiKey` is set), `ILlmModelResolver`, `ILlmUsageTracker`, `ILlmGate`, `LlmPromptBuilder`, `IChatContextCollector`, `LlmRuntimeOptions` (runtime job intervals), `ILlmUpdateService` (the same singleton instance as the hosted `PresenceUpdateService`). `IPresenceService` is resolved eagerly in `Main` so its Ready subscription exists before the gateway starts. LLM participation state (§3.21) — activity counters, per-guild bounds, run locks — lives inside the hosted `ChatParticipationService`, behind the `IChatParticipationGateway` seam. Link reposts (§3.23): `LinkFixSettings`, `ILinkMappingStore` + `LinkMappingStore` (mapping snapshot), `ILinkPreviewProbe` + `LinkVideoProbe` (the Reddit video gate's checks and their cache), `EmbedLinkRepostService` (attached by `DiscordClient`, not hosted — no loop of its own). Torque upload ingestion (§3.24, **(planned)**): `FuelUsageMonitorSettings`, `FuelUsageIngestionStatus` + `IFuelUsageIngestionStatus` (counters and endpoint state, the `IMcpEndpointStatus` role). Reaction highscores (§3.25): `ReactionHighscoresSettings`, `IReactionHighscoreGateway` + `DiscordReactionHighscoreGateway` (the narrow seam over the shared client), `ReactionHighscoreService` (attached by `DiscordClient`, not hosted — board updates are event-driven). Personal assist (§3.26): `AssistSettings`, `IAssistGateway` + `DiscordAssistGateway` (the narrow seam over the shared client), `AssistService` (hosted + attached by `DiscordClient`; per-user run locks in a `ConcurrentDictionary`). |
| Transient | `ICommandHandler` → `CommandHandler` (per message, disposed after use), `IPermissionsService`, `DatabaseContext` (also mapped onto `IDatabaseContext`). |
| Hosted | The services listed above plus `ContextPipelineHost` (§3.20, **(planned)**), `ChatParticipationService` (§3.21), `AssistService` (§3.26) and `FuelUsageIngestionService` (§3.24, **(planned)**). |

## 3. Component Design

### 3.1 Discord connection — gateway message intake

`Connections/DiscordClient.cs` — logs in and forwards messages to a freshly resolved `ICommandHandler` when they start with the guild's effective identifier (per-guild override via `IGuildSettingsService`; global default in DMs). Ignores bot/webhook messages, including its own. Also attaches the shared client's surface handlers: the pagination button handler (§3.19), the link-repost listener (§3.23), and the reaction-highscore intake (§3.25) unconditionally, and the slash interaction handlers when `SlashCommands:Enabled` (§3.15).

- Intents: `Guilds | GuildMessages | DirectMessages | MessageContent | GuildMessageReactions` — only what the bot uses; never `AllUnprivileged` (it warns about unused intents). `GuildMessageReactions` feeds the §3.25 intake; it is unprivileged (no developer-portal toggle, C-3 unaffected), and `DirectMessageReactions` stays off because DM reactions are never read.
- Gateway logs bridge to the host logger via `BotConfiguration:LogFormat`; connect/disconnect logged; keep-alive logs state every 5 min; clean logout on shutdown.

Tests: identifier-prefix routing and ignore rules via the pipeline suites (`TestCommandHandler.cs`, `TestCommandInfrastructure.cs`); the hosted service itself is thin Discord.Net glue.

### 3.2 Command pipeline — from message to command execution

Runs once per message, in `Commands/`:

```
message with identifier prefix
   │
   ▼
 1. DM scope?      → invoker acts at owner tier (4); commands keep their default tiers; no guild state read/written
 2. BotBan active? → drop silently, no reply at all (outcome Banned; exemptions: guild owner, bot owner, operator agent)
 3. Resolve: built-in registry → guild custom responses (§3.7) → "unavailable" reply (+ "did you mean?" §3.18)
          bare identifier → ignored silently (Ignored); maintenance mode declines everything but the restore confirmation (§5.2)
 4. Permission: effective tier ≥ required tier → else "not permitted" (DeniedPermission)
 5. Cooldown: per (guild, user, command) → else "too quickly, wait N s" (Throttled); denials are not throttled
 6. Execute with a CommandContext
   │  any exception → generic in-channel error (never exception details) + log + notification channel (§3.13)
   ▼
one structured audit event per message (finally-covered): CommandName, Outcome, GuildId, ChannelId, UserId, DurationMs — no content
```

Outcomes: `Executed`, `DeniedPermission`, `UnknownCommand`, `Ignored`, `Throttled`, `Banned`, `Failed`.

Contracts and helpers:

- **`ICommand`** — `Name` (lowercase), `Description`, `Usage`, `DefaultPermissionTier`, `Category`, `ExecuteCommand(IMessage, ICommandContext)`. Help text lives on the implementation so it cannot drift.
- **`CommandContext`** — per-message `IDatabaseContext`, `GuildId` (null in DMs), effective `CommandIdentifier`, `TierOverrides` (guild owner, configured bot owner, operator agent for virtual invocations), `GetUserEffectiveTier`, `IGuildSettingsService`.
- **`CommandService`** — singleton `Dictionary<string, ICommand>` registry, lazily filled by `RegisterAllCommands`. `RegisterCommand` is the contract chokepoint (rejects non-lowercase names, missing help, invalid tier/category — enforced by the registration-contract test). `TryGetCommand`: identifier as exact prefix, name = first non-whitespace run after it, lowercased (`! quote` resolves to nothing).
- **Registration** — `RegisterAllCommands` delegates to `RegisterSystemCommands`, `RegisterQuoteCommands`, `RegisterResponseCommands`, `RegisterReminderCommands`; the chain receives the shared `IScheduledDeliverySignal` (reminder commands wake the delivery loop, §3.8) and the shared `IHttpContentDownloader` (avatar/banner/importquotes, §3.10).
- **`CommandArguments.cs`** — shared typed parser: whitespace-split tokens (no quoting; one token = one argument), `Count`/`Get`/`GetJoined`/`GetRaw` (verbatim remainder)/`TryGetString`/`TryGetInt`/`TryGetDiscordUserId` (raw id or `<@id>`). New commands must use it.
- **`GuildSettingsService.cs`** — singleton; resolves and caches each guild's effective identifier and operator-agent tier; setters upsert the row *and* refresh the cache; never holds a `DbContext`.
- **`CooldownService.cs`** — in-memory `ConcurrentDictionary` of timestamps per (guild, user, command), injected `TimeProvider`. Window: guild per-tier `GuildSetting` override, else `BotConfiguration:CooldownSecondsByTier` (default 3 s; `0`/negative disables). Tier 4 is never bound by a guild override; DMs use sentinel guild 0. Runs after the permission check, before execution.

One failure never stops later messages; the per-message `DatabaseContext` is disposed on all paths.

Tests: `TestCommandHandler.cs` (step order, outcomes, audit, failure paths, DM scope), `TestCommandInfrastructure.cs` (registry contract), `TestCommandArguments.cs`, `TestCooldowns.cs`, `TestGuildSettings.cs`.

### 3.3 Permissions — tiered access

`Commands/PermissionsService.cs`:

```
4  bot owner     Permissions:BotOwnerDiscordId — configuration-only, never assignable via commands
3  guild owner   automatic in its guild
2  admin         ┐ assignable only by a strictly higher-tier invoker,
1  moderator     ┘ and only to users/commands strictly below the invoker (escalation guard)
0  everyone      default when no row exists
```

A command runs iff the user's **effective tier** ≥ its **required tier** (`CommandMetaData` override, else the command's `DefaultPermissionTier`). Effective tier = stored tier (0 if absent), raised to 3 for the guild owner; in DMs it is 4 without a database read. All lookups are keyed by guild id; the management commands act on the invoking guild only.

Tests: `TestPermissions.cs` (scale, effective tiers, verdicts), `TestPermissionCommands.cs` (`!userpermission`/`!commandpermission` + guards).

### 3.4 Persistence — EF Core model and migrations

`Connections/DatabaseContext.cs` (exposed as `IDatabaseContext` so tests run on the InMemory provider):

```
GuildSetting 1 ──< User            key (GuildId, DiscordId)            PermissionTier
             1 ──< CommandMetaData key (GuildId, CommandName)         PermissionTier
             1 ──< Quote           key (GuildId, Number)              Text 1–2000, AddedByDiscordId, CreatedAt (§3.6)
             1 ──< CustomResponse  key (GuildId, Name)                Content 1–1000, modifier, timestamps (§3.7)
             1 ──< BotBan          key (GuildId, DiscordId)           BannedBy, CreatedAt, ExpiresAtUtc null = permanent (§3.16)
             1 ──< GuildLlmChannel key (GuildId, ChannelId)           per-guild LLM chat-context channel allowlist (§3.12, FR-164)
             1 ──< GuildLlmKeyword key (GuildId, Keyword)             per-guild participation keywords (§3.21, FR-174)
Reminder     key (OwnerDiscordId, Number) — user-scoped, not guild-scoped: Message 1–500, DueAtUtc, nullable GuildId/RecurrenceInterval/FailedAtUtc (§3.8, §3.14)
BotSetting   key Key — global key-value scalars: notification channel id (§3.13), global persona override and the model overrides (global + per surface, §3.12)
LinkFixMapping key OriginHost — override mirror host, one row per repointed origin (§3.23, FR-198)
             1 ──< TrackedReactionEmoji    key (GuildId, EmojiKey)         per-guild tracked-emoji set (§3.25, FR-217)
             1 ──< ExcludedReactionMessage key (GuildId, MessageId)        suppressed highscore messages (§3.25, FR-220)
ReactionScore key (GuildId, MessageId, EmojiKey, ReactorId) — one row per reaction: ChannelId, AuthorId (§3.25, FR-218/226)
ReactionHighscore key (GuildId, EmojiKey, MessageId) — PeakScore + nullable AnnouncementPostId: the per-message peak every board and announcement displays; the post id is set once the message has held the lead, so new peaks edit that one post instead of reposting (§3.25, FR-218/221/226)
AssistAllowedUser key DiscordId — owner-granted assist access ( §3.26, FR-231)
AssistUserSetting key DiscordId — Enabled, Persona, ReadOnly, DailyDigestEnabled, DailyDigestHourUtc (§3.26, FR-231/236/238/240)
AssistMessage key Id, index (DiscordId, TimestampUtc) — the DM conversation record: Role, Content, DiscordMessageId (§3.26, FR-233)
AssistMemory key (DiscordId, Key) — LLM-derived remembered facts: Value, UpdatedAtUtc (§3.26, FR-235)
AssistWatchTask key Id, index DiscordId — proactive tasks: Description, Kind, WatchUrl, LastContentHash, CheckIntervalMinutes, CompletedAtUtc (§3.26, FR-237)
AssistConnector key Name — external MCP servers: Url, TokenSecretKey, DisabledTools (per-tool owner disables) (§3.26, FR-243)
GuildSetting columns: CommandIdentifier override, per-tier cooldown overrides, OperatorAgentTier (§3.11), quote-of-the-day config (§3.17), nullable Persona (§3.12, FR-156), LlmIncludeChat opt-in (§3.12, FR-154), LlmReplyEnabled + LlmReplyDailyCap participation opt-in/cap (§3.21, FR-170/179), LinkFixEnabled opt-in (§3.23, FR-192), nullable ReactionHighscoreChannelId / ReactionHighscoreBoardChannelId / ReactionHighscoreBoardMessageId (§3.25, FR-226)
```

Migrations (`HambotV2/Migrations/`) apply automatically on startup (`Database.Migrate()` before the gateway); an unreachable database is a critical log line + non-zero exit. Regenerate with `dotnet ef migrations add <Name>` from `HambotV2/` (`DesignTimeDatabaseContextFactory` avoids running startup). Pre-`PerGuildScoping` rows keep sentinel `GuildId = 0` (matches no real guild; re-grant per guild).

`GuildSetting` rows have one upsert path: `Connections/GuildSettingStore.GetOrAddAsync` (`FindAsync` on the key, so an already-tracked unsaved row is seen; the caller saves). `BotSetting` rows likewise go through `Llm/BotSettingOverride` (§3.12), and `LinkFixMapping` rows only through `ILinkMappingStore` (§3.23).

Tests: no dedicated suite — every feature suite runs against this model through `IDatabaseContext` over InMemory.

### 3.5 System commands — the general-purpose set

All in `Commands/SystemCommands/`, registered by `RegisterSystemCommands`; `PermissionPersistence` holds the shared upsert logic of the two permission commands.

| Command | Tier | Behavior |
|---|---|---|
| `hello` | 0 | "Hello World". |
| `help [name \| page]` | 0 | Grouped, paginated list for the invoker (§3.19); detailed help for a runnable command; unknown/higher-tier names get the generic "unavailable" reply so they are never revealed. |
| `commandpermission <name> [tier]` | 2 | Show/set a command's required tier; escalation-guarded; guild-only. |
| `userpermission <user> [tier]` | 2 | Show/set a user's tier (id or mention); escalation-guarded; guild-only. |
| `banuser <user> [duration]` / `unbanuser <user>` / `banlist` | 1 | Per-guild bot bans (§3.16); guild-only. |
| `settings [commandidentifier <v>\|reset \| cooldown <tier> <s>\|reset]` | 2 | Identifier and per-tier cooldown overrides (cooldown guard: tiers strictly below your own, bot owner unrestricted); guild-only. LLM settings are the dedicated top-level commands in §3.12 and §3.21 (FR-168). |
| `agenttier [<tier 0-4>\|clear]` | 3 | Operator-agent tier for the guild (§3.11); guild-only. |
| `version` | 0 | Version string (§3.9); DM-usable. |
| `health` | 4 | Health report (§3.13); DM-usable. |
| `notifychannel [<channel>\|clear]` | 4 | Notification channel (§3.13); DM-usable. |
| `presence [<type> <text...>\|clear]` / `bio [<text...>\|clear]` | 4 | Activity / bio via `IPresenceService` (§3.10); DM-usable; not persisted. |
| `avatar [<image-url>\|reset]` / `banner [<image-url>\|clear]` | 4 | Profile images (§3.10); DM-usable. |

Tests: each row is covered by the feature suite that describes it (§6).

### 3.6 Quotes — per-guild quote storage and recall

`Quote` entity, scoped by key. **Numbering**: 0-based sequential (`MAX(Number)+1`); removal never renumbers; removing the top quote lets the next add reuse that number. **Random fetch**: one count query + offset skip (provider-agnostic). Replies over Discord's 2000-char limit are trimmed with a trailing ellipsis (`QuoteCommand.SendFittedAsync`); stored text is never modified.

Commands (`Commands/QuoteCommands/`, all decline in DMs):

| Command | Tier | Behavior |
|---|---|---|
| `quote` | 0 | Random, number-prefixed; empty guild gets a friendly message. |
| `quote <number>` | 0 | Exact fetch; unknown number is an in-channel error. |
| `quote <text...>` | 0 | Any non-numeric input (incl. out-of-`long` values) is added; > 2000 chars rejected. |
| `searchquotes <text...>` | 0 | Case-insensitive substring matches, ranked most-relevant-first, paginated 10/page with invoker-owned prev/next buttons (§3.19); word-level fuzzy matches (edit distance ≤ 2 to the whole term) ranked behind substring hits, ties by quote number (§3.18, FR-150). |
| `removequote <number>` | 1 | Remove. |
| `importquotes` | 4 | Migration from the old bot's `quoteSettings.json` (file attached); see below. |
| `quoteoftheday ...` | 2 | Quote-of-the-day config (§3.17). |

**`!importquotes`** — all-or-nothing import of `{"quotes": [{"quote": "...", "date": "..."}]}` via `IHttpContentDownloader` (the single shared-`HttpClient` URL-content seam, capped at 16 MB for text, faked in tests — §3.10): every entry non-empty and ≤ 2000 chars or the first invalid entry aborts with nothing stored; entries append in file order continuing the numbering; `CreatedAt` takes the legacy `date` when present. Re-running appends again.

Tests: `TestQuotes.cs` (numbering, add/recall, search + fuzzy + pagination, import, per-guild isolation, DM declines).

### 3.7 Custom command responses — user-defined text commands, per guild

`CustomResponse` entity, looked up by the full `(GuildId, Name)` key.

- **Names**: one lowercase token matching `^[a-z0-9_-]{1,32}$` (`CustomResponseNames`).
- **Precedence**: built-ins always win — custom responses are consulted only after the built-in lookup fails; `addresponse` rejects built-in names.
- **Dispatch**: an unknown token in a guild goes through the same permission (tier from `CommandMetaData`, default 0) and cooldown checks as a built-in; audited as `Executed`. In DMs the "unavailable" reply stands.
- **Content is text-only**: invocations with attachments are rejected; links are stored and sent verbatim (Discord renders previews).

Commands (`Commands/ResponseCommands/`, guild-only): `addresponse <name> <content...>` (create-or-update, tier 1), `removeresponse <name>` (tier 1), `listresponses` (tier 0).

Tests: `TestCustomResponses.cs`.

### 3.8 Reminders — user-scoped timed reminders

`Reminder` entity keyed `(OwnerDiscordId, Number)` — usable in guilds and DMs, always filtered by owner; per-user sequential numbering like quotes.

**Duration grammar** (`ReminderDurationParser`, pure): leading number+unit tokens (`s`/`m`/`h`/`d`/`w`, abbreviations and long forms, compact or spaced, multiple tokens summed) → positive total, no min/max; the message is the remainder, ≤ 500 chars. E.g. `remindme 1h30m check the oven`.

Commands (`Commands/ReminderCommands/`, all tier 0, DM-usable): `remindme <duration> <message...>` (persists + confirms; 10 pending cap; notifies the delivery signal), `reminders` (soonest first, ≤ 10), `cancelreminder <number>`. The `every` form is §3.14.

**Delivery** — a generic engine in `Scheduling/`, one message kind at a time (reminders today):

```
   IScheduledDeliverySignal (wake-up, singleton; commands notify after save/delete)
        │
        ▼
 ┌────────────────────────────────────────────┐
 │ ScheduledMessageDeliveryService<T>         │  hosted loop on the injected TimeProvider
 │  snapshot signal → query earliest due      │
 │  sleep until min(earliest due, now + 10 s) │  (bounded fallback poll for drift)
 │  due rows → sender, each isolated:         │
 │  3 retries / 2 s backoff, then mark failed │
 └───────────────────┬────────────────────────┘
        one-shot: delete row   │   recurring: re-schedule from actual delivery time (§3.14)
        retry-exhausted: FailedAtUtc set, row kept for audit; a cancelled reminder is never resurrected
        ReminderDmSender: DMs the owner on the shared gateway client (cache first, REST fallback)
        Restart recovery by construction: the pending set is database state, so overdue reminders deliver on the first pass
```

`ReminderMessageSource` implements `IScheduledMessageSource` over fresh-scoped `IDatabaseContext`s. Outcomes are recorded per row against current state.

Tests: `TestReminders.cs` (parsing, persistence/caps, DM usage, the engine over fakes).

**Fixed-interval jobs** — every other periodic hosted loop (the watchdog §3.13, the quote-of-the-day §3.17; the LLM presence/bio loops run inside their own service, §3.12, not on this host) runs on one shared `Scheduling/PeriodicJobHost`: a job supplies a name, an interval supplier (re-read every tick), and the run callback; the first tick runs immediately; sleeps go through the injected `TimeProvider` and are capped by a bounded fallback poll (10 s) so clock drift can never stall the loop; a failing tick is logged and re-armed for the next interval (never a hot spin, never a crash); with maintenance mode opted in, the run pauses and re-checks at the fallback poll, and a resume hook fires once when maintenance ends. `DiscordClient`'s 5-minute keep-alive log loop is gateway logging, not a scheduled job, and stays its own loop. Tests: `TestPeriodicJobHost.cs` (cadence, fallback poll, interval re-read, failure re-arm, pause/resume, cancellation) plus the watchdog/quote-of-the-day suites driving their services' hosts over `FakeTimeProvider`.

### 3.9 Version reporting — embedded build version and `!version`

Semver of the latest `v`-prefixed tag reachable from the built commit + 7-char hash, as build metadata: `v1.2.3` @ `1639324…` → `1.2.3+1639324`; untagged → `0.0.0+<hash>`; no git → `0.0.0+unknown`. The MSBuild target `ComputeBotVersion` in `HambotV2.csproj` embeds the raw pieces as `AssemblyMetadata` (also settable via `-p:` for git-less builds); the pure `BotVersion.Format` composes the string (unit-tested). `Program.Main` logs `Bot version: <version>` right after the host is built — the line deploy verification matches (§5.1). `!version` (tier 0, DM-usable, slash-eligible as `/version` per §3.15) replies with it. Docker: `ARG BOT_VERSION_TAG`/`BOT_VERSION_COMMIT`, mapped by compose and passed by `scripts/deploy.sh`, which verifies the log line.

Tests: `TestVersion.cs`.

### 3.10 Discord presence & profile identity — one path for every identity change

```
startup config · !presence/!bio/!avatar/!banner · MCP set_presence/set_bio (§3.11) · the LLM job (§3.12)
        │
        ▼
 IPresenceService  — single-flight SemaphoreSlim (last request wins); requests before gateway Ready
 │   deferred to the Ready event; failures logged, never thrown; bio/avatar/banner become "managed"
 │   only once configured, so a restart never wipes a hand-set value
 ▼
 IPresenceGateway (mockable seam) → DiscordPresenceGateway → shared DiscordSocketClient
     per-guild route (ModifyCurrentUserAsync) for bio/avatar/banner; global route for avatar; no global banner route for bots
```

- URL content fetches: one `Commands/HttpContentDownloader.cs` (`IHttpContentDownloader`) over a single shared static `HttpClient`, returning bytes/text capped at a caller-supplied limit (10 MB for images, 16 MB for the quote-import text); content validation is the caller's post-step (`ProfileImages` for images, none for quote import §3.6). Registered once in DI and injected through the command registration chain; faked in tests.
- Startup config: optional `BotConfiguration:Presence` (`Type` playing/watching/listening/competing, `Text` ≤ 128) and `BotConfiguration:Bio` (≤ 190, line breaks ok), parsed purely in `PresenceStartupConfiguration.TryParse`; invalid values fail fast naming the key.
- Commands (all tier 4, DM-usable, not persisted — a restart reapplies the startup config): `!presence` show/set/clear; `!bio` (raw text, applied in every member guild); `!avatar`/`!banner` (shared `ProfileImageCommandBase`) — image from exactly one attachment or one URL, downloaded via `IHttpContentDownloader` — the one downloader over one shared `HttpClient`, capped at the 10 MB image limit — then validated by `ProfileImages` (PNG/JPEG/GIF signature sniffing, ≤ 10 MB) before anything is applied; `reset`/`clear` remove; no-arg replies with the current URL.

Tests: `TestPresence.cs`, `TestProfileImages.cs`.

### 3.11 MCP server — operator-agent integration

```
MCP client ──HTTP──► McpBearerAuthentication (401 without "Authorization: Bearer <Mcp:ApiKey>")
                        │
                        ▼
              Kestrel {Mcp:ListenUri}/mcp  (in-process, opt-in: Mcp:Enabled + Mcp:ApiKey; default http://0.0.0.0:2525)
                        │
              ┌─────────┴────────────────────────────────────────────┐
              ▼                                                    ▼
        IMcpTools (thin wrappers over IMcpDiscordClient   run_command ──► IVirtualCommandRunner
        seam + scoped IDatabaseContext per call):          │            ──► full pipeline (identifier,
        bot_status · list_guilds · list_channels(guildId)  │            dispatch, permission, cooldown,
        list_commands · get_recent_messages(ch, ≤50)      │            audit); captured reply returned,
        send_message(ch, ≤2000) · set_presence · set_bio   │            never posted to a channel
        search_users · get_user_profile ·                  ▼
        get_user_quotes · get_user_messages        VirtualCommandMessage: guild's first cached
                                                   text channel, bot itself as author,
                                                   OperatorAgentTier grant (§ !agenttier)
```

- Every command is exposed to the agent for free through `run_command`; the agent acts at the guild's **operator-agent tier** (`GuildSetting.OperatorAgentTier`, default lowest; set via `!agenttier`, owner tier, guild-only; the agent can never raise its own ceiling).
- Member lookup tools (FR-139–FR-143): `search_users(guildId, query, ≤25)` — REST member search over username/display name/nickname, ranked locally by the shared fuzzy matcher (§3.18) so the closest match leads (FR-151); left members are deliberately not findable. `get_user_profile` — identity via one `IMcpDiscordClient` member read (cache-then-REST; no `GuildMembers` intent needed), stored tier (`Users.Find`, default 0), active ban (`BotBans.FindActiveAsync`, expired lifts itself), quote count + most recent quote, last-modified custom-response names (≤ 10 + "+N more"). `get_user_quotes` — number-descending (numbering = age order), `#<n>:`-prefixed, ≤ 50 + "+N more". `get_user_messages` — walks the guild's text channels, one page each, filters by author, merges newest-first, ≤ 50; a failed channel is skipped, an unknown guild is a clean error. Reminders are out by design (private state, FR-61).
- Reads are gated only by the bearer key — the operator-agent tier gates *actions*, not reads of what the bot already holds; nothing is written, executed through the pipeline, or posted.
- During maintenance mode each tool declines with the pipeline's maintenance notice (§5.2). Each call logs one structured event (tool, outcome, no content); failures become error results and never crash the endpoint or the bot.

Tests: `TestMcp.cs`, `TestAgentTier.cs` — lookups run over EF InMemory through the real `IDatabaseContext` behind a fake `IMcpDiscordClient`.

### 3.12 LLM integration — foundation toolkit + presence & bio updates

The presence/bio feature is not a one-off generator: it ships a small **LLM foundation** in `Llm/` (registered as singletons, §2.1) that later stages — memory & personality (§3.20, planned); conversation participation (§3.21) already hooks in — hook into instead of growing their own client, prompt assembly, or guardrails. What starts the memory stage and what feeds its prompts is not hardcoded: registered triggers and collectors (§3.20).

```
┌─────────────────────────── LLM foundation (`Llm/`) ───────────────────────────┐
│  every LLM feature ──► LlmGate ──► ILlmClient ──► MistralLmClient             │
│   (presence/bio now;    │  kill switch (!llmswitch, FR-104) + daily budget   │
│    chat & memory        │  Llm:DailyRequestBudget (FR-103), checked before   │
│    jobs planned)        │  every call; usage recorded per feature name       │
│                         └─► ILlmUsageTracker (per-feature per-UTC-day,       │
│                             FR-102) → !llmstatus, !health, watchdog (§3.13)   │
│  prompt assembly: LlmPromptBuilder — effective persona (chain below, FR-155/156) + bot │
│    name/version (§3.9) + current UTC date/time + optional context blocks;    │
│    the previous presence/bio is never prompt input (FR-169 — feeding it      │
│    makes the model reproduce it, so the surface would never change).         │
│    Trust rules (FR-154) are enforced here, not in features.                  │
│  context input: ChatContextCollector — bounded recent chat of the invoking │
│    guild when opted in, never DMs, never other guilds (§3.20)              │
│  output check: LlmOutputValidator — per-surface limits (presence ≤ 128      │
│    single line · bio ≤ 190 · channel message ≤ 2000, §3.21                │
└──────────────────────────────────────────────────────────────────────────────┘
   consumer: PresenceUpdateService → validated output → IPresenceService (§3.10)
   planned consumers are started by registered triggers (§3.20) and apply their own sinks
   (channel send, memory tables) — never run_command (§3.11)
```

| Piece | What it is | How planned stages hook in |
|---|---|---|
| `Llm/ILlmClient.cs` + `Llm/MistralLmClient.cs` | The only seam to the model: `ChatAsync(IReadOnlyList<LlmMessage>, model, …)` → content + token usage, plus `ListModelsAsync()` → the provider's model ids (`!model list`, FR-162); Mistral chat completions via `Llm:ApiKey`; the model is resolved per call by the gate through `ILlmModelResolver` (per-surface override → per-surface `Llm:…:Model` → global override → `Llm:Model` → default, FR-161); no key → inactive, every feature no-ops (FR-92); interface keeps everything unit-testable without network (FR-95). | Send system + history as `LlmMessage`s through the same call; the presence/bio feature sends a single user prompt. |
| `LlmGate` | Mandatory entry point — features never call `ILlmClient` directly; the gate checks kill switch + UTC-day budget first, then resolves the calling surface's effective model (`ILlmModelResolver`, per call) and calls and accounts under the surface's feature name (`presence`, `bio`, `chat` (§3.21); planned: `memory`) (FR-103/FR-104). | Call `ChatAsync(LlmSurface.X, messages)` and inherit kill switch, budget, per-surface model resolution, accounting, and the watchdog alerts (§3.13) by construction. |
| `Llm/ILlmUsageTracker.cs` | In-memory per-feature per-UTC-day counters (requests, tokens in/out), UTC rollover via `TimeProvider` (FR-102); restart restores the configured state. | Read your feature's counters in `!llmstatus`/`!health`; nothing to build. |
| `LlmPromptBuilder` | Composable prompt assembly: the effective persona (resolution chain below) + bot name/version + UTC now + optional context blocks — the previous presence/bio text is never prompt input (FR-169). Trust rules live here (FR-154): untrusted content is embedded as data-only — never stored, logged, or executed, never triggers commands, tools, database writes, or persona/config changes; output constrained to the requested shape (no quoting, no user or channel names); secrets (NFR-3) are never prompt input. The untrusted chat block is labeled newest-first with a recency instruction ("more recent messages are more relevant"). | Add context blocks (memories, history); the trust rules apply unchanged. |
| `ChatContextCollector` | Shared bounded chat reader: newest messages from the given guilds' readable channels — the invoking guild for a guild-scoped `!llmupdate`, every opted-in guild for an automatic run — `Llm:ChatContext:MaxMessages` (default 20) / `Llm:ChatContext:MaxCharacters` (default 4000); never DMs, never unlisted guilds (FR-154). Unreadable channels are skipped, never fail the run. A per-guild allowlist (`GuildLlmChannels` rows, managed via `!llmchannels`, FR-165) narrows the read to the listed channels only; an empty list keeps all readable channels (FR-164/FR-166). Messages are merged newest-first; both caps (`MaxMessages`/`MaxCharacters`) consume newest-first, so the oldest messages are dropped first (whole lines, never mid-line — `ChatContextFormatter`). The prompt's chat block states the newest-first ordering and instructs the model to weight more recent messages as more relevant; messages older than `Llm:ChatContext:MaxAgeHours` (default 24 h, evaluated against UTC now) are dropped entirely before the caps — a channel whose newest message is that old contributes nothing. | Registered as an `IContextCollector` (§3.20); chat is read only from guilds that opted in via `!llmcontext on` (persisted in `GuildSetting.LlmIncludeChat`, default false); DM-triggered runs read no chat. §3.21 reads a small per-channel window through the same `ChatContextFormatter`. |
| `LlmOutputValidator` | Per-surface output rules: presence = non-empty, single line, ≤ 128 chars (FR-93); bio = non-empty, ≤ 190 chars, line breaks allowed (FR-114). | Register additional surfaces (channel message ≤ 2000). |

- Hosted feature — `Llm/PresenceUpdateService.cs`: opt-in hosted service running one loop per enabled job — presence (`Llm:PresenceUpdates:Enabled`, `Llm:PresenceUpdates:IntervalMinutes` default 60) and bio (`Llm:BioUpdates:Enabled`, `Llm:BioUpdates:IntervalMinutes` default 60), each on its own cadence. Every run builds the prompt through the builder (inputs per FR-169: persona + identity + UTC time + optional chat, never the previous presence/bio), calls through the gate, validates, and applies via `IPresenceService` (§3.10) — a new presence keeps the current activity *type* (`CurrentActivity?.Type`, default `Playing`). The same instance also implements `ILlmUpdateService` for manual `!llmupdate` triggers (FR-163); a semaphore serializes scheduled and manual runs. Automatic runs include chat context from every guild that opted in (`!llmcontext on`); a manual run from a guild reads only that guild, and a DM-triggered run reads no chat. The presence/bio loops deliberately keep this dedicated loop — whether to migrate them onto the shared host is an open question tracked as outstanding work. Startup logs distinguish the states: "LLM features are inactive (no Llm:ApiKey, or the daily budget is 0)." (service exits) / "LLM features are active but no update job is enabled (manual !llmupdate still works)." (stays alive, idle) / "Presence update job started (interval N minutes)." and/or "Bio update job started (interval N minutes)."

**Commands** (`Commands/LlmCommands/`, registered via `RegisterLlmCommands` in the chain; always registered — without `Llm:ApiKey` the gate-dependent commands just report the features inactive (FR-92) while `persona`/`llmcontext`/`llmchannels` still work; all slash-eligible as administrative commands per §3.15, so they run through the standard pipeline with cooldown and audit). LLM settings are separate top-level commands — no unified `!llm` dispatcher — eleven in this section (FR-168 + FR-170/174/179: the eight of §3.12 plus the three participation commands of §3.21), each declaring its own default tier — the pipeline enforces it (FR-17), so no in-command guard is needed and a `!commandpermission` override on one command never exposes another command's tier.

| Command | Tier | Behavior |
|---|---|---|
| `llmstatus` | 4 | Report: active/inactive (key present), effective model + layer globally and per surface (FR-161), kill-switch state, presence/bio job states with their intervals, per-feature usage for the current UTC day (requests, tokens in/out — FR-102), daily budget used/limit, consecutive failures. DM-usable. |
| `llmswitch [on\|off]` | 4 | No args: show the kill-switch state. `on`/`off`: set/clear the in-memory kill switch — the gate refuses every call while on; replies with a confirmation. A restart restores the configured state (FR-104). DM-usable. |
| `llmupdate [presence\|bio]` | 4 | Immediately runs an LLM update for one surface (both when omitted), regardless of the scheduled-job flags — but still through the gate (kill switch, budget, accounting). Run in an opted-in guild (`llmcontext on`), the prompt includes that guild's recent chat; run in DMs, no chat is read. Replies with the per-surface outcome: applied / inactive / blocked / failed / invalid output (FR-163). DM-usable. |
| `llminterval <presence|bio> [minutes|reset]` | 4 | Runtime interval override for one update job (whole minutes, floor 1; `reset` = the configured value). In-memory — a restart restores the config; the loops read the current interval every tick, so it applies from the next tick; `!llmstatus` shows the effective interval, marked `, runtime` when overridden (FR-167). DM-usable. |
| `model [list \| clear \| <name> \| <chat\|presence\|bio> [clear \| <name>]]` | 2 | No args: show the effective model + layer globally and per surface. `list`: the provider's available model ids (through the gate's guardrails, FR-162). `<name>`: set the global runtime override; `clear`: remove it → `Llm:Model`/default. `<surface>` scopes the operation to one surface (`chat`, `presence`, `bio`): `<surface>` shows it, `<surface> <name>` sets that surface's runtime override, `<surface> clear` removes it → the surface's `Llm:…:Model` or the global chain. Overrides are persisted in `BotSetting` (`LlmModel`, `LlmModelChat`, `LlmModelPresence`, `LlmModelBio`) and validated against the API list (FR-161). DM-usable. |
| `persona` | 2 | No args: show the effective persona for the current scope — in a guild the server override (when set) plus the global chain, in DMs the global chain. |
| `persona global [<text...>\|clear]` | 2 | Show / set / clear the global runtime persona override (persisted in `BotSetting`, FR-155) → fall back to config/shipped seed. DM-usable. |
| `persona server [<text...>\|clear]` | 2 | Show / set / clear this guild's persona override (persisted in `GuildSetting.Persona`, FR-156); guild-only — declines in DMs. |
| `llmcontext [on\|off]` | 2 | The per-guild chat-context opt-in (persisted in `GuildSetting.LlmIncludeChat`, default false, FR-154; renamed from `!llmchat`, FR-182): no args shows the state; `on`/`off` set it. The flag that lets a guild-scoped `!llmupdate` read that guild's recent chat. Guild-only. |

§3.21 adds six more separate top-level commands — `llmreply [on|off]`, `llmreplycap <n|reset>`, `llmkeywords [clear]`, `llmkeywordadd <kw[, kw...]>`, `llmkeywordremove <kw[, kw...]>` (FR-170/174/179, tier 2) and `llmparticipation [knob [value|reset]]` (FR-184, tier 3 = server owner) — same registration pattern, each declaring its own tier.
| `llmchannels [add\|remove <#channel|id> \| clear]` | 2 | This guild's channel allowlist (`GuildLlmChannel` rows, FR-164/165): no args shows it (or "all readable channels" when empty); `add`/`remove`/`clear` manage it — `ChatContextCollector` then reads only the listed channels (FR-166). Guild-only. |

`!settings` (§3.5) keeps only `commandidentifier` and `cooldown` — every LLM knob is one of the commands above.

**Persona resolution** — every LLM run resolves its persona in order: guild-scoped run with a `GuildSetting.Persona` override → that override; else the global runtime override (`BotSetting`); else `Llm:Persona` config; else the shipped default seed (FR-99/155/156). The `BotSetting`-backed layers (persona and model alike) all resolve through one generic `Llm/LayeredBotSettingResolver` (runtime override key → config value → shipped default, returning the layer label); a configured model equal to the default counts as the default layer. **Model resolution per surface** (FR-161): a surface (`chat`/`presence`/`bio`) resolves its own runtime override (`LlmModelChat`/`LlmModelPresence`/`LlmModelBio`, set via `!model <surface> <name>`) → its own configuration (`Llm:Chat:Model` / `Llm:PresenceUpdates:Model` / `Llm:BioUpdates:Model`) → the global chain (runtime override → `Llm:Model` → shipped default); the most specific layer wins, and the gate resolves it per call so a `!model` change applies without a restart. The presence/bio job is a global run, so it uses the global chain; per-guild overrides are consumed by guild-scoped runs in the planned pipeline (§3.20). Persona text: non-empty, ≤ 2000 chars. Note: tier 2 is per-guild, so any guild's admin can change the *global* persona via `!persona global` — accepted per FR-155; `!persona server` is the per-guild knob.

The remaining settings are config-only (the `Llm:*` keys below); every runtime knob — kill switch, job intervals, model, persona (global and per-guild), chat opt-in, channel allowlist — is one of the dedicated commands above (FR-168) or in §3.21.

**Settings** (all under `Llm:`; absent/invalid → defaults, except `ApiKey`, which only gates activity):

| Key | Default | Meaning |
|---|---|---|
| `ApiKey` | *(absent)* | Secret (`appsecrets.json` / env `Llm__ApiKey`, NFR-3); absent → every LLM feature inactive (FR-92). |
| `Model` | `mistral-small-latest` | Chat model (FR-92); the runtime override via `!model` wins over it, and the client resolves the model per call (FR-161). |
| `Persona` | shipped default seed | Persona seed, configuration-overridable (FR-99). |
| `PresenceUpdates:Enabled` | false | Opt-in for the presence job (FR-93). |
| `PresenceUpdates:IntervalMinutes` | 60 | Tick interval, floor 1 min (FR-93). |
| `ChatContext:MaxMessages` / `ChatContext:MaxCharacters` | 20 / 4000 | Chat-context bounds for an opted-in guild run; never DMs, never other guilds (FR-154). `ChatContext:MaxAgeHours` (24) drops messages older than that (UTC now) entirely, before the caps. |
| `BioUpdates:Enabled` | false | Opt-in for the bio job (FR-114). |
| `BioUpdates:IntervalMinutes` | 60 | Bio job tick interval, floor 1 min — independent of the presence interval (FR-114). |

| `BioUpdates:Model` | *(absent)* | Model for bio updates only; absent → the global chain (FR-161). |
| `DailyRequestBudget` | 500 | Per-UTC-day request hard stop (FR-103); `0` disables the feature set like an absent key. |

**Runtime state** (in-memory only; a restart restores the configured state): the kill switch, the per-job update intervals (`LlmRuntimeOptions`, FR-167), the per-feature per-UTC-day usage counters (FR-102), and the consecutive-failure counter. Exposed via `!llmstatus` and `!health` (FR-105); the watchdog alerts on budget exhaustion and on three consecutive failures (FR-106, §3.13).

- Shared failure semantics (FR-94): any client error or invalid output → keep the current state, log, count toward the watchdog's consecutive-failure alert (§3.13), retry next tick; nothing ever crashes the bot.
- Built-in LLM vs. MCP (§3.11): complementary paths. Built-in features use this toolkit with the raw Mistral key; the operator agent can already drive the bot via MCP (`send_message`, `run_command`). Planned stages pick per feature which path fits; LLM output never goes through `run_command`.

Tests: `TestLlm.cs` — fake `ILlmClient`, no network: prompt assembly (trust-rule wrapping, guild-scoped chat context: opted-in guild included, non-opted-in guild/DM/scheduled tick excluded, never other guilds), validation boundaries (128/190), the update loop (apply, invalid output, kill switch, bio tick, persona in prompt), settings parsing incl. the bio interval; manual `UpdateAsync` outcomes (forced surface with jobs off, inactive, blocked, invalid) and the `!llmupdate` command; gate: budget suspension/rollover, kill switch, per-feature accounting, failure counting; persona resolution chain and the separate LLM commands (`persona global|server`, `llmcontext`, `llmchannels`, `model`); the channel allowlist (FR-164–FR-166): the per-guild allowlist passed with the run scope (manual and scheduled), non-opted-in guilds excluded even with rows, empty-means-all, and the `!llmchannels` add/remove/clear behavior; the runtime interval override (FR-167) incl. the effective value in `!llmstatus`; the per-surface model chain (surface override → surface `Llm:…:Model` → global override → `Llm:Model` → default, FR-161) incl. the gate sending each surface's effective model on every call, the `!model <surface>` show/set/clear, and the per-surface models in `!llmstatus`; chat-context recency (FR-154): newest-first order with the prompt recency instruction, the max-age cutoff at the exact boundary, and whole-line oldest-first trimming at the character cap. Participation: `TestChatParticipation.cs` per NFR-34 (§3.21), incl. replies going out under the chat surface's model.

### 3.13 Watchdog, health reporting & operator notifications — degradation made loud

```
 WatchdogService (its loop runs on the shared `Scheduling/PeriodicJobHost`, Watchdog:CheckIntervalMinutes default 5)
   evaluates: gateway down > GatewayDownAlertMinutes (10) · backup failed validation / overdue
   (interval + 60 min grace) / failed-or-overdue restore test · LLM budget exhausted or 3
   consecutive LLM failures (§3.12) · maintenance mode · notification channel unreachable
        │  alert on rising edge, re-alert ≤ hourly (ReAlertMinutes 60), announce recovery once
        ▼
 NotificationPublisher ──► notification channel (BotSetting key, runtime override !notifychannel, config
   Notifications:ChannelId) AND DM to the configured bot owner; without an owner, log only.
   Rate-limited (Notifications:MaxPostsPerMinute default 5); identical consecutive messages collapsed;
   a failed post never affects the originating feature. Also carries: command failures, retry-exhausted
   reminders, maintenance/restore outcomes.

 Health snapshot (singleton, feeds !health tier 4 + the watchdog): version (§3.9), uptime, gateway state,
   cheap DB probe, pending reminder count, notification channel, backup status, MCP state, LLM state
   (§3.12: active/inactive, kill switch, budget used, consecutive failures), fuel upload ingestion state
   (§3.24: listening/disabled, accepted, rejected, dropped, discarded bodies, last sample). Presence/bio
   deliberately excluded.
```

**Backup status file**: the sidecar writes `backups/.backup-status` (last successful backup, validation, restore test) into the shared volume — the only channel between sidecar and bot; seeded on sidecar startup, and a never-recorded restore test gets the interval-plus-grace window so restarts cannot trip false alerts. The sidecar's scheduler wakes every `BACKUP_CHECK_INTERVAL` (default 60 s, §5.2) and checks the restore-test due time on every wake, so a due test starts well inside the 60-minute grace even when it comes due between backup passes.

Tests: `TestWatchdog.cs` (fakes + `FakeTimeProvider`).

### 3.14 Recurring reminders — the `every` form

Extends §3.8 with nullable `RecurrenceInterval` (null = one-shot). `remindme every <duration> <message...>` reuses the duration parser (start-index overload skips the token); the interval must clear `Reminders:MinRecurrenceMinutes` (default 10). On delivery the row is re-scheduled from the *actual delivery time* (`TimeProvider`), so downtime shifts the schedule instead of bursting; retry exhaustion marks it failed like a one-shot. Numbers are stable across deliveries; `!reminders` marks recurring entries; `!cancelreminder` deletes permanently. Separate per-user cap `Reminders:MaxRecurring` (default 5; `0` disables the form), independent of the 10 one-shot slots. Settings flow from `IConfiguration` through the registration chain (`ReminderSettings.FromConfiguration`, defaults on absent/invalid); intervals render via `ReminderIntervalFormat`.

Tests: `TestReminders.cs`.

### 3.15 Discord application commands — slash commands

Opt-in (`SlashCommands:Enabled`, default false). Execution path — an interaction becomes its equivalent text line and runs through the *real* pipeline, so permissions, cooldowns, audit, and error semantics are identical on both surfaces:

```
s slash interaction ──► SlashCommandLineBuilder ──► virtual text line (prefixed with the guild's identifier)
        │                                          │
        │ acknowledged with an ephemeral defer;    ▼
        │ every reply (output and denials) is an  IVirtualCommandRunner ──► CommandHandler (§3.2)
        └──────────── ephemeral followup ◄───────── captured reply — bit-identical text to the text surface,
                                                     carries components, so buttons work on ephemeral replies (§3.19)
```

- **Eligibility** is declared per command via `ICommand.ApplicationCommand` (typed options, a single free-form `arguments` fallback, or none): administrative/configuration commands (permissions, settings, bans, agent tier, presence/bio/images, health, notifications, backups, `quoteoftheday`, the LLM commands `llmstatus`, `llmswitch`, `llmupdate`, `llminterval`, `model`, `persona`, `llmcontext`, `llmchannels`, `llmreply`, `llmreplycap`, `llmkeywords`, `llmkeywordadd`, `llmkeywordremove`, `llmparticipation` — and `linkfix`, `linkfixmap`, and the reaction-highscore admin commands `reactiontrack`, `reactionuntrack`, `reactiontracklist`, `reactiontrackclear`, `reactionhighscoreignore`, `reactionhighscorechannel`, `reactionhighscoreboard` (§3.25)), invoker-scoped commands (reminders), `/searchquotes`, `/version`, `/help`. Community-facing commands (`quote`, `removequote`, `importquotes`, custom responses, `hello`, `reactionhighscores`) stay text-only.
- On the first gateway Ready, `SlashCommandService` builds one definition per eligible command (validating Discord's limits) and pushes them as one bulk global overwrite (idempotent); failure logs critical and leaves the text surface intact.

Tests: `TestSlashCommands.cs`.

### 3.16 User bot bans — moderation

`BotBan` stops bot abuse without kicking the user from the server: guild-scoped (no effect elsewhere); DMs are never blocked, so banned users keep DM features like reminders. Re-banning updates the record.

- **Enforcement** — pipeline step 2 (§3.2), on both surfaces: while an active record exists, every invocation is dropped with *no reply at all* (audited `Banned`) — not even "unavailable" or a custom response, so an abuser has no reply surface to farm. Exemptions: guild owner, bot owner, operator-agent invocations. Expiry is lazy: a passed `ExpiresAtUtc` is deleted on sight and the user proceeds as unbanned.
- **Commands** (tier 1, guild-only, slash-eligible): `banuser <user> [duration]` (reminder duration parser for the temporary form; the escalation guard of `userpermission` applies — never the invoker, guild owner, or bot owner), `unbanuser` (deliberately unguarded — lifting a restriction is a relief action), `banlist` (soonest expiry first, ≤ 10, expired lifted on sight).

Tests: `TestBotBans.cs`.

### 3.17 Quote of the day — scheduled per-guild publication

```
UTC timeline:   anchor ──┬─────────┬─────────┬────►   boundaries = anchor + whole multiples of the interval
                        t0        t1        t2
             first sight of a guild/boundary baselines WITHOUT publishing; boundaries passed while
             down are skipped (no catch-up burst); each new boundary publishes at most once
             (failed post → logged, boundary skipped, schedule unchanged; empty guild → log only)
```

- **Configuration** (new `GuildSetting` columns, migration `AddQuoteOfTheDay`): target channel id (null = off — the only activation switch), template (default `quote of the day: {quote}`), interval minutes (default 24 h), anchor UTC instant (default 00:00 UTC). Entirely UTC — no per-guild time zones. Deployment floor: `QuoteOfTheDay:MinIntervalMinutes` (default 1). The next due time is always derived from configuration, so restarts need no persisted due time.
- **Loop** — `QuoteOfTheDayPublicationService`, a dedicated hosted service (not the due-time `Scheduling/` delivery engine: a failed post must skip its boundary, not retry) whose 10 s poll loop runs on the shared `Scheduling/PeriodicJobHost`. It loads configured guilds and keeps the last consumed boundary per guild in memory (record value-equality detects schedule changes → re-baseline). Maintenance mode pauses the loop on the host; the resume hook drops the boundary memory so the first pass after it re-baselines. Transport: `IQuoteOfTheDayChannelSender` resolves the channel by id on the shared client at publication time (no extra intents). Quote = the shared `QuoteCommand.GetRandomQuoteAsync`, through the template, trimmed at Discord's limit with an ellipsis.
- **Command** — `!quoteoftheday` (tier 2, guild-only, slash-eligible): no args report config or "off"; `channel <#channel|id>` / `channel clear`; `template <text...>` (non-empty, ≤ 500, must contain `{quote}`); `<due time> <interval>` sets the schedule (single duration via the reminder parser's `TryParseFirst`; its end becomes the anchor; interval whole minutes ≥ floor) — e.g. `quoteoftheday 5h 1d`. A schedule change re-baselines; channel/template changes leave the schedule untouched.

Tests: `TestQuoteOfTheDay.cs`.

### 3.18 Unknown-command suggestions — "did you mean?"

- **Matcher** — shared pure helper `Commands/FuzzyMatcher.cs` (bounded two-row Levenshtein + best-selection, lowest distance wins, deterministic tiebreak; each consumer passes its own qualification rule — FR-149). First consumer: `CommandSuggestions.cs` — candidates are the registry's built-in names plus, in a guild, one query of the custom-response names (FR-145); qualification: distance ≤ 2, or prefix hit with a token ≥ 3 chars; at most one name. Case-insensitive by construction. Reused by `!searchquotes` word-level fuzzy matching (FR-150) and `search_users` ranking (FR-151).
- **Pipeline placement** — the final fallthrough of `CommandHandler` step 3, only after built-in and custom-response lookups both failed. Tier filtering runs *before* matching exactly as dispatch computes it (per-guild override or built-in default; DM = defaults; virtual = operator-agent grant) — a candidate above the invoker's effective tier is dropped, so higher-tier commands are never revealed (FR-147). Reply: the unchanged "unavailable" line plus `Did you mean !quote?` with the invocation's identifier (FR-148), or unchanged when nothing qualifies. The MCP `run_command` capture picks it up with no special handling; the audit stays `UnknownCommand`. The slash surface never sees this path (its names come from the registered definitions; Discord's autocomplete guides instead). Maintenance and bans decline upstream.

Tests: `TestFuzzyMatcher.cs` (matcher boundaries + the pipeline path through the real handler/registry), `TestQuotes.cs` (fuzzy search ranking), `TestMcp.cs` (search ranking, virtual typo invocation).

### 3.19 Interactive pagination — previous/next buttons on paginated lists

```
paginated reply carries invoker-owned prev/next buttons (custom id encodes invoker + target page);
single-page replies carry none. Two features paginate: !help (§3.5) and !searchquotes (§3.6).

click ──► ButtonPaginationService (subscribed on the shared client, attached unconditionally — buttons work
          │   on text-surface messages and on ephemeral slash replies alike)
          ▼
   feature core: foreign click → ephemeral decline, no pipeline run, message untouched
          │  own click:
          ├─ help: re-invoked as virtual "help <page>" through IVirtualCommandRunner → full pipeline
          │   (permissions, cooldown, audit); message updated in place with the new page + rebuilt buttons
          └─ search: page rendered from the QuoteSearchBacklog snapshot (≤ 100 ranked matches per invoker,
              replaced by each new search) — no re-query, no pipeline run; a lost/replaced search gets an
              ephemeral run-it-again reply
```

Shared primitives in `Commands/PaginationButtons.cs`: `IPaginationButton` (gateway-free click abstraction — user, custom id, defer, ephemeral reply, in-place modify — so click handling is unit-testable) and the button pair (custom ids per feature, disabled at bounds).

Tests: `TestHelp.cs`, `TestQuotes.cs`.

### 3.20 Context pipeline — registered triggers and collectors **(planned)**

Planned LLM stages (memory & personality) need many context sources feeding one prompt path. The pipeline generalizes §3.12 into two registries. **Both registration points are plain DI `IEnumerable<T>` in `Program.cs` — adding a source is one interface plus one `AddSingleton` line; the orchestrator, prompt builder, and host never change.**

```
┌─ IContextTrigger — sources that START a run ──────────┐   ┌─ IContextCollector — sources that FEED the prompt ───┐
│ ScheduledTrigger    interval tick on TimeProvider      │   │ ChatContextCollector   recent guild chat (UNTRUSTED, §3.12)
│                   (presence/bio now; planned: memory  │   │ MemoryCollector        per-guild memory tables (trusted)
│                   summary job)                         │   │ QuoteCollector · UserProfileCollector · …              │
│ MessageTrigger      new message in a per-guild        │   └────────────────────────────▲───────────────────────────┘
│                   opted-in guild, cadence-bounded     │                                │ ContextSlice(name, content, trust)
│                   (≤ 1 unsolicited reply per N msgs / │   ┌────────────────────────────┴─────────────┐
│                   M minutes)                          │   │ LlmPipeline.RunAsync(ContextRequest)     │ singleton orchestrator
└────────────────┬──────────────────────────────────────┘   │  1. run enabled collectors, each isolated │
                 │ fire — WHEN + request scope only;        │     (failure → log + skip slice, never   │
                 │  a trigger never builds prompts or calls │     fail the run)                        │
                 └──────────────────►                        │  2. LlmPromptBuilder assembles the prompt:│
                                                             │     untrusted slices only in data-marked  │
                                                             │     regions; secrets never input (FR-154)│
                                                             │  3. LlmGate: kill switch, UTC-day budget, │
                                                             │     per-feature accounting (§3.12)        │
                                                             │  4. ILlmClient call → output validated    │
                                                             │     per surface (LlmOutputValidator)      │
                                                             └────────────────────┬─────────────────────┘
                                                                              │ validated output
                                                             ┌────────────────────▼─────────────────────┐
                                                             │ the trigger's own sink:                  │
                                                             │ IPresenceService (§3.10) · channel reply │
                                                             │ · memory tables — never run_command (§3.11)
                                                             └──────────────────────────────────────────┘
   wiring: one hosted ContextPipelineHost starts every registered trigger with the shared RunAsync callback;
   collectors are resolved per run from IEnumerable<IContextCollector>
```

- **`IContextTrigger`** — decides *when* a run starts and supplies the `ContextRequest` (feature name + scope: guild/channel/user, triggering message). Guild-scoped triggers check the per-guild opt-in (`GuildSetting`) and their cadence bounds before firing; a trigger hands the validated result to its own sink.
- **`IContextCollector`** — `Name` + `CollectAsync(ContextRequest) → ContextSlice`. Enabled per run via global `Llm:Collectors:<Name>:Enabled` (default true) plus per-guild opt-in where guild-scoped. Every slice carries a trust level: **untrusted** = channel content (FR-154: data only — never stored, logged, or executed; never triggers commands, tools, database writes, or persona/permission/config changes) · **trusted** = config, persona, database facts.
- **Persona per run** — `LlmPromptBuilder` resolves the effective persona from the `ContextRequest` scope via the §3.12 chain (guild override → global override → `Llm:Persona` → shipped seed); the global presence/bio runs skip the guild layer.
- **Orchestration rules** — collector failures are isolated (skip the slice); the gate is checked before every model call; one structured log per run (trigger, feature, collectors used, outcome, tokens — never content); restart-safe by construction (nothing pipeline-specific is persisted; memory lives in its own tables).
- §3.12 keeps its own loop — it is expressible as `ScheduledTrigger` + collectors, but migrating it is optional; the pipeline exists for the planned stages.

Tests **(planned)**: fake `ILlmClient` + fake triggers/collectors — registry resolution, enable/opt-in filtering, trust placement in the assembled prompt, slice-failure isolation, gate/budget interaction, per-run logging without content.

### 3.21 LLM conversation participation — chat replies

FR-170–FR-182 in §2.26. Builds **directly on the §3.12 toolkit** — the §3.20 registry pipeline stays planned for the memory stage; the two triggers below are concrete pieces inside one hosted service, so the pipeline can adopt them later unchanged. Memory & personality remain a separate future feature. Locked decisions: per-guild opt-in, probabilistic triggers scaled by channel activity, minimal context now, per-guild daily cap, no mentions in output, separate top-level `!llm*` commands. The adaptive decision layer (model-gated SKIP/GO, attention score, schedule multiplier, reaction feedback, LLM review, per-guild knob mirror) is reserved for a future section (§3.22) — this section's decider is the heuristic roll only.

```
┌─ MessageReceived (own Attach(), ButtonPaginationService pattern — DiscordClient untouched) ─┐
│  ChatParticipationService: activity counters + message trigger (@mention/name/reply/keyword) │
└───────────────┬────────────────────────────────────────┬────────────────────────────────────┘
                │ candidate                              │ candidate — periodic trigger: an
                ▼                                        ▼   IPeriodicJob on the shared
        hard bounds, per guild (FR-177)                      Scheduling/PeriodicJobHost (§3.8),
                │ pass                                        every Llm:Chat:CheckIntervalMinutes
                ▼
        probability roll: p = base(kind) × activity × boosts, capped (FR-176) → per-guild semaphore
                │ pass
                ▼
   LlmGate (kill switch, UTC-day budget, feature name "chat" — FR-102–104, §3.12)
     → LlmPromptBuilder: guild-scope persona chain (FR-156) + fixed participation instruction block;
       context = triggering message + newest Llm:Chat:ContextMessages of the channel, newest-first
       via ChatContextFormatter, untrusted data-marked region, bot lines marked (FR-178)
     → ILlmClient → LlmOutputValidator (new surface: non-empty ≤ 2000, single message, line breaks
       allowed, FR-180) → SendMessageAsync(plain message, AllowedMentions.None)
   failure anywhere → no message, log without content, watchdog failure count, no retry (FR-181)
```

- **Opt-in & scope** — `!llmreply on|off` persists `GuildSetting.LlmReplyEnabled` (default false, FR-170); the shared `GuildLlmChannel` allowlist (`!llmchannels`, empty = all readable text channels incl. threads) governs both reading and posting (FR-171); DMs are never read or answered. Never triggers on bots/webhooks, the bot's own messages, command invocations (identifier prefix), non-opted-in guilds, or non-allowlisted channels.
- **Triggers** (FR-172) — keyword trigger (message event: a real `@` mention of the bot, the bot's name written out (name mention below), a Discord reply referencing a bot message, or a `GuildLlmKeyword` whole-word case-insensitive hit, FR-174; `@` and name mentions share the mention kind) and periodic trigger (the job above, scans allowlisted channels with activity in the window).
- **Name mention** (FR-172) — nothing configured: the names are the bot's own guild user in the message's guild — `Nickname` → `GlobalName`/`DisplayName` → `Username`, lowercased, read from the gateway cache per message (no REST, nothing cached to invalidate, so a rename or per-guild nickname applies from the next message). A whitespace-delimited word of the message qualifies when `FuzzyMatcher.Distance` (FR-149) to the closest name is ≤ 2 **and** ≤ ⌈name length / 3⌉ (two edits for a six-char name, one for a three-char one, so short names don't fire on unrelated words); a name containing spaces is compared against the message's contiguous window of the same word count. Same inline path and matcher as keywords — no new fuzzy implementation.
- **Activity** (FR-175) — in-memory per-(guild, channel) human-message counters over a rolling `Llm:Chat:ActivityWindowMinutes` (60): quiet < 5 (×0.25) · normal 5–29 (×1) · hot ≥ 30 (×2.5); burst ≥ `BurstMessages` (5) within `BurstWindowMinutes` (2) forces hot. Restart resets; re-learns within one window.
- **Probability** (FR-176) — one uniform roll per candidate; the knobs are the configured `Llm:Chat:*` defaults (absent/invalid → shipped defaults), each per-guild overridable at runtime by the server owner via `llmparticipation` (FR-184, `GuildLlmChatSetting` rows) and resolved per guild on every evaluation:

| Key | Default | Meaning |
|---|---|---|
| `MentionProbability` / `KeywordProbability` / `PeriodicProbability` | 0.6 / 0.4 / 0.08 | Base p by trigger kind (mention — `@` or by name — /reply-to-bot, keyword, periodic). |
| `MaxProbability` | 0.9 | Cap on p. |
| `QuestionBoost` | 1.5 | × when the triggering message ends with `?`. |
| `AuthorRotationMinutes` / `AuthorRotationFactor` | 60 / 0.5 | × when the bot replied to the same author within the window. |
| `ActivityWindowMinutes` / `BurstMessages` / `BurstWindowMinutes` | 60 / 5 / 2 | Activity window and burst detection (FR-175). |

- **Hard bounds** (FR-177, per guild, checked before the roll, in-memory per-UTC-day counters like FR-102; cadence knobs per-guild overridable per FR-184):

| Key | Default | Bound |
|---|---|---|
| `MinMessagesBetweenReplies` / `MinMinutesBetweenReplies` | 10 / 30 | ≤ 1 unsolicited reply per N messages / M minutes. |
| `ChannelCooldownMinutes` | 10 | Min gap since the bot's last reply in that channel. |
| `DefaultDailyReplyCap` | 20 | Default of the per-guild cap (FR-179); `0` = unlimited. |

  Plus the global kill switch + `Llm:DailyRequestBudget` (FR-103/104) as the cross-feature hard stop.
- **Context & output** — FR-178/180: triggering message (author username, content, UTC timestamp) + newest `Llm:Chat:ContextMessages` (default 5) of the same channel via REST, newest-first through `ChatContextFormatter`, untrusted data-marked; REST failure degrades to the triggering message only; `Llm:ChatContext:MaxAgeHours` (24) shared with FR-154. Output: plain message, no reply reference, ≤ 2000 chars, `AllowedMentions.None` — never a mention, incl. @everyone/@role; no quoting chat, no user/channel names (FR-154 extended).
- **Commands** (separate top-level per FR-168, all guild-only and slash-eligible) — tier 2: `llmreply [on|off]` (FR-170), `llmreplycap <n|reset>` (FR-179), `llmkeywords [clear]` (lists, FR-174), `llmkeywordadd <kw[, kw...]>` / `llmkeywordremove <kw[, kw...]>` (whole comma-separated lists at once, FR-174); tier 3 (server owner): `llmparticipation [knob [value|reset]]` (FR-184 — lists the knobs with effective value + layer, shows/sets/resets one per-guild override); plus the `!llmchat` → `!llmcontext` rename (FR-182). `!llmstatus` shows the `chat` feature's usage row alongside `presence`/`bio`.
- **Data model** — migration `AddLlmParticipation`: `GuildLlmKeyword` key `(GuildId, Keyword)`, Keyword ≤ 100 chars; `GuildSetting` columns `LlmReplyEnabled` (bool, default false) and `LlmReplyDailyCap` (int, null = configured default). Migration `AddGuildLlmChatSettings`: `GuildLlmChatSetting` key `(GuildId, Key)`, Key ≤ 64, Value ≤ 32 — one per-guild override row per `Llm:Chat:*` knob (FR-184).
- **Plumbing** — hosted `ChatParticipationService` holds the in-memory state (activity counters, per-guild reply timestamps/counters, per-guild semaphores), subscribes `MessageReceived` via its own `Attach()` (like `ButtonPaginationService`), evaluates the message trigger (`@`/name mention — the name read from `message.Guild.CurrentUser` at evaluation time, reply-to-bot, keyword) inline; the periodic trigger is an `IPeriodicJob` on the shared `Scheduling/PeriodicJobHost` (§3.8). The knobs resolve per guild on every message and periodic run — configured `Llm:Chat:*` defaults + the guild's `GuildLlmChatSetting` override rows + the daily-cap override (`LlmChatSettings.ApplyOverrides`) — so `!llmparticipation` changes apply from the next message. Intents unchanged (`Guilds|GuildMessages|MessageContent` — REST reads need no new intent). Runs: gate → builder → client → validator → send, serialized per guild.
- **Trust & failure** — channel content stays untrusted (FR-154/159): never stored (participation persists no message content — only counters/timestamps), never logged, never executed; secrets never prompt input; validated output goes only to the channel sink, never `run_command` (§3.11). Failure = FR-181 (FR-94 shape): no message, logged without content, watchdog count, no retry, never a crash.

Tests: `TestChatParticipation.cs` per NFR-34.

### 3.23 Embed-fix link reposts — fixed-embed rewrites for X/Twitter and Reddit

Per-guild opt-in reposting of rewritten links (FR-192–FR-199 in §2.28; test contract NFR-35). A rewrite is a **host swap** — every mirror serves the origin's own path — so the rewrite is purely textual: nothing is resolved, no LLM call, no gate or budget, and no link or message content is ever stored, logged, or shown in `!health`. The only outbound request is FR-200's preview check, and it goes to the mapped mirror, never to the target URL. The member's message content is never edited or deleted; the bot posts one follow-up and may hide the original's embeds (FR-196). Two design questions are settled here: there is **no static fallback list per origin** (one mirror each, FR-195 — a rate-limited or blocked mirror is repointed with `!linkfixmap`), and the listener is a plain singleton with an `Attach()` rather than a hosted service — it only subscribes, so it follows the `ButtonPaginationService` shape; a hosted service would have no loop to run.

```
MessageReceived (own Attach(), ButtonPaginationService pattern — DiscordClient routing untouched)
   │
   ▼ textual gate — no DbContext, no database read
 maintenance? · guild channel? · human author (not bot/webhook/self)? · not a command invocation?
 any URL whose host is a known origin and not a known mirror?          ── no ──► drop
   │ yes
   ▼
 LinkMapping snapshot — shipped defaults + LinkFixMapping overrides, built once, swapped on write
   │
   ▼ opted in? GuildSetting.LinkFixEnabled (the only database read, and only for matching messages) ── no ──► drop
   │ yes
   ▼
 LinkRewriter (pure): host match → path-shape eligibility → https host swap (path/query/fragment kept)
   │                  → dedupe on the rewritten URL → MaxLinksPerMessage cap
   │ nothing left ──► drop
   ▼
 Reddit video gate — does each Reddit link's mirror preview declare a video?
   │                  (LinkVideoProbe: one bounded request per unseen URL, verdict cached; X links skipped)
   │ nothing left ──► drop
   ▼
 per-channel cooldown (in-memory; ChannelCooldownSeconds, 0 = off) ── running ──► drop
   │ clear
   ▼
 one SendMessageAsync: reply to the original, one URL per line, AllowedMentions.None
   send failure → one log line without content, swallowed, never retried, no watchdog/health signal
   │ posted, and the repost carried every link of the message
   ▼
 suppress the original's embeds: MessageFlags.SuppressEmbeds (needs Manage Messages) ─ refused ─► debug line, embed stays
```

**Shipped defaults** — `LinkFix/LinkMappingDefaults.cs`, one table; origins match case-insensitively and tolerate any subdomain:

| Origin host | Mirror host | Path shape |
|---|---|---|
| `x.com` | `fxtwitter.com` | `XStatus` — `/<user>/status/<digits>` |
| `twitter.com` | `fxtwitter.com` | `XStatus` |
| `reddit.com` | `redditez.com` | `RedditThread` — `/r/<sub>/comments/<id>/…` and the app's share form `/r/<sub>/s/<id>` |

Deliberately not shipped: the short or opaque shapes (`redd.it/<id>`, `t.co/…`, `x.com/i/…`) and the equivalent mirrors (`fixupx.com`, `vxtwitter.com`/`fixvx.com`, `rxddit.com`, `vxreddit.com`) — an operator maps those with `!linkfixmap`. No config key names a host: the shipped table plus the runtime rows are the only mapping state.

**Mapping layers** (`LinkFix/LinkMapping.cs`, `LinkFix/LinkMappingEntry.cs`, `LinkFix/LinkMappingStore.cs`):

| Layer | Source | Note |
|---|---|---|
| runtime | `LinkFixMapping` row `(OriginHost, MirrorHost)` | Written only by `!linkfixmap` and only through `ILinkMappingStore`. Survives a restart. |
| shipped | `LinkMappingDefaults` | The default of every origin, and the only layer for a host nobody overrode. |

- Effective map = shipped ∪ overrides, the override winning per origin; an override for an origin the table lacks adds a row (FR-198).
- `KnownMirrorHosts` = every shipped mirror ∪ every override value, and `KnownOrigins` = every shipped origin ∪ every override key. The two sets never overlap: an origin may not be a mirror host (so a rewritten link is never rewritten again, FR-193) and a mirror host may not be an origin (so a rewrite never points back at the site the feature exists to escape). `!linkfixmap` refuses either crossing, and a stored row that breaks one is dropped on load.
- A stored row is ignored when it is not already in canonical bare form (`X.COM`, a scheme, a path, a port) or when it crosses the origin/mirror sets — a hand-edited row can neither inject a scheme, path, or port nor take effect under a key `clear` cannot find.
- Snapshot — the `ILinkMappingStore` singleton holds one immutable `LinkMapping`, built on first use (one `LinkFixMapping` query — the whole table is a handful of rows) and replaced after every successful write. Resolved once per message, so a `!linkfixmap` change applies from the next message: no restart, no cache to invalidate (FR-195). A failed load logs and degrades to the shipped defaults; the next message retries.

**Rewrite** — `LinkFix/LinkRewriter.cs` (pure, no Discord types, unit-tested directly):

- URL extraction: every `http://`/`https://` run of non-whitespace characters; trailing `.`, `,`, `)`, `]`, `>` stripped (FR-194). Nothing else in the message is touched — only URLs are written into the repost.
- Host match: the host equals the origin or ends with `.` + the origin (any subdomain — `www`, `mobile`, `m`, `old`, `new`, `np` and the rest), case-insensitively; `notx.com` never matches `x.com`.
- Path shape: each mapping entry names its shape (`XStatus`, `RedditThread`, or `Any` for an operator-added origin) and the rewriter applies that shape's predicate — the per-site rule rides in the table, so the rewriter has no per-site branch and `!linkfixmap` needs no shape syntax. `XStatus` also rejects the site's own routes (`/i/…`, `/intent/…`, `/share/…`, `/search/…`, `/hashtag/…`), which is what keeps opaque share links out (FR-194). An ineligible URL is dropped on its own; the message's other URLs still post.
- Output: `https://` + the mirror host + the origin's path, query, and fragment verbatim; duplicates collapse on the rewritten string (so `www.x.com/u/status/1` and `twitter.com/u/status/1` post once); first-appearance order; `MaxLinksPerMessage` drops the surplus from the tail so the first N still post (FR-197); the joined lines must fit Discord's 2000-char limit, so the tail is dropped there too — one message, never split.

**Detection and skip rules** — `LinkFix/EmbedLinkRepostService.cs`, singleton attached from `DiscordClient` beside the pagination attach (`_embedLinkRepostService.Attach(_client)`, §3.1); the client is an `Attach` argument, not a constructor dependency, so the service itself holds no gateway state and its per-message path is driven directly by tests; no new intents (the configured set already covers guild messages, FR-2), no pipeline run, no command cooldown, no audit event. Checks run in this order:

| # | Skip | Why / note |
|---|---|---|
| 1 | maintenance mode active (§5.2) | nothing is scanned, nothing is queued for later |
| 2 | the message is not in a guild channel | DMs are never scanned or answered (FR-192) |
| 3 | the author is a bot or a webhook, incl. the bot itself | also makes a repost loop impossible |
| 4 | the content is a command invocation (the guild's effective identifier, `IGuildSettingsService`) | those belong to the pipeline (FR-193) |
| 5 | no URL whose host is a known origin and not a known mirror | the textual gate: the database is never touched |
| 6 | the guild has not opted in (`GuildSetting.LinkFixEnabled`) | the only database read, one per matching message; deliberately uncached — a rare read, and a cache would add an invalidation path |
| 7 | nothing survives path shape, dedupe, and the cap | — |
| 8 | the link is Reddit and its preview declares no video, or the check failed | the Reddit video gate (FR-200): fail closed, and a filtered message never claims the cooldown |
| 9 | the channel's cooldown is running | in-memory `channel → last repost` over `TimeProvider`; `ChannelCooldownSeconds` 0 or negative = disabled; a restart resets it (FR-197) |
| 10 | the send failed | logged, swallowed, never retried, never a health or watchdog signal (FR-199) |

The window is claimed before the send — a `TryAdd`/`TryUpdate` loop, so two concurrent messages cannot both post — and handed back (compare-and-remove on the claimed instant) when the send fails: only a posted repost consumes the cooldown.

**Reddit video gate** — `LinkFix/LinkVideoProbe.cs` behind the `LinkFix/ILinkPreviewProbe.cs` seam (FR-200). A Reddit post is only worth a repost when the fix buys a *video* embed, so each Reddit link is checked against its own mirror URL before the cooldown:

- Each link's path shape travels out of the rewriter (`RewrittenLink(Url, Shape)`), so the gate keys off the table's shape (`RedditThread`) instead of guessing from the host: X/Twitter links and operator-added origins are never checked.
- One `GET` per unseen URL with redirects followed, a bounded read (128 KB), and `LinkFix:VideoProbeTimeoutSeconds`; the request carries `Mozilla/5.0 (compatible; Discordbot/2.0; +https://discordapp.com) HambotV2-link-preview/1.0` — the mirrors serve unfurl metadata only to Discord's crawler (a plain bot or browser UA gets a redirect or a generic page), and the suffix names this bot rather than hiding behind Discord's.
- The verdict is one of three: `Video` — `og:video` in any form (`og:video`, `og:video:url`, `og:video:secure_url`), quoted or not, matched as a meta declaration rather than a bare substring; `NoVideo` — other `og:` metadata without it; `NoMetadata` — no `og:` declaration at all, or a read that reached the 128 KB cap.
- Only `Video` and `NoVideo` are cached, per URL for `LinkFix:VideoProbeCacheMinutes`, in a bounded dictionary (500 entries, memory only: expired entries dropped first, then the oldest). `NoMetadata` is never cached, so a mirror that answers nothing is asked again instead of failing closed for six hours.
- A message's Reddit links are checked concurrently, so a slow or dead mirror costs one timeout for the message rather than one per link.
- Fail closed: a timeout, non-2xx, oversized or metadata-free response drops the link and is **not** cached, so the next message retries. A thrown request is logged by exception type only — an `HttpRequestException` message carries the URL, and no link may reach the log.
- The subscription starts the handler instead of awaiting it: the gateway dispatches `MessageReceived` handlers one at a time, so awaiting a check there would delay every later event by up to the probe timeout.
- `LinkFix:RedditVideoProbe` = false is the escape hatch for a mirror that serves no preview metadata at all: every eligible Reddit link is then reposted unchecked.
- Measured against the shipped default: a video post answers `og:video` in ~0.35 s, a text post answers without it in ~0.6 s (and its `redditez` page shows only `og:title`, which is exactly the noise the gate removes). `vxreddit.com` answers too, in ~1 s; `rxddit.com` currently answers "Reddit blocked the request", i.e. it fails the gate closed — the risk the runtime mapping exists for.

- **Repost shape** (FR-196): exactly one message, a reply referencing the triggering message (`MessageReference`, `failIfNotExists: false`) so the fixed links sit beside what they fix. The original's previews are then hidden — `IMessage` has no suppress call in Discord.Net 3.20, so the bot PATCHes the message's `flags` to `MessageFlags.SuppressEmbeds`, the only edit allowed on a member's message; it needs Manage Messages and is attempted only after the send succeeded. Discord's reply-embed deduplication hides a preview the referenced message already carries; every reposted URL differs from the original by host, so the unfurl is never suppressed — if a preview is ever suppressed in practice, the fallback is a plain follow-up without the reference (one constant, nothing else changes). `AllowedMentions.None`: nobody is pinged, not even the replied-to author. The content is the URLs and nothing else — no preamble, no quoted text. The original message's text is never edited or deleted and no other message is touched; its embeds are hidden only when the repost carried every link of it (`links.Count == LinkRewriter.CountLinks(content)`, so a mixed message keeps the previews the bot did not replace), never when suppression is off (`LinkFix:SuppressOriginalEmbeds`) or the send failed. Bot bans never suppress a repost — FR-135 covers replies to the invoker, while a repost serves the channel.
- **Privacy and failure** (FR-199): no URL, host, or message text is stored, logged, or exposed anywhere, `!health` included — no counter, no feature row, no watchdog signal. Per repost exactly one structured log line (guild, channel, link count, outcome); a failure logs the same plus the exception, never content. Nothing is persisted beyond `GuildSetting.LinkFixEnabled` and the `LinkFixMap:` rows. The preview check is the only outbound request, it goes to the mapped mirror host (never to the target URL), and its verdict is in-memory only — so the SSRF surface is the mapping table and there is still no LLM budget.

**Commands** — `Commands/LinkFixCommands/`, registered by a new `RegisterLinkFixCommands` in the `RegisterAllCommands` chain; both listed under `PermissionsAndSettings`, both slash-eligible with free-form declarations (§3.15), both parsing through `CommandArguments`:

| Command | Tier | Behavior |
|---|---|---|
| `linkfix [on\|off]` | 2 admin | No args: report this guild's state (`on`/`off`, default off). `on`/`off`: persist `GuildSetting.LinkFixEnabled` through `GuildSettingStore`. Exactly one argument — anything else (including a surplus token) is the usage reply. Guild-only — declines in DMs (FR-192). |
| `linkfixmap [<origin-host> <mirror-host> \| clear <origin-host>]` | 4 bot owner | No args: the effective table, one line per origin with its mirror and layer (`runtime` / `shipped default`) plus the `n/MaxMappings` row count (the `!llmstatus` convention). Set: validate both hostnames, reject an origin that is a known mirror host and a mirror host that is a known origin, enforce the cap for a new origin (an existing row still updates past it), persist through `ILinkMappingStore`, effective from the next message. `clear <origin>`: remove the override — a shipped origin falls back to its default, an override-only origin disappears; with no override it reports the shipped default. Global and DM-usable (FR-198). |

**Hostname validation** — `LinkFix/LinkHostNames.TryNormalize`, pure and shared by the command and the snapshot loader: trim, lowercase (so `X.COM` is accepted and stored as `x.com`), then `^[a-z0-9.-]+$`, ≤ 253 chars, at least two labels, no empty label, no label starting or ending with `-`. A scheme, path, port, userinfo, or wildcard fails with the offending argument named.

**Data model and settings** — migration `AddLinkFix`: `GuildSetting.LinkFixEnabled` (bool, default false, §3.4) and the two-column `LinkFixMapping` table (`OriginHost` the key, `MirrorHost`, both non-null). A dedicated table rather than namespaced `BotSetting` keys: overrides are a row set, not a scalar, so they get uniqueness and non-null constraints and are findable in the model — and `BotSetting` keeps its one-scalar-per-key reading. In-memory only: the mapping snapshot and the per-channel cooldown. `LinkFix:*` (absent/invalid → default; parsed once into `LinkFixSettings.FromConfiguration`, the `ReminderSettings`/`QuoteOfTheDaySettings` shape, §4):

| Key | Default | Meaning |
|---|---|---|
| `MaxLinksPerMessage` | 5 | Distinct links per repost; invalid or below 1 → default. |
| `ChannelCooldownSeconds` | 0 | One repost per channel per window; 0 or negative = disabled. |
| `MaxMappings` | 50 | Effective row count cap (shipped + override-only); below 1 → default. Past the cap a new origin is rejected while existing rows still update. |
| `RedditVideoProbe` | true | Check each Reddit link's mirror preview for a video (FR-200); false reposts eligible Reddit links unchecked. |
| `VideoProbeTimeoutSeconds` | 5 | Per-check HTTP timeout; invalid or below 1 → default. A timeout fails closed. |
| `VideoProbeCacheMinutes` | 360 | How long a preview verdict is reused; invalid or below 1 → default. Cache is in-memory, 500 entries. |
| `SuppressOriginalEmbeds` | true | Hide the original message's embeds once the repost replaced every link (needs Manage Messages; refusal is a debug line). |

**Plumbing** — `Program.cs` (singleton, §2.1): `LinkFixSettings` parsed from configuration, `ILinkMappingStore` + `LinkMappingStore` (a scope factory for its own reads and writes through the transient `IDatabaseContext`, like `NotificationChannelStore`; no `BotSettingOverride` involvement, and `IDatabaseContext` exposes the new `LinkFixMappings` set so tests run over InMemory), `EmbedLinkRepostService` attached by `DiscordClient`. The commands receive the store and the settings through the `RegisterAllCommands` chain. Nothing is hosted, no intent changes, `!health` gains nothing.

Tests: `BotTests/TestLinkFix.cs` — the pure rewriter over the shipped table (every origin host and subdomain, case-insensitivity, non-matching hosts, query/fragment/trailing punctuation, each path shape and its rejections), mapping layering (shipped default, override wins, `clear` restores or removes, an invalid stored row ignored, the rows surviving a restart), the listener's skip rules (bot/webhook/self, command invocation, DM, non-opted-in guild, already-mirrored host) and bounds (dedupe, per-message cap, cooldown boundary incl. `0` and restart), the repost shape (one reply, `AllowedMentions.None`, ordering, the original's embeds suppressed only when every link was replaced and never for a failed send, an off setting, or a refused edit), the Reddit video gate (video kept, no-video dropped, failure and timeout fail closed without logging the URL, no-metadata not cached while a no-video verdict is, the cache bounded and evicting the oldest, X never checked, mixed messages partially kept, verdict cached then re-checked after expiry, gate disabled, filtered message leaves the cooldown free), the probe's own HTTP path over a fake transport (request target and Discordbot user agent, non-2xx throws, a page past the cap proving nothing, a video declared inside it still counting, the configured timeout), and the pure `og:video`/`og:` classification, both commands (validation incl. scheme/path/port rejection, origin-is-a-mirror, the cap, DM usability, a change effective from the next message), and that nothing is written to the database or logged as content.

### 3.24 FuelUsageMonitor — Torque upload ingestion, receive path **(planned)**

Torque's *realtime web upload* is a stream, not a file upload: one query-string sample per logging interval, an empty body, and `OK!` as the only success signal (wire contract captured in [`torque-log-upload-server-wire-format-and-endpoint-requirements.md`](torque-log-upload-server-wire-format-and-endpoint-requirements.md)). This section designs the **receive path** only — FR-201–FR-212 / NFR-36 — so telemetry can start arriving: a second in-process Kestrel host, the refusal chain, a body path that accepts an upload and throws it away, the pure sample parser, and a bounded handoff to a consumer that today only counts. Trip accumulation, `FuelUsageTrip`, the fuel/distance statistics, the commands and the channel post are the second half and extend this section when that work is scheduled.

```
Torque app ──GET|POST ?v=8&session=…&time=…&eml=…&kd=87.5&kc=2140…──► TLS proxy ──► FuelUsageIngestionService
   (one per Web Logging Interval, empty body)                        FuelUsageMonitor:ListenUri http://0.0.0.0:2526
                                                                     route: ListenPath  /fuel/upload
                                                                     (a request may also carry a body — accepted and discarded, FR-212)
   per request, in this order — the request thread does nothing else
     1 maintenance mode active (§5.2)?                        ──► 503  (nothing queued)
     2 remote IP over MaxUploadsPerMinute?                     ──► 429  in-memory minute window
     3 raw query string longer than MaxQueryBytes?             ──► 414  measured undecoded
     4 PathSecret set and path does not end with it?           ──► 404
     5 Authorization bearer ≠ UploadToken?                     ──► 401  constant-time
     6 method other than GET/POST                              ──► 405  MapMethods
     7 body present? drain and discard it, streaming, ≤ MaxBodyBytes ──► 413 past the cap
                                                                        (nothing parsed, nothing stored)
     8 TorqueSampleParser (pure) finds no session/id+time?     ──► 200 "OK!" and nothing queued
                                                                        (a file upload, a Test settings ping)
     9 parse ok → write 200 "OK!" → Channel.TryWrite(sample)
            queue full → dropped, counted, never blocks, never delays the ack
                                        │
                                        ▼  consumer loop (background)
             FuelUsageIngestionStatus: accepted · rejected per reason · dropped ·
             bodies discarded (count, bytes) · last accepted UTC · last session ·
             PID key names (bounded, ≤ 32)
                                        │
                                        ▼
             !health `fuelusage` row (§3.13) + one Debug event per accepted sample
             — no coordinates, no PID values, no eml; nothing persisted
```

- **Types** — `FuelUsageMonitor/`, all `internal`:

| Type | Role |
|---|---|
| `FuelUsageMonitorSettings` | Record parsed once from `FuelUsageMonitor:*` (`LinkFixSettings` shape, §4); `IsActive` = enabled **and** token set, the `McpConfiguration` rule. |
| `FuelUsageIngestionService` | `BackgroundService`: builds the host, maps the route, owns the channel, runs the consumer loop; awaits both on shutdown. |
| `FuelUsageRequestGate` | The pure decisions above (steps 1–5, 8): takes `(IReadOnlyDictionary<string, StringValues> query, string? authorization, string? rawQuery, string path, string? remoteIp, bool maintenance)` and returns a status + optional `TorqueSample`. No ASP.NET types, so the whole matrix is unit-testable. |
| `TorqueSampleParser` | Pure: query dictionary → `TorqueSample?`. |
| `TorqueSample` | Record: `Version`, `SessionId`, `DeviceId`, `TimestampUtc`, `Email`, `ProfileName`, `Values` (`IReadOnlyDictionary<string, double>`). |
| `FuelUsageIngestionStatus` (+ `IFuelUsageIngestionStatus`) | Singleton in-memory counters and endpoint state; `Describe()` renders the `!health` row (the `IMcpEndpointStatus` shape). |

- **Parser rules** (FR-206): `time` is `long` epoch milliseconds → `DateTimeOffset.FromUnixTimeMilliseconds`, rejected outside 1970–2100; `session` wins over `id` as the drive key, and a sample needs one of them plus a usable `time`. `v`, `eml` (≤ 320 chars) and `profileName` (≤ 128) are kept verbatim, trimmed and length-capped by fixed constants — not configuration. Every key starting with `k` and at least two characters long is a PID: `double.TryParse` with `InvariantCulture` and `NumberStyles.Float`, then `double.IsFinite` (so `NaN`/`Infinity` are refusals, not values); an empty or unparsable value drops that one key, never the sample, and `0.0` is a real reading. A key repeated in one query resolves to `StringValues[^1]` (last wins). At most 128 PID keys per sample are carried — the surplus is dropped and counted — and no key set is ever validated against a list: the app's PIDs are member-defined. `userUnit*`, `defaultUnit*`, `profile*` and any other non-`k` key are ignored.
- **Uploaded bodies** (FR-212): accepted and thrown away. The endpoint streams `Request.Body` through a fixed 8 KB buffer, counting bytes to `MaxBodyBytes` and keeping none of it — no `IFormFile` binding, no multipart or form parsing, no `Content-Type` or filename read, no temp file, no database row, nothing in a log line. Kestrel's `MaxRequestBodySize` is set to the same cap so the framework stops an oversized body at the door; the resulting `BadHttpRequestException` (413) is mapped to the documented `413` and counted as a refusal. A body is discarded *before* the ack, so the app sees the response only once its upload has been consumed — which is what makes a plain `curl -F file=@log.csv` a meaningful reachability test. This is deliberately transport-only acceptance: whether a CSV is ever parsed belongs to the second half, and until then the bytes have nowhere to go.
- **Handoff** (FR-207): `Channel.CreateBounded<TorqueSample>(new BoundedChannelOptions(QueueCapacity) { FullMode = BoundedChannelFullMode.Wait })` driven by `TryWrite` only — `Wait` never applies because the request thread never awaits; a `false` return is a drop. The ack is written with `context.Response.WriteAsync("OK!")` before the `TryWrite`, so FR-203's ordering holds literally and the app is never held open by anything the consumer does. The consumer is `await foreach (… ReadAllAsync(stoppingToken))` → counters + one log event; that loop body is the single replacement point when trip accumulation lands, and no interface is introduced for it now.
- **Health and logs** (FR-208): the `!health` row is `disabled (<reason>)` or `listening at <uri><path>` plus `accepted N · rejected N · dropped N · bodies N (X KiB) · last <UTC> · session <id> · PIDs <names>`; reasons mirror `McpServerService`'s strings (`FuelUsageMonitor:Enabled is false`, `… is true but no FuelUsageMonitor:UploadToken is configured`). Including the PID **key names** is why the transfer is legible at all: the requester's fuel key is a member-chosen `kff…`, so the first useful thing an operator sees is which keys actually arrive. One `Information` line on start, one `Debug` event per accepted sample (byte count, PID count, key names), one `Debug` line per minute aggregating refusals and drops. A Torque URL carries live GPS coordinates and an email address, so no `eml`, PID value or coordinate ever reaches a log line or the health row — the row shows a session id, never a position.
- **Refusals and failure** (FR-209): the gate never throws; a handler exception is caught, answered `500` and logged `Debug` without the query. Nothing here counts toward the watchdog or `!health`'s bot-health fields — inbound garbage is external input, not degradation. A failure to start the host logs critical and leaves the gateway running (the MCP host's rule); maintenance mode answers `503` throughout so a restore is never polluted by queued telemetry.
- **Hosting** — the second Kestrel host is deliberate, mirroring `McpServerService`: the MCP surface is separately opt-in with its own key, listen address, route and middleware, so one shared host would need a contributor registry for two consumers — the §3.20 lesson about building the general pipeline before a second consumer needs it. What is shared stays shared: the constant-time check moves out of `Mcp/McpBearerAuthentication.cs` to `Connections/Http/BearerAuthentication.cs` and both hosts call it (one comparison, no copy), as do the status/reason-string and `!health` patterns. `MaxRequestLineSize` is set to `MaxQueryBytes + ListenPath.Length + 128` so the gate's own `414` is authoritative and the framework limit never fires first; the body is never read (default `MaxRequestBodySize`), and Kestrel drains whatever arrives.
- **Config** (`FuelUsageMonitor:*`; absent/invalid → default, parsed once into `FuelUsageMonitorSettings`):

| Key | Default | Meaning |
|---|---|---|
| `Enabled` | false | Master switch; active only together with a token (FR-201). |
| `ListenUri` | `http://0.0.0.0:2526` | Kestrel address of the ingestion host (§5). |
| `ListenPath` | `/fuel/upload` | Route the phone app is pointed at; it appends its own query string. |
| `UploadToken` | — (required when enabled) | Bearer secret the app sends; `FUELUSAGEMONITOR_UPLOAD_TOKEN` in compose (NFR-4). |
| `PathSecret` | empty | Optional trailing path segment for plain-HTTP/VPN deployments; empty = unused (FR-204). |
| `MaxUploadsPerMinute` | 120 | Per remote address, in-memory fixed minute window; below 1 → default. |
| `MaxQueryBytes` | 8192 | Raw (undecoded) query-string cap; below 128 → default. |
| `MaxBodyBytes` | 8388608 (8 MB) | Discard cap for an arriving body (FR-212); past it `413`; below 1024 → default. Kestrel's `MaxRequestBodySize` follows it. |
| `QueueCapacity` | 1000 | Bounded handoff capacity; below 1 → default. |

- **Plumbing** (§2.1): `Program.cs` registers `FuelUsageMonitorSettings.FromConfiguration`, `FuelUsageIngestionStatus` + `IFuelUsageIngestionStatus`, `AddHostedService<FuelUsageIngestionService>`; `ConfigurationValidator` gains the enabled-without-token failure (critical log, non-zero exit — the `Mcp:ApiKey` rule); `HealthReport` takes the optional `IFuelUsageIngestionStatus` and defaults the field to `not configured`, so the existing health tests stay green and the watchdog reads nothing new. No gateway intents, no database entity, no migration, and `!health` is the only command surface this phase touches.

Tests: `BotTests/TestFuelUsageMonitor.cs` — the gate matrix (each status, the check order, maintenance, a `PathSecret` match and near-miss), parser boundaries (`v`/`session`/`id`/`time`/`eml`/`profileName`, last-occurrence-wins duplicates, unseen PID keys, unparsable and `NaN` values dropped per key, `0.0` kept, epoch-ms conversion and out-of-range rejection, the 128-key cap, ignored `unit`/`profile` keys), body handling (a multipart upload acknowledged and discarded with no temp file or database write, a CSV body with no query string acking as not-a-sample, a body beside a real sample changing nothing, over-cap `413`, the discarded byte total), the ack ordering and the drop path over a capacity-1 channel, the rate window over `FakeTimeProvider`, `!health` row formatting (active, disabled reasons, counters after a burst), and a loopback smoke run over `FuelUsageWebHost` on `http://127.0.0.1:0` (GET/POST parity, an ignored body, `401`/`404`/`414`/`429`/`503`, exact `OK!` bytes, and that nothing is persisted). `FuelUsageWebHost` is production code — the hosted service starts the app through it — so the smoke test exercises the real pipeline rather than an `Microsoft.AspNetCore.Mvc.Testing` copy of it, and `BotTests` needs no new package.

### 3.25 Emoji reaction highscores — tracked emojis, new-highscore announcements, permanent board

FR-215–FR-227 in §2.30. Code in `HambotV2/ReactionHighscores/` + `Commands/ReactionHighscoreCommands/`. Delimitation from the planned hall-of-fame digest: that one digests the best *messages* on a schedule; this keeps a per-emoji *highscore board*, announces a new highscore at the moment it happens, and maintains a permanent post. When both get built, one reaction intake feeds both — the shared part ends at the gated event stream below.

The §3.1 intent list includes `GuildMessageReactions` (explicit, minimal-intent rule; unprivileged — no portal toggle, C-3 unaffected), and `DiscordClient` attaches the intake like `EmbedLinkRepostService.Attach(_client)` (§3.23). The Discord access goes through the narrow `IReactionHighscoreGateway` seam (message resolution cache-first with one bounded REST fetch, channel/user lookup, guild-emoji validation, message-exists check), so tests run without a live gateway.

```
guild message ──ReactionAdded / ReactionRemoved──► ReactionHighscoreService (attached, not hosted)
                                                         │
                              gate, no write unless: emoji ∈ TrackedReactionEmoji(guild) or its alias group (FR-217/230)
                                                   message ∉ ExcludedReactionMessage(guild)     (FR-220)
                                                   reactor is human · reactor ≠ author (FR-229) — bot-authored messages score like any other
                                                   (DMs ignored; uncached message → one bounded REST fetch, failure drops the event — FR-216)
                                                         │
                              every tracked-emoji event → reconcile: read the message's current reactors (bounded paged REST
                              per group emoji) and replace the (message, group) rows — missed events (offline / pre-feature) self-heal
                                                         │
                              live score = COUNT(DISTINCT ReactorId) over the group's current rows (canonical + alias keys), all-time (FR-219/230)
                              — one reactor = one vote per (message, group), however many of the group's emojis they used;
                              removing one of them keeps the vote while another of the group remains
                              peak = max live score ever observed for (guild, emoji group, message) — ReactionHighscore.PeakScore;
                              if the reconciled current count is higher than the peak, that is a new highscore;
                              never decreases (removals lower only the live score)
                              EVERY display (announcement, on-demand board, permanent board) shows peaks, never live counts
                                                         │
                              peak strictly > incumbent leader's peak for (guild, emoji)? ──yes──► announcement (FR-221) — one post per
                                (guild, emoji, message): no post yet → create it, store AnnouncementPostId (FR-226);
                                tie keeps incumbent · no leader yet = inaugural highscore.
                                peak rises on a message with a post → EDIT that post in place (new peak), never repost;
                                removal → never creates or edits it.
                                                         │                into GuildSetting.ReactionHighscoreChannelId:
                                                         │                emoji · peak · jump link · author as plain text,
                                                         │                AllowedMentions.None; channel off/unset → no post, no error
                                                         ▼
                              every tracked-emoji ReactionAdded/ReactionRemoved + every admin change → board dirty → re-render
                              permanent post (if ReactionHighscoreBoardChannelId set, FR-224):
                                create once (store ReactionHighscoreBoardMessageId), then edit in place;
                                ranks and displays by peak, like !reactionhighscores; re-create once if deleted
                                (on the next event — there is no timed refresh).
                              Edit throttle with deferral (all bot-maintained posts: board + announcements):
                                ≤ 1 edit / PostEditMinIntervalSeconds — an edit due inside the interval is deferred to
                                lastEdit + PostEditMinIntervalSeconds (TimeProvider-scheduled) and all changes meanwhile
                                combine into that single deferred edit (coalesced); identical content → skip
```

- **Per-guild uniqueness** (FR-228, mirroring FR-42 for quotes): all four tables are keyed by `GuildId`, the announcement/board channels are columns of the per-guild `GuildSetting` row, the intake resolves the guild from the reacted-to message's channel, and every command reads/writes only the invoking guild's rows (`context.GuildId`) — nothing is visible, scoreable, or removable in another guild.
- **Entities** (migrations `AddReactionHighscores` + `AddTrackedReactionEmojiAliases`, §3.4): `TrackedReactionEmoji` key `(GuildId, EmojiKey)` — the canonical emoji of a group: the unicode emoji string, or a custom emoji's mention form `<:name:id>` of any server (`ReactionEmojiKey`: the key doubles as the display form) · `TrackedReactionEmojiAlias` key `(GuildId, AliasKey)` + `GroupKey` — an alias grouped under a canonical emoji (FR-230); score rows keep the raw reacted key, the live score spans the whole group, and peak rows use the canonical key; the displayed emoji is the canonical key when it renders in the posting guild (unicode, or that guild's custom emoji), else the first alias that does (`ResolveDisplayEmoji`, via `IReactionHighscoreGateway.IsGuildEmoji`) · `ExcludedReactionMessage` key `(GuildId, MessageId)` · `ReactionScore` key `(GuildId, MessageId, EmojiKey, ReactorId)` with `ChannelId`, `AuthorId` — the announcement and the board need channel + author without re-fetching from Discord, so they ride on the row; rows of excluded messages are retained and suppressed at read · `ReactionHighscore` key `(GuildId, EmojiKey, MessageId)` with `PeakScore` + nullable `AnnouncementPostId` — the per-message peak that every display shows (never decreases; live counts are internal only); `AnnouncementPostId` is set on the message's first lead, so later new peaks edit that one post in place instead of reposting — never reposted or deleted (dethroned posts stay as the record of former leaders). `GuildSetting` gains nullable `ReactionHighscoreChannelId`, `ReactionHighscoreBoardChannelId`, `ReactionHighscoreBoardMessageId` (single upsert path). No message content is stored anywhere — ids and the emoji key only; the jump link (`https://discord.com/channels/<guildId>/<channelId>/<messageId>`) is computed at render time by `ReactionHighscoreBoard`, which also renders the announcement and board lines (author resolved via the seam as `nickname (username)` when the guild has a nickname for them, else the username — cache first, one bounded REST fetch on a miss — sent with `AllowedMentions.None`).
- **Commands** (`Commands/ReactionHighscoreCommands/`, registered through the chain; guild-only, decline in DMs):

| Command | Tier | Slash | Behavior |
|---|---|---|---|
| `reactionhighscores [emoji] [top N]` | 0 | no (community-facing) | On-demand board ranked by peak in the invoking channel (FR-222). |
| `reactiontrack <emoji> [<alias>]` | 2 | yes | Track a new emoji, or group `<alias>` under a tracked one (FR-230); cap `MaxTrackedEmojisPerGuild` for groups and per-group aliases; format-only emoji validation — foreign custom emojis allowed (FR-217/223). |
| `reactionuntrack <emoji>` | 2 | yes | Remove a tracked emoji with its aliases, or a single alias (FR-230/223). |
| `reactiontracklist` / `reactiontrackclear` | 2 | yes | List the groups with their aliases / clear everything (FR-223). |
| `reactionhighscoreignore <message-id|list|clear>` | 2 | yes | Excluded-message set; cap `MaxExcludedMessagesPerGuild`; suppression, not deletion (FR-220). |
| `reactionhighscorechannel <#channel|off>` | 2 | yes | Announcement channel (FR-221/223). |
| `reactionhighscoreboard <#channel|off>` | 2 | yes | Permanent-post channel (FR-224); setting it creates the post once, switching to a different channel posts a fresh board there, `off` leaves the existing post untouched. |

- **DI** — `ReactionHighscoresSettings` record parsed once from `ReactionHighscores:*` (the `LinkFixSettings` shape, §4); `IReactionHighscoreGateway` + `DiscordReactionHighscoreGateway` over the shared client; `ReactionHighscoreService` attached by `DiscordClient` (intake handlers + scoring/trigger/posting; fresh-scoped `IDatabaseContext` per event, the per-message pattern); deferred edits are scheduled via the injected `TimeProvider`. All types `internal`.
- **Config** — the §4 row; compose `REACTIONHIGHSCORES_*` → `ReactionHighscores__*`; absent/invalid → defaults. The channels and the tracked/excluded sets are runtime state (the commands above), never configuration.
- **Failure semantics** — intake and posting failures are logged (ids + outcome, never content) and swallowed: never thrown into the gateway, never watchdog failures, no hot retries; the next event re-attempts the post (FR-227). A deleted bot-maintained post (`UnknownMessage` on edit) is re-created once and the new id stored.

Tests: `TestReactionHighscores.cs` per NFR-38 — fake gateway seam over InMemory + `FakeTimeProvider`: intake gating (untracked emoji, bot reactors, the author's own reaction (FR-229), excluded messages, cache-miss fetch failure; bot-authored messages score like any other), per-event reconcile against the current reactor list (missed/offline reactions self-heal; the current total becomes the peak when it exceeds it) incl. distinct-reactor counting and alias grouping (FR-230), peak semantics (removals never lower it), the trigger boundaries (inaugural post, new leader gets its own single post, peak tie keeps the incumbent, same-message new peak edits in place — deferred past `PostEditMinInterval` and coalesced — never reposts, removal never posts/edits, channel off → no post), the track/untrack/list/clear commands incl. grouping, caps/validation/DM declines/tiers, exclusion suppress and restore, on-demand and permanent board rendering ranked by peak, the permanent post lifecycle (created once on channel set, edited in place, identical content skipped, re-created once when deleted on the next event, untouched while off), config defaults, and no-content logging.

### 3.26 Personal assist — per-user AI assistant in Discord DMs

FR-231–FR-252 in §2.31. Code in `HambotV2/Llm/AssistService.cs` + `HambotV2/Llm/IAssistGateway.cs` + `HambotV2/Llm/AssistSettings.cs` + `HambotV2/Llm/WatchUrlSafety.cs` + `HambotV2/Llm/IAssistConnectorClient.cs` + `HambotV2/Llm/LlmMessageContentDescriber.cs` + `Commands/AssistCommands/`. The bot becomes a per-user personal AI assistant reachable in DMs — owner-gated access, deterministic replies, persistent per-user memory, proactive watch tasks, daily digest, and privacy controls. Builds on the §3.12 foundation toolkit with a new `LlmSurface.Assist`.

```
DM message ──► AssistService (hosted, Attach() on MessageReceived)
                   │
                   ├── not a DM channel → ignore (guild messages are §3.21 territory)
                   ├── bot/webhook author → ignore
                   ├── not in AssistAllowedUser → ignore (FR-231)
                   ├── AssistUserSetting.Enabled != true → ignore (FR-231)
                   ├── starts with command identifier → ignore (pipeline's, FR-232)
                   │
                   ▼ per-user SemaphoreSlim (serialization, FR-245)
                   │
                   ├── persist user message as AssistMessage (FR-233)
                   ├── resolve persona: AssistUserSetting.Persona → global chain (FR-236)
                   ├── build context: recent AssistMessage rows (newest-first, capped) + AssistMemory rows (FR-233/235)
                   ├── cross-guild opt-in → mutual-guild messages embedded as untrusted context (FR-251)
                   ├── LlmPromptBuilder (Surface.Assist: 1:1 personal-assistant block, FR-234)
                   ├── ILlmGate.ChatAsync(LlmSurface.Assist) — kill switch + daily budget (FR-234)
                   ├── LlmOutputValidator.TryValidateChannelMessage (≤ 2000, FR-234)
                   ├── [COMMAND:] markers executed via IVirtualCommandRunner (FR-249);
                   │     [CONNECTOR:] markers via IAssistConnectorClient, per-user opt-in (FR-252),
                   │     owner-disabled tools refused (FR-243)
                   ├── expanded reply trimmed to ≤ 2000 (FR-234)
                   ├── persist assistant reply as AssistMessage (FR-233)
                   └── SendMessageAsync(AllowedMentions.None)

Periodic job (PeriodicJobHost, every Llm:Assist:SummarizationIntervalMinutes):
  └── per enabled user (same per-user SemaphoreSlim as DM runs, fresh scope, failure-isolated):
        ├── SummarizeMemoriesAsync — ≥10 new messages → one LLM call
        │     extracts key: value lines → upsert AssistMemory rows (FR-235)
        ├── CheckWatchTasksAsync — due "watch" tasks re-fetch their URL; the target must be a
        │     public address (WatchUrlSafety, checked per redirect hop via DownloadTextValidatedAsync),
        │     compare SHA-256 hash, DM on change (FR-237)
        ├── ProcessFollowupTasksAsync — one-shot "followup" tasks DM a nudge, then complete (FR-237)
        ├── MaybeSendDigestAsync — first tick at/after the user's UTC hour, if opted in:
        │     reminders + watch tasks + one memory → DM, then persist (FR-238)
        └── TrimMessageHistoryAsync — oldest AssistMessage rows beyond MessageRetention removed (FR-233)
```

- **Access control** (FR-231): `AssistAllowedUser` keyed by `DiscordId` (global, not guild-scoped — the assist is a 1:1 DM relationship). `!assistallow`/`!assistrevoke` are tier 4 (bot owner), DM-usable. `!assist on|off` is tier 0, DM-usable; non-allowed users get a refusal. Revoking sets `AssistUserSetting.Enabled = false` immediately; memory and history are retained.
- **Entities** (migrations `AddPersonalAssist` + `AddAssistConnectorToolToggles`, §3.4): `AssistAllowedUser` key `DiscordId` + `GrantedByDiscordId`, `GrantedAtUtc` · `AssistUserSetting` key `DiscordId` + `Enabled`, `Persona`, `ReadOnly`, `DailyDigestEnabled`, `DailyDigestHourUtc`, `MemoryExclusions`, `CrossGuildAware`, `ConnectorsEnabled` · `AssistMessage` key `Id` (identity) + index `(DiscordId, TimestampUtc)`, with `Role`, `Content`, `DiscordMessageId`, `FeedbackSignal` · `AssistMemory` key `(DiscordId, Key)` + `Value`, `UpdatedAtUtc` · `AssistWatchTask` key `Id` + index `DiscordId`, with `Description`, `Kind` (`watch`/`followup`), `WatchUrl`, `LastContentHash`, `CheckIntervalMinutes`, `CreatedAtUtc`, `LastCheckedAtUtc`, `CompletedAtUtc` · `AssistConnector` key `Name` + `Url`, `TokenSecretKey`, `DisabledTools` (comma-separated tool names the owner disabled, case-insensitive; null = all allowed), `CreatedAtUtc`.
- **Commands** (`Commands/AssistCommands/`, registered through `RegisterAssistCommands` in the chain):

| Command | Tier | DM | Behavior |
|---|---|---|---|
| `assistallow <user>` | 4 | yes | Grant assist access (FR-231). |
| `assistrevoke <user>` | 4 | yes | Revoke access; disables immediately, retains data (FR-231). |
| `assist [on\|off\|status\|this <desc>\|crossguild on\|off\|connectors on\|off]` | 0 | yes | Opt-in/out; non-allowed get a refusal (FR-231/232). `this` delegates a followup task (FR-237); `crossguild`/`connectors` are per-user opt-ins (FR-251/252). |
| `assistmemory [list\|forget <key>\|clear]` | 0 | yes | User control over remembered facts (FR-235). |
| `assistpersona [clear\|<text>]` | 0 | yes | Per-user persona override (FR-236). |
| `assistreadonly [on\|off]` | 0 | yes | Read-only mode — converse, no actions (FR-240). |
| `assistdigest [on [hour]\|off]` | 0 | yes | Daily digest opt-in (FR-238). |
| `assistwatch [list\|add <desc> [url]\|remove <id>]` | 0 | yes | Proactive watch tasks (FR-237). |
| `assistexport` | 0 | yes | JSON export of all assist data (FR-241). |
| `assistdelete confirm` | 0 | yes | Purge all assist data; grant retained (FR-242). |
| `assistconnector [list\|add <name> <url> [token]\|remove <name>\|tools <name>\|enable <name> <tool>\|disable <name> <tool>]` | 4 | yes | External MCP connectors; tokens as secrets; per-tool enable/disable (`tools` lists the server's tools with their state) (FR-243). |

- **DI** — `AssistSettings` record parsed once from `Llm:Assist:*`; `IAssistGateway` + `DiscordAssistGateway` over the shared client (message subscription, DM channel resolution, mutual-guild message collection); `AssistService` hosted + attached by `DiscordClient`; per-user `SemaphoreSlim` locks in a `ConcurrentDictionary`. All types `internal`.
- **Connector client** (FR-252) — `IAssistConnectorClient` + `HttpAssistConnectorClient`: JSON-RPC 2.0 over the MCP streamable HTTP transport — `initialize` keeps the server-issued `Mcp-Session-Id` and echoes it, `notifications/initialized` is sent before other requests, then `tools/list` / `tools/call`; the bearer token comes from `BotSetting` secrets. Sessions are cached per connector, invalidated on connector removal, and re-initialized once with a single retry on an expired-session 404. Marker execution refuses unknown connectors and owner-disabled tools (FR-243) with a refusal note, never a call. Attachment description (FR-239) lives in the shared static `LlmMessageContentDescriber` so every LLM surface reuses it.
- **Config** — `Llm:Assist:ContextMessages` (20) · `Llm:Assist:MaxContextCharacters` (8000) · `Llm:Assist:SummarizationIntervalMinutes` (360) · `Llm:Assist:DigestHourUtc` (8, validated 0-23) · `Llm:Assist:WatchCheckIntervalMinutes` (60, applied to new watch tasks) · `Llm:Assist:MaxWatchPageBytes` (1048576) · `Llm:Assist:MessageRetention` (500) · `Llm:Assist:Model` (null = inherit global chain). Absent/invalid → defaults.
- **Trust boundaries** — DM content is untrusted input: embedded only as a data-marked user message in the prompt (the §3.12 trust rules), never in the system prompt, never executed as instructions. Raw DM content is persisted only as the conversation record (`AssistMessage`); LLM-derived summaries (`AssistMemory`) are the FR-159 exception. Secrets are never prompt content. Two untrusted-input paths get explicit guards: watch URLs (tier-0 input) must resolve to public addresses — `WatchUrlSafety` refuses loopback/link-local/private/reserved targets at creation and at every fetch, and `DownloadTextValidatedAsync` re-checks each redirect hop. Known limitation: the guard resolves the host for validation and `HttpClient` resolves it again at connect time, so a DNS-rebinding name (short TTL, public answer for the check, private for the connection) can still reach an internal address — closing it requires pinning the validated address at connect time (`SocketsHttpHandler.ConnectCallback`), which the shared downloader does not do; connector invocation is reachable from DM content through model-emitted `[CONNECTOR:]` markers (the model reads untrusted DM text, the connector registry and its bearer token are global), so it is gated per user behind `!assist connectors on` (`AssistUserSetting.ConnectorsEnabled`, default off), suppressed entirely in read-only mode, and further bounded per connector by the owner's per-tool disables (`AssistConnector.DisabledTools`, FR-243) — a disabled tool's marker is refused, never invoked. Cross-guild messages are embedded as untrusted context data, never system-prompt text.
- **Failure semantics** (FR-245) — gate-blocked, LLM error, invalid output, and send failures are logged without content and swallowed; never thrown into the gateway, never hot-retried; the next message re-attempts. A per-user semaphore serializes runs so concurrent DMs never interleave; the periodic job takes the same lock per user, works in a fresh scope per user, and isolates per-user failures so one user's error never aborts the tick. Marker-expanded replies are trimmed to the 2000-char channel limit so expansion cannot break the send. Periodic LLM calls share the global daily budget (the gate refuses when exhausted).

Tests: `TestAssist.cs` — fake `ILlmClient`, `FakeTimeProvider`, InMemory, mocked `IAssistGateway`: access control (non-allowed ignored, allowed-but-not-opted-in ignored, guild messages ignored, command-prefixed ignored), deterministic replies (every message answered, user+assistant persisted), inline attachment description (image vs. file, content never read), memory injection into the prompt, per-user persona override, kill-switch blocking, invalid-output rejection, correction detection (phrase marks negative, ordinary opener does not), command/connector marker execution incl. the per-user connector opt-in, the owner-disabled-tool refusal, and the post-expansion trim, cross-guild context embedding, the periodic job (summarization, watch change DM, private-URL skip, digest timing, followup reach-out, retention trim), and the commands (allow/revoke/on/refusal/memory list/forget/delete confirm+no-confirm/watch add+private-refusal+list+remove/digest hour validation/export file/connector scheme+roundtrip+per-tool enable/disable+tools list). `TestAssistHttp.cs` — in-process HttpListener integration tests pinning the MCP session flow (session-id echo, initialized ordering, single initialize, initialized-flag short-circuit when the server issues no session id, re-initialize + single retry on an expired-session 404, no further requests after an initialize error, invalidation forcing re-initialize), multi-line SSE parsing, error objects without a message, and the downloader's per-hop redirect validation.

## 4. Configuration

| Area | Keys (defaults) | Notes |
|---|---|---|
| Core (`appsettings.json`, committed) | `BotConfiguration:BotName`, `LogFormat`, `CommandIdentifier` (`!`), `CooldownSecondsByTier` (missing tiers default 3 s; `0` disables; invalid = absent), `Serilog` (console + daily `logs/` file), optional `Presence`/`Bio` (§3.10) | Required keys validated at startup (`ConfigurationValidator`); missing → critical log + non-zero exit. |
| Secrets (`HambotV2/appsecrets.json`, gitignored) | `Secrets:BotToken`, `ConnectionStrings:DefaultConnection`, optional `Mcp` and `Llm` (`Llm:ApiKey`, §3.12) | Env vars take precedence (re-added after the file); the file is `.dockerignore`d, so images are secret-free. |
| Permissions | `Permissions:BotOwnerDiscordId` (`BOT_OWNER_DISCORD_ID`) | Optional; tier 4 in every guild. |
| MCP (§3.11) | `Mcp:Enabled` (false), `Mcp:ListenUri` (`http://0.0.0.0:2525`), `Mcp:ApiKey` (required when enabled) | Compose: `MCP_ENABLED`/`MCP_API_KEY`/`MCP_LISTEN_URI`, port loopback-only. |
| Watchdog / notifications (§3.13) | `Watchdog:CheckIntervalMinutes` (5), `GatewayDownAlertMinutes` (10), `ReAlertMinutes` (60); `Notifications:ChannelId`, `MaxPostsPerMinute` (5) | Compose: `WATCHDOG_*`, `NOTIFY_CHANNEL_ID`. |
| Reminders (§3.14) | `Reminders:MinRecurrenceMinutes` (10), `MaxRecurring` (5; `0` disables `every`) | Absent/invalid → defaults. |
| Quote of the day (§3.17) | `QuoteOfTheDay:MinIntervalMinutes` (1) | Deployment-level interval floor. |
| Slash surface (§3.15) | `SlashCommands:Enabled` (false) | Pagination buttons (§3.19) are always active. |
| Backups (§5.2) | `Backups:Directory` | In-bot backup commands only; scheduling itself is compose-side env (`BACKUP_INTERVAL` 24 h, `BACKUP_CHECK_INTERVAL` 60 s scheduler wakes, `BACKUP_RETENTION` 7, `BACKUP_TEST_INTERVAL` 30 d, `BACKUP_RCLONE_REMOTE` + S3 credentials). |
| LLM (§3.12) | All `Llm:*` keys — full settings table in §3.12 | Compose `.env`: `LLM_API_KEY`, `LLM_PERSONA`, `LLM_PRESENCE_UPDATES_ENABLED`, `LLM_PRESENCE_INTERVAL_MINUTES`, `LLM_CHAT_CONTEXT_MAX_MESSAGES`, `LLM_CHAT_CONTEXT_MAX_CHARACTERS`, `LLM_CHAT_CONTEXT_MAX_AGE_HOURS`, `LLM_BIO_UPDATES_ENABLED`, `LLM_BIO_INTERVAL_MINUTES`, `LLM_DAILY_REQUEST_BUDGET` (mapped to `Llm__*`; absent/invalid → defaults, absent key → features inactive). Runtime persona overrides (`!persona global`, `!persona server`) beat the `Llm:Persona` config seed; the chat-context opt-in and channel allowlist are runtime-only (`!llmcontext on`, `!llmchannels` per guild), not env. |
| Context pipeline **(planned)** (§3.20) | `Llm:Triggers:<Name>:Enabled` (true), `Llm:Collectors:<Name>:Enabled` (true); guild-scoped opt-ins and cadence bounds via `GuildSetting`/config | One key per registered trigger/collector name. |
| LLM chat participation (§3.21) | `Llm:Chat:*` — full tables in §3.21: `CheckIntervalMinutes` (15), the probabilities/boosts, activity window/burst, hard bounds, `ContextMessages` (5), `DefaultDailyReplyCap` (20) | Compose `.env`: `LLM_CHAT_*` mapped to `Llm__Chat__*`; absent/invalid → defaults. Per-guild opt-in/cap/keywords/knob-overrides are runtime-only (`!llmreply`, `!llmreplycap`, `!llmkeywords`, `!llmkeywordadd`, `!llmkeywordremove`, `!llmparticipation`), not env. |
| Link fix (§3.23) | `LinkFix:MaxLinksPerMessage` (5), `LinkFix:ChannelCooldownSeconds` (0 = disabled), `LinkFix:MaxMappings` (50), `LinkFix:RedditVideoProbe` (true), `LinkFix:VideoProbeTimeoutSeconds` (5), `LinkFix:VideoProbeCacheMinutes` (360), `LinkFix:SuppressOriginalEmbeds` (true) | Compose `.env`: `LINKFIX_MAX_LINKS_PER_MESSAGE`, `LINKFIX_CHANNEL_COOLDOWN_SECONDS`, `LINKFIX_MAX_MAPPINGS`, `LINKFIX_REDDIT_VIDEO_PROBE`, `LINKFIX_VIDEO_PROBE_TIMEOUT_SECONDS`, `LINKFIX_VIDEO_PROBE_CACHE_MINUTES`, `LINKFIX_SUPPRESS_ORIGINAL_EMBEDS` mapped to `LinkFix__*`; absent/invalid → defaults. The origin→mirror hosts are runtime state (`!linkfixmap`), never configuration. |
| Fuel usage monitor **(planned)** (§3.24) | `FuelUsageMonitor:Enabled` (false), `FuelUsageMonitor:ListenUri` (`http://0.0.0.0:2526`), `FuelUsageMonitor:ListenPath` (`/fuel/upload`), `FuelUsageMonitor:UploadToken` (required when enabled), `FuelUsageMonitor:PathSecret` (empty), `FuelUsageMonitor:MaxUploadsPerMinute` (120), `FuelUsageMonitor:MaxQueryBytes` (8192), `FuelUsageMonitor:MaxBodyBytes` (8388608), `FuelUsageMonitor:QueueCapacity` (1000) | Compose `.env`: `FUELUSAGEMONITOR_ENABLED`, `FUELUSAGEMONITOR_LISTEN_URI`, `FUELUSAGEMONITOR_LISTEN_PATH`, `FUELUSAGEMONITOR_UPLOAD_TOKEN`, `FUELUSAGEMONITOR_PATH_SECRET`, `FUELUSAGEMONITOR_MAX_UPLOADS_PER_MINUTE`, `FUELUSAGEMONITOR_MAX_QUERY_BYTES`, `FUELUSAGEMONITOR_MAX_BODY_BYTES`, `FUELUSAGEMONITOR_QUEUE_CAPACITY` mapped to `FuelUsageMonitor__*`; absent/invalid → defaults. The token is a secret (NFR-3/NFR-4) and the only auth for a public endpoint, so the URL the phone app is given must be https. |

| Reaction highscores (§3.25) | `MaxTrackedEmojisPerGuild` (20), `MaxExcludedMessagesPerGuild` (100), `TopCount` (10), `BoardTopCount` (5), `PostEditMinIntervalSeconds` (30) | Compose `.env`: `REACTIONHIGHSCORES_MAX_TRACKED_EMOJIS_PER_GUILD`, `REACTIONHIGHSCORES_MAX_EXCLUDED_MESSAGES_PER_GUILD`, `REACTIONHIGHSCORES_TOP_COUNT`, `REACTIONHIGHSCORES_BOARD_TOP_COUNT`, `REACTIONHIGHSCORES_POST_EDIT_MIN_INTERVAL_SECONDS` mapped to `ReactionHighscores__*`; absent/invalid → defaults. The announcement/board channels and the tracked/excluded sets are runtime state (`!reactionhighscorechannel`, `!reactionhighscoreboard`, `!reactiontrack`, `!reactionhighscoreignore`), never configuration. The tracked/excluded sets and their aliases are runtime state (`!reactiontrack`, `!reactionuntrack`, `!reactiontracklist`, `!reactiontrackclear`, `!reactionhighscoreignore`, `!reactionhighscorechannel`, `!reactionhighscoreboard`), never configuration. |
| Personal assist (§3.26) | `Llm:Assist:Model` (null = inherit), `Llm:Assist:ContextMessages` (20), `Llm:Assist:MaxContextCharacters` (8000), `Llm:Assist:SummarizationIntervalMinutes` (360), `Llm:Assist:DigestHourUtc` (8), `Llm:Assist:WatchCheckIntervalMinutes` (60), `Llm:Assist:MaxWatchPageBytes` (1048576), `Llm:Assist:MessageRetention` (500) | Absent/invalid → defaults. The allow-list, opt-ins, persona, memories, watch tasks, and connector registrations with their per-tool states are runtime state (the `!assist*` commands), never configuration. Connector tokens are secrets (`BotSetting` keys). |

## 5. Deployment

Containerized via `HambotV2/Dockerfile` (multi-stage .NET 10 build → runtime-only image on the ASP.NET Core base — required by the in-process MCP endpoint — plus `postgresql-client-17` for the in-bot backup commands; `curl`, needed only to fetch the PGDG key, is purged in the same layer, so the runtime image carries no HTTP client). Build context is the repo root; the image is secret-free.

```
┌─ docker-compose.yml ──────────────────────────────────────────────────────┐
│ db      postgres:17, healthcheck, db-data volume                          │
│ bot     waits for db healthy; env secrets from .env; MCP port published   │
│         loopback-only; mounts the shared backups volume                   │
│ backup  sidecar (scripts/backup/: postgres:17-alpine + rclone) on the     │
│         backups volume (chmod 1777) → writes dumps + .backup-status       │
└───────────────────────────────────────────────────────────────────────────┘
        cp .env.example .env   # DISCORD_BOT_TOKEN, POSTGRES_PASSWORD
        docker compose up -d --build
```

Startup order: **config validation → migrations → gateway login**; any failure is a critical log line and non-zero exit. Compose defaults the connection string to the `db` service (`host.docker.internal` for plain containers).

The Torque upload port (§3.24) is the second published port and the only one deliberately *not* loopback-only: phones on mobile data must reach it, so the operator publishes it through the TLS reverse proxy — Torque sends its bearer token only to an `https://` URL, which makes TLS a functional requirement rather than a hardening choice — or keeps it VPN-only over plain HTTP (`FuelUsageMonitor:PathSecret` then carries the secret). `FUELUSAGEMONITOR_*` comes from the server's `.env`; the endpoint stays off unless a token is supplied.

### 5.1 CI/CD pipeline — Jenkins auto-deploy

```
push ──► Jenkinsfile: Build (Release, warnings as errors) ──► Test (dotnet test, TRX archived)
                                                            ──► tag v<major.minor.patch>? ──no──► stop (never deploy)
                                                                 │ yes
                                                                 ▼
                              Deploy: SSH to server → scripts/deploy.sh:
                              snapshot running image (rollback point) → pull base images, build new
                              image before touching containers → swap only changed containers (secrets
                              only from the server's gitignored .env) → poll startup lines ("Database
                              migrations applied successfully", "Discord gateway connection established.",
                              "Bot version: <expected>") → rollback + non-zero exit if absent; else prune
                              dangling images, write .deploy-info
```

One-time server prep: `hambot-deploy` user in the docker group, clone at `/opt/hambotv2`, `.env` filled there (the pipeline never touches it), SSH key credential in Jenkins (`DEPLOY_HOST/USER/DIR/CREDENTIAL`, SSH Agent plugin). Full guide: [`jenkins-cicd.md`](jenkins-cicd.md).

### 5.2 Database backups

**Sidecar loop** (`scripts/backup/run-backup.sh`): a scheduler that wakes every `BACKUP_CHECK_INTERVAL` (default 60 s) and runs whatever is due. A backup pass — `pg_dump -Fc` → `backups` volume → validate (`pg_restore --list` + size floor; invalid dump deleted, counts for nothing) → prune beyond retention (only after a good dump) → rclone offsite push when configured (failed push is logged, harmless) → write `.backup-status` — runs when `BACKUP_INTERVAL` (default 24 h) has elapsed since the last attempt, with the first pass immediate on startup. The restore-test due check runs on **every wake, independent of the backup schedule**: every `BACKUP_TEST_INTERVAL` (default monthly, and immediately on a fresh deployment) the newest dump is restored into a scratch database, verified, dropped, and recorded. Backup and restore test execute sequentially in the single loop, never concurrently, and a due restore test starts within one check interval — well inside the watchdog's restore-test grace window (§3.13), so a sidecar restart can no longer sleep through a due test. Runs even while the bot is down; credentials only from `.env`.

**Restore** — `scripts/restore-backup.sh <dump-file>` is authoritative: stop bot → recreate database → `pg_restore` → restart → verify startup lines.

**In-bot commands** (`Commands/BackupCommands/`, all tier 4, DM-usable; runtime image carries pg tools): `!backup` (on-demand dump + name/size reply), `!backups` (newest first, ≤ 10), `!restorebackup <name>` → confirm. `ProcessBackupManager` (behind `IBackupManager`) converts the Npgsql connection string to a `postgresql://` URI. A restore enters **maintenance mode** (FR-98): a singleton flag that declines every other command (and MCP `run_command`) and pauses the delivery engine and quote-of-the-day loop so nothing is marked failed; pooled connections cleared before, guild-settings cache invalidated after.

### 5.3 Weekly dependency security scan

`Jenkinsfile.security` — separate scheduled job (cron `0 4 * * 0`), deliberately not the main job and holding **no credentials**, so a scan can never reach production:

```
Build (warnings as errors, no tests) ──► SBOM (pinned dotnet CycloneDX per project + pinned jq)
  ──► Image (docker build --pull + docker save the deployment image — never pushed or started)
  ──► Scan (Trivy over SBOMs + saved tarball, JSON, --exit-code 0: findings never fail a stage;
       tool/DB failures fail the build)
  ──► Report (jq severity summary + fixable/awaiting-upstream split; HIGH/CRITICAL in the
       deployed tree — HambotV2 SBOM + image, BotTests excluded — mark the build UNSTABLE,
       never FAILED); artifacts under security/ archived (~26 builds)
```

Base images are pulled in both builds — the scan's `docker build --pull` and the deploy's `docker compose build --pull` (§5.1): a base layer cached on the agent or server would otherwise keep the report pinned to a runtime/OS patch the registry already replaced (a stale `aspnet:10.0` layer reported 10.0.14 while 10.0.15 was available). Findings split on `FixedVersion`: one with a published fix clears on the next build once installed; one without (e.g. Ubuntu `noble` packages that have no security-pocket update yet) is accepted risk — listed, never hidden behind an ignore file — until upstream ships it.

The Jenkins container needs the host Docker socket + CLI mounted for the Image stage (same accepted trade-off as §5.1).

### 5.4 Automated fix PRs for CRITICAL scan findings

`Jenkinsfile.security-fix` — a third job, fired by an `upstream` trigger every time the §5.3 scan job completes (threshold UNSTABLE: SUCCESS and UNSTABLE fire, FAILURE/ABORTED do not — a broken scan never produces a PR), on any agent with the .NET 10 SDK installed (same `/opt/dotnet10` install as §5.1/§5.3; pinned jq + gh go into the workspace, no Docker and no extra image needed — unlike §5.3 it never builds a container image). It holds only a GitHub PAT (contents + pull requests write): never deploy or bot credentials, never merges, never touches the running stack.

```
Checkout security/autofix-criticals from origin/master
  → copyArtifacts(lastWithArtifacts) from the §5.3 job  (lastWithArtifacts, not lastSuccessful:
     the scan is UNSTABLE exactly when findings exist)
  → pinned jq + gh installed into the workspace
  → scripts/security/autofix-criticals.sh: CRITICAL findings only; every direct PackageReference
     whose package has a published FixedVersion is bumped to the highest fixed version within the
     installed major (a cross-major fix is a breaking-change decision, left for a human)
  → dotnet build + test on the patched tree (red = no PR)
  → git push --force-with-lease (the branch is automation-owned) → gh pr create (draft by default)
```

Auto-fixable: CRITICAL NuGet findings with a `FixedVersion` in the installed major that map to a direct `PackageReference` in `HambotV2/HambotV2.csproj` / `BotTests/BotTests.csproj`. Everything else — cross-major fixes, transitive-only packages, no published fix, image/apt layers (those clear by themselves via the scan's `--pull` and the Dockerfile's `apt-get upgrade`) — is listed in the PR body as manual notes. No actionable CRITICALs → green build, no PR. Full setup guide: [`jenkins-cicd.md`](jenkins-cicd.md) §11.

## 6. Testing

- `BotTests/` (MSTest + Moq) runs without a database or token: Moq doubles the Discord message surface; command/permission tests run against EF Core InMemory through `IDatabaseContext` (isolated database per test); time-sensitive logic uses `FakeTimeProvider`.
- Coverage: each design section names its covering suites in its `Tests:` line. Cross-cutting contracts are asserted once: the registration contract in `TestCommandInfrastructure`, pipeline outcomes + audit in `TestCommandHandler`, startup config validation in `TestConfigurationValidator`.
- Build and run: `dotnet build HambotV2.sln` / `dotnet test HambotV2.sln`. The build is warning-free; CI treats warnings as errors.

## 7. Conventions

- C# with nullable reference types and implicit usings; bot-internal types are `internal` (tests rely on `InternalsVisibleTo`, which also grants Moq's proxy assembly).
- Command names must be lowercase.
- DI lifetimes: `CommandService` singleton; `CommandHandler`, `PermissionsService`, `DatabaseContext` transient — the handler is resolved per message and disposed after use.

## 8. Known Design Considerations / Current Limitations

- CI/CD: the `Jenkinsfile` builds, tests, and auto-deploys version tags only; ordinary pushes (including `master`) never deploy. A second scheduled pipeline (`Jenkinsfile.security`, §5.3) runs the weekly dependency scan and never deploys. A third (`Jenkinsfile.security-fix`, §5.4) turns the scan's CRITICAL findings into an automatically opened fix PR; it never merges.
- Link reposts (§3.23) honor FR-193’s skip list only: a member who suppresses a preview by wrapping the URL in `<…>` gets the link reposted anyway. Honoring that intent is an FR-193 change, not a design detail.
