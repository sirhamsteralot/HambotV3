# Software Design

The design of HambotV2, as implemented. §3.22 is reserved for roadmap Phase B2. Requirements are numbered in [`software-requirements.md`](software-requirements.md) (FR/NFR).

## 1. System Overview

Discord chat bot on .NET 10 (generic host): **Discord.Net 3.20.2** gateway, **PostgreSQL** via **EF Core 10 / Npgsql**, custom command pipeline with per-guild tiered permissions.

```mermaid
flowchart LR
    U["Discord users"] <--> DC["Discord cloud (gateway + REST)"]
    DC <--> BOT["HambotV2 — .NET 10 generic host<br/>DiscordClient + hosted loops + command pipeline (§2, §3)"]
    OA["operator agent"] -->|"MCP tools, opt-in, bearer key, §3.11"| BOT
    BOT -->|"EF Core / Npgsql"| DB[("PostgreSQL 17 — db-data volume")]
    BOT -->|"on-demand backup/restore requests via .requests/ files (§5.2)"| BS["backup sidecar — backups volume + .backup-status"]
    BS -->|"offsite via rclone (optional); writes .backup-status (§5.2)"| OFF[("offsite storage")]
```

Jenkins: Build + Test on every push; Deploy on v* tags only (§5.1); weekly security scan (§5.3).

| Project | Purpose |
|---|---|
| `HambotV2/` | The bot: hosted services, command pipeline, EF Core model and migrations. |
| `BotTests/` | MSTest + Moq unit tests (`InternalsVisibleTo`); run without a database or token. |

Key dependencies: Discord.Net, EF Core/Npgsql, Microsoft.Extensions.Hosting, Serilog (console + file sinks), ModelContextProtocol.AspNetCore (MCP), MSTest + Moq (tests).

External surfaces: the Discord gateway (inbound messages) and REST (outbound), PostgreSQL, the notification channel, and two opt-in inbound HTTP endpoints — the MCP operator-agent API (§3.11) and the Torque telemetry receiver (§3.24).

## 2. Runtime Architecture

```mermaid
flowchart TD
    GW["Discord gateway (Discord.Net)"] -->|"message"| DC["DiscordClient (Connections/) — BackgroundService,<br/>logs in with Secrets:BotToken, subscribes MessageReceived"]
    DC -->|"messages starting with the guild's command identifier"| CH["CommandHandler — transient, per message"]
    CH --> PS["PermissionsService (verdict + effective tier)"]
    CH -->|"resolve + execute"| CS["CommandService — singleton registry"]
    CH --- DBX["DatabaseContext (→ IDatabaseContext) — EF Core/Npgsql, transient,<br/>disposed after every message"]
```

Hosted services (all in the same process):

- `DiscordClient`
- `ScheduledMessageDeliveryService<ScheduledReminderMessage>` (§3.8)
- `QuoteOfTheDayPublicationService` (§3.17) · `WatchdogService` (§3.13) · `McpServerService` (§3.11, opt-in)
- `PresenceUpdateService` (§3.12, LLM loop; inactive without `Llm:ApiKey`)
- `ChatParticipationService` (§3.21; LLM chat replies; inactive without `Llm:ApiKey`)
- `ContextPipelineHost` (§3.20) · `FuelUsageIngestionService` (§3.24)

### 2.1 Composition root — `HambotV2/Program.cs`

Registers `appsecrets.json` then environment variables (env wins), replaces logging with Serilog (`ReadFrom.Configuration`), wires DI, validates required keys and applies migrations before starting the gateway (§4, §5). DI lifetimes:

- **Singleton**, by area — gateway: shared `DiscordSocketClient` (intents §3.1; container-disposed; also used by the reminder DM sender and the quote-of-the-day sender), `IGuildChannelLookup` · pipeline: `CommandService`, `GuildSettingsService`, `IVirtualCommandRunner` + `SlashCommandService` (§3.15), `QuoteSearchBacklog` + `ButtonPaginationService` (§3.19), `ICooldownService` + `TimeProvider.System`, `IHttpContentDownloader` (§3.10) · scheduling: `IScheduledDeliverySignal` + reminder source/sender (§3.8), quote-of-the-day sender (§3.17) · presence: `IPresenceService` + `IPresenceGateway` (§3.10; `IPresenceService` is resolved eagerly in `Main` so its Ready subscription exists before the gateway starts) · ops: maintenance/backup/notification/health/gateway-status set (§3.13, §5.2), MCP client/tools/status set (§3.11) · LLM (§3.12): `LlmSettings`, `ILlmClient` (only when `Llm:ApiKey` is set), `ILlmModelResolver`, `ILlmUsageTracker`, `ILlmGate`, `LlmPromptBuilder`, `IChatContextCollector`, `LlmRuntimeOptions` (runtime job intervals), `ILlmUpdateService` (the same singleton instance as the hosted `PresenceUpdateService`); participation state (§3.21) lives inside the hosted `ChatParticipationService`, behind the `IChatParticipationGateway` seam · link reposts (§3.23): `LinkFixSettings`, `ILinkMappingStore` + `LinkMappingStore`, `ILinkPreviewProbe` + `LinkVideoProbe`, `EmbedLinkRepostService` (attached by `DiscordClient`, not hosted — no loop of its own) · reaction highscores (§3.25): `ReactionHighscoresSettings`, `IReactionHighscoreGateway` + `DiscordReactionHighscoreGateway`, `ReactionHighscoreService` (attached by `DiscordClient`, not hosted — board updates are event-driven) · `FuelUsageMonitorSettings`, `FuelUsageIngestionStatus` + `IFuelUsageIngestionStatus` (§3.24).
- **Transient**: `ICommandHandler` → `CommandHandler` (per message, disposed after use), `IPermissionsService`, `DatabaseContext` (also mapped onto `IDatabaseContext`).
- **Hosted**: the services listed in §2 plus `ContextPipelineHost` (§3.20) and `FuelUsageIngestionService` (§3.24).

## 3. Component Design

### 3.1 Discord connection — gateway message intake

`Connections/DiscordClient.cs` — logs in and forwards messages to a freshly resolved `ICommandHandler` when they start with the guild's effective identifier (per-guild override via `IGuildSettingsService`; global default in DMs). Ignores bot/webhook messages, including its own. Also attaches the shared client's surface handlers: the pagination button handler (§3.19), the link-repost listener (§3.23), and the reaction-highscore intake (§3.25) unconditionally, and the slash interaction handlers when `SlashCommands:Enabled` (§3.15).

- Intents: `Guilds | GuildMessages | DirectMessages | MessageContent | GuildMessageReactions` — only what the bot uses; never `AllUnprivileged` (it warns about unused intents). `GuildMessageReactions` feeds the §3.25 intake; it is unprivileged (no developer-portal toggle, C-3 unaffected), and `DirectMessageReactions` stays off because DM reactions are never read.
- Gateway logs bridge to the host logger via `BotConfiguration:LogFormat`; connect/disconnect logged; keep-alive logs state every 5 min; clean logout on shutdown.

Tests: identifier-prefix routing and ignore rules via the pipeline suites (`TestCommandHandler.cs`, `TestCommandInfrastructure.cs`); the hosted service itself is thin Discord.Net glue.

### 3.2 Command pipeline — from message to command execution

Runs once per message, in `Commands/`:

```mermaid
flowchart TD
    M["message with identifier prefix"] --> DM{"1. DM scope?"}
    DM -->|"yes — everyone acts at owner tier (3), bot owner at 4; default command tiers; no guild state read or written"| BAN
    DM -->|"no"| BAN
    BAN{"2. BotBan active?"} -->|"yes — drop silently, no reply at all (outcome Banned; exemptions: guild owner, bot owner, operator agent)"| AUDIT
    BAN -->|"no"| RES["3. Resolve: built-in registry → guild custom responses (§3.7) → 'unavailable' reply (+ 'did you mean?' §3.18)<br/>bare identifier → Ignored; maintenance mode declines everything but the restore confirmation (§5.2)"]
    RES --> PERM{"4. Permission: effective tier ≥ required tier?"}
    PERM -->|"no — 'not permitted' (DeniedPermission)"| AUDIT
    PERM -->|"yes"| COOL{"5. Cooldown per (guild, user, command)?"}
    COOL -->|"hit — 'too quickly, wait N s' (Throttled); denials are not throttled"| AUDIT
    COOL -->|"clear"| EXE["6. Execute with a CommandContext<br/>any exception → generic in-channel error (never exception details) + log + notification channel (§3.13)"]
    EXE --> AUDIT["one structured audit event per message (finally-covered):<br/>CommandName, Outcome, GuildId, ChannelId, UserId, DurationMs — no content"]
```

Outcomes: `Executed`, `DeniedPermission`, `UnknownCommand`, `Ignored`, `Throttled`, `Banned`, `Failed`.

Contracts and helpers:

- **`ICommand`** — `Name` (lowercase), `Description`, `Usage`, `DefaultPermissionTier`, `Category`, `ExecuteCommand(IMessage, ICommandContext)`. Help text lives on the implementation so it cannot drift.
- **`CommandContext`** — per-message `IDatabaseContext`, `GuildId` (null in DMs), effective `CommandIdentifier`, `TierOverrides` (guild owner, configured bot owner, operator agent for virtual invocations), `GetUserEffectiveTier`, `IGuildSettingsService`.
- **`CommandService`** — singleton `Dictionary<string, ICommand>` registry, lazily filled by `RegisterAllCommands`. `RegisterCommand` is the contract chokepoint (rejects non-lowercase names, missing help, invalid tier/category — enforced by the registration-contract test). `TryGetCommand`: identifier as exact prefix, name = first non-whitespace run after it, lowercased (`! quote` resolves to nothing).
- **Registration** — `RegisterAllCommands` delegates to `RegisterSystemCommands`, `RegisterQuoteCommands`, `RegisterResponseCommands`, `RegisterReminderCommands`, `RegisterLlmCommands`, `RegisterLinkFixCommands`, `RegisterReactionHighscoreCommands`, `RegisterBackupCommands`; the chain receives the shared `IScheduledDeliverySignal` (reminder commands wake the delivery loop, §3.8) and the shared `IHttpContentDownloader` (avatar/banner/importquotes, §3.10).
- **`CommandArguments.cs`** — shared typed parser: whitespace-split tokens (no quoting; one token = one argument), `Count`/`Get`/`GetJoined`/`GetRaw` (verbatim remainder)/`TryGetString`/`TryGetInt`/`TryGetDiscordUserId` (raw id or `<@id>`). New commands must use it.
- **`GuildSettingsService.cs`** — singleton; resolves and caches each guild's effective identifier and operator-agent tier; setters upsert the row *and* refresh the cache; never holds a `DbContext`.
- **`CooldownService.cs`** — in-memory `ConcurrentDictionary` of timestamps per (guild, user, command), injected `TimeProvider`. Window: guild per-tier `GuildSetting` override, else `BotConfiguration:CooldownSecondsByTier` (default 3 s; `0`/negative disables). Tier 4 is never bound by a guild override; DMs use sentinel guild 0. Runs after the permission check, before execution.

One failure never stops later messages; the per-message `DatabaseContext` is disposed on all paths.

Tests: `TestCommandHandler.cs` (step order, outcomes, audit, failure paths, DM scope), `TestCommandInfrastructure.cs` (registry contract), `TestCommandArguments.cs`, `TestCooldowns.cs`, `TestGuildSettings.cs`.

### 3.3 Permissions — tiered access

`Commands/PermissionsService.cs`:

| Tier | Name | Source / rule |
|---|---|---|
| 4 | bot owner | `Permissions:BotOwnerDiscordId` — configuration-only, never assignable via commands |
| 3 | guild owner | automatic in its guild |
| 2 | admin | assignable only by a strictly higher-tier invoker, and only to users/commands strictly below the invoker (escalation guard) |
| 1 | moderator | same escalation guard |
| 0 | everyone | default when no row exists |

A command runs iff the user's **effective tier** ≥ its **required tier** (`CommandMetaData` override, else the command's `DefaultPermissionTier`). Effective tier = stored tier (0 if absent), raised to 3 for the guild owner and 4 for the configured bot owner; in DMs everyone acts at owner tier (3) — the bot owner at 4 — without a database read, and commands require their built-in defaults. All lookups are keyed by guild id; the management commands act on the invoking guild only.

Tests: `TestPermissions.cs` (scale, effective tiers, verdicts), `TestPermissionCommands.cs` (`!userpermission`/`!commandpermission` + guards).

### 3.4 Persistence — EF Core model and migrations

`Connections/DatabaseContext.cs` (exposed as `IDatabaseContext` so tests run on the InMemory provider):

```mermaid
erDiagram
    GuildSetting ||--o{ User : has
    GuildSetting ||--o{ CommandMetaData : has
    GuildSetting ||--o{ Quote : has
    GuildSetting ||--o{ CustomResponse : has
    GuildSetting ||--o{ BotBan : has
    GuildSetting ||--o{ GuildLlmChannel : has
    GuildSetting ||--o{ GuildLlmKeyword : has
    GuildSetting ||--o{ GuildLlmChatSetting : has
    GuildSetting ||--o{ TrackedReactionEmoji : has
    GuildSetting ||--o{ TrackedReactionEmojiAlias : has
    GuildSetting ||--o{ ExcludedReactionMessage : has

    GuildSetting {
        string CommandIdentifier "per-guild override"
        string CooldownsByTier "per-tier overrides"
        int OperatorAgentTier "§3.11"
        string QuoteOfTheDay "config, §3.17"
        string Persona "nullable, §3.12 FR-156"
        bool LlmIncludeChat "opt-in, §3.12 FR-154"
        bool LlmReplyEnabled "§3.21 FR-170"
        int LlmReplyDailyCap "§3.21 FR-179"
        bool LinkFixEnabled "§3.23 FR-192"
        ulong ReactionHighscoreChannelId "nullable, §3.25 FR-226"
        ulong ReactionHighscoreBoardChannelId "nullable, §3.25 FR-226"
        ulong ReactionHighscoreBoardMessageId "nullable, §3.25 FR-226"
    }
    User {
        ulong GuildId PK
        ulong DiscordId PK
        int PermissionTier
    }
    CommandMetaData {
        ulong GuildId PK
        string CommandName PK
        int PermissionTier
    }
    Quote {
        ulong GuildId PK
        long Number PK
        string Text "1-2000 chars, §3.6"
        ulong AddedByDiscordId
        DateTime CreatedAt
    }
    CustomResponse {
        ulong GuildId PK
        string Name PK
        string Content "1-1000 chars, §3.7"
    }
    BotBan {
        ulong GuildId PK
        ulong DiscordId PK
        ulong BannedBy
        DateTime CreatedAt
        DateTime ExpiresAtUtc "null = permanent, §3.16"
    }
    GuildLlmChannel {
        ulong GuildId PK
        ulong ChannelId PK "§3.12 FR-164"
    }
    GuildLlmKeyword {
        ulong GuildId PK
        string Keyword PK "§3.21 FR-174"
    }
    GuildLlmChatSetting {
        ulong GuildId PK
        string Key PK
        string Value "§3.21 FR-184"
    }
    TrackedReactionEmoji {
        ulong GuildId PK
        string EmojiKey PK "§3.25 FR-217"
    }
    TrackedReactionEmojiAlias {
        ulong GuildId PK
        string AliasKey PK
        string GroupKey "§3.25 FR-230"
    }
    ExcludedReactionMessage {
        ulong GuildId PK
        ulong MessageId PK "§3.25 FR-220"
    }
    Reminder {
        ulong OwnerDiscordId PK
        long Number PK
        string Message "1-500 chars"
        DateTime DueAtUtc
        ulong GuildId "nullable"
        long RecurrenceInterval "nullable, §3.14"
        DateTime FailedAtUtc "nullable"
    }
    BotSetting {
        string Key PK
        string Value "global scalars — notification channel id, persona and model overrides (§3.12, §3.13)"
    }
    LinkFixMapping {
        string OriginHost PK
        string MirrorHost "§3.23 FR-198"
    }
    ReactionScore {
        ulong GuildId PK
        ulong MessageId PK
        string EmojiKey PK
        ulong ReactorId PK
        ulong ChannelId
        ulong AuthorId "§3.25 FR-218"
    }
    ReactionHighscore {
        ulong GuildId PK
        string EmojiKey PK
        ulong MessageId PK
        int PeakScore
        ulong AnnouncementPostId "nullable, §3.25 FR-221/226"
    }
```

- `Reminder` is user-scoped, not guild-scoped (§3.8, §3.14); `BotSetting` holds global key-value scalars; `LinkFixMapping` holds one override row per repointed origin (§3.23, FR-198).
- `ReactionScore` keeps one row per currently-present reaction; `ReactionHighscore` holds the per-message peak every board and announcement displays — the announcement post id is set once the message has held the lead, so new peaks edit that one post instead of reposting (§3.25, FR-218/221/226).

Migrations (`HambotV2/Migrations/`) apply automatically on startup (`Database.Migrate()` before the gateway); an unreachable database is a critical log line + non-zero exit. Regenerate with `dotnet ef migrations add <Name>` from `HambotV2/` (`DesignTimeDatabaseContextFactory` avoids running startup). Pre-`PerGuildScoping` rows keep sentinel `GuildId = 0` (matches no real guild; re-grant per guild).

`GuildSetting` rows have one upsert path: `Connections/GuildSettingStore.GetOrAddAsync` (`FindAsync` on the key, so an already-tracked unsaved row is seen; the caller saves). `BotSetting` rows likewise go through `Llm/BotSettingOverride` (§3.12), and `LinkFixMapping` rows only through `ILinkMappingStore` (§3.23).

Tests: no dedicated suite — every feature suite runs against this model through `IDatabaseContext` over InMemory.

### 3.5 System commands — the general-purpose set

All in `Commands/SystemCommands/`, registered by `RegisterSystemCommands`; `PermissionPersistence` holds the shared upsert logic of the two permission commands. Tiers: 0 everyone · 1 moderator · 2 admin · 3 owner · 4 bot owner.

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

The backup commands (`backup`/`backups`/`restorebackup`, tier 4) are in §5.2; quote, custom-response, reminder, LLM, link-fix and reaction-highscore commands are in their feature sections. Tests: each row is covered by the feature suite that describes it (§6).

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

```mermaid
flowchart TD
    SIG["IScheduledDeliverySignal — wake-up singleton; commands notify after save/delete"] --> SVC["ScheduledMessageDeliveryService&lt;T&gt; — hosted loop on the injected TimeProvider<br/>snapshot signal → query earliest due<br/>sleep until min(earliest due, now + 10 s) — bounded fallback poll for drift"]
    SVC -->|"due rows, each isolated: 3 retries / 2 s backoff, then mark failed"| SND["ReminderDmSender — DMs the owner on the shared gateway client (cache first, REST fallback)"]
    SND -->|"one-shot"| DEL["delete row"]
    SND -->|"recurring"| REC["re-schedule from actual delivery time (§3.14)"]
    SND -->|"retry-exhausted"| FAIL["FailedAtUtc set, row kept for audit; a cancelled reminder is never resurrected"]
```

Restart recovery by construction: the pending set is database state, so overdue reminders deliver on the first pass.

`ReminderMessageSource` implements `IScheduledMessageSource` over fresh-scoped `IDatabaseContext`s. Outcomes are recorded per row against current state.

Tests: `TestReminders.cs` (parsing, persistence/caps, DM usage, the engine over fakes).

**Fixed-interval jobs** — every other periodic hosted loop (the watchdog §3.13, the quote-of-the-day §3.17; the LLM presence/bio loops run inside their own service, §3.12, not on this host) runs on one shared `Scheduling/PeriodicJobHost`: a job supplies a name, an interval supplier (re-read every tick), and the run callback; the first tick runs immediately; sleeps go through the injected `TimeProvider` and are capped by a bounded fallback poll (10 s) so clock drift can never stall the loop; a failing tick is logged and re-armed for the next interval (never a hot spin, never a crash); with maintenance mode opted in, the run pauses and re-checks at the fallback poll, and a resume hook fires once when maintenance ends. `DiscordClient`'s 5-minute keep-alive log loop is gateway logging, not a scheduled job, and stays its own loop. Tests: `TestPeriodicJobHost.cs` (cadence, fallback poll, interval re-read, failure re-arm, pause/resume, cancellation) plus the watchdog/quote-of-the-day suites driving their services' hosts over `FakeTimeProvider`.

### 3.9 Version reporting — embedded build version and `!version`

Semver of the latest `v`-prefixed tag reachable from the built commit + 7-char hash, as build metadata: `v1.2.3` @ `1639324…` → `1.2.3+1639324`; untagged → `0.0.0+<hash>`; no git → `0.0.0+unknown`. The MSBuild target `ComputeBotVersion` in `HambotV2.csproj` embeds the raw pieces as `AssemblyMetadata` (also settable via `-p:` for git-less builds); the pure `BotVersion.Format` composes the string (unit-tested). `Program.Main` logs `Bot version: <version>` right after the host is built — the line deploy verification matches (§5.1). `!version` (tier 0, DM-usable, slash-eligible as `/version` per §3.15) replies with it. Docker: `ARG BOT_VERSION_TAG`/`BOT_VERSION_COMMIT`, mapped by compose and passed by `scripts/deploy.sh`, which verifies the log line.

Tests: `TestVersion.cs`.

### 3.10 Discord presence & profile identity — one path for every identity change

```mermaid
flowchart TD
    SRC["startup config · !presence / !bio / !avatar / !banner · MCP set_presence / set_bio (§3.11) · the LLM job (§3.12)"] --> PS["IPresenceService — single-flight SemaphoreSlim (last request wins)<br/>requests before gateway Ready are deferred to the Ready event; failures logged, never thrown<br/>bio/avatar/banner become 'managed' only once configured, so a restart never wipes a hand-set value"]
    PS --> GW["IPresenceGateway (mockable seam) → DiscordPresenceGateway → shared DiscordSocketClient<br/>per-guild route (ModifyCurrentUserAsync) for bio/avatar/banner; global route for avatar; no global banner route for bots"]
```

- URL content fetches: one `Commands/HttpContentDownloader.cs` (`IHttpContentDownloader`) over a single shared static `HttpClient`, returning bytes/text capped at a caller-supplied limit (10 MB for images, 16 MB for the quote-import text); content validation is the caller's post-step (`ProfileImages` for images, none for quote import §3.6). Registered once in DI and injected through the command registration chain; faked in tests.
- Startup config: optional `BotConfiguration:Presence` (`Type` playing/watching/listening/competing, `Text` ≤ 128) and `BotConfiguration:Bio` (≤ 190, line breaks ok), parsed purely in `PresenceStartupConfiguration.TryParse`; invalid values fail fast naming the key.
- Commands (all tier 4, DM-usable, not persisted — a restart reapplies the startup config): `!presence` show/set/clear; `!bio` (raw text, applied in every member guild); `!avatar`/`!banner` (shared `ProfileImageCommandBase`) — image from exactly one attachment or one URL, downloaded via `IHttpContentDownloader`, then validated by `ProfileImages` (PNG/JPEG/GIF signature sniffing, ≤ 10 MB) before anything is applied; `reset`/`clear` remove; no-arg replies with the current URL.

Tests: `TestPresence.cs`, `TestProfileImages.cs`.

### 3.11 MCP server — operator-agent integration

```mermaid
flowchart TD
    C["MCP client"] -->|"HTTP"| AUTH["McpBearerAuthentication — 401 without 'Authorization: Bearer &lt;Mcp:ApiKey&gt;'"]
    AUTH --> K["Kestrel at Mcp:ListenUri + /mcp — in-process, opt-in (Mcp:Enabled + Mcp:ApiKey), default http://0.0.0.0:2525"]
    K --> TOOLS["IMcpTools — thin wrappers over the IMcpDiscordClient seam + scoped IDatabaseContext per call:<br/>bot_status · list_guilds · list_channels(guildId) · list_commands · get_recent_messages(ch, ≤50)<br/>send_message(ch, ≤2000) · set_presence · set_bio · search_users · get_user_profile · get_user_quotes · get_user_messages"]
    K -->|"run_command"| VCR["IVirtualCommandRunner → full pipeline (identifier, dispatch, permission, cooldown, audit)<br/>captured reply returned, never posted to a channel"]
    VCR --> VCM["VirtualCommandMessage — guild's first cached text channel, bot itself as author, OperatorAgentTier grant (§ !agenttier)"]
```

- Every command is exposed to the agent for free through `run_command`; the agent acts at the guild's **operator-agent tier** (`GuildSetting.OperatorAgentTier`, default lowest; set via `!agenttier`, owner tier, guild-only; the agent can never raise its own ceiling).
- Member lookup tools (FR-139–FR-143): `search_users(guildId, query, ≤25)` — REST member search over username/display name/nickname, ranked locally by the shared fuzzy matcher (§3.18) so the closest match leads (FR-151); left members are deliberately not findable. `get_user_profile` — identity via one `IMcpDiscordClient` member read (cache-then-REST; no `GuildMembers` intent needed), stored tier (`Users.Find`, default 0), active ban (`BotBans.FindActiveAsync`, expired lifts itself), quote count + most recent quote, last-modified custom-response names (≤ 10 + "+N more"). `get_user_quotes` — number-descending (numbering = age order), `#<n>:`-prefixed, ≤ 50 + "+N more". `get_user_messages` — walks the guild's text channels, one page each, filters by author, merges newest-first, ≤ 50; a failed channel is skipped, an unknown guild is a clean error. Reminders are out by design (private state, FR-61).
- Reads are gated only by the bearer key — the operator-agent tier gates *actions*, not reads of what the bot already holds; nothing is written, executed through the pipeline, or posted.
- During maintenance mode each tool declines with the pipeline's maintenance notice (§5.2). Each call logs one structured event (tool, outcome, no content); failures become error results and never crash the endpoint or the bot.

Tests: `TestMcp.cs`, `TestAgentTier.cs` — lookups run over EF InMemory through the real `IDatabaseContext` behind a fake `IMcpDiscordClient`.

### 3.12 LLM integration — foundation toolkit + presence & bio updates

The presence/bio feature ships a small **LLM foundation** in `Llm/` (singletons, §2.1) that later stages hook into instead of growing their own client, prompt assembly, or guardrails. What starts a run and what feeds its prompts is not hardcoded: registered triggers and collectors (§3.20).

```mermaid
flowchart TD
    subgraph F["LLM foundation (Llm/)"]
        FEAT["every LLM feature (presence/bio, chat §3.21, memory)"] --> GATE["LlmGate — kill switch (!llmswitch, FR-104) + daily budget (FR-103),<br/>checked before every call; usage recorded per feature name"]
        GATE --> CLIENT["ILlmClient → MistralLmClient"]
        GATE --> USAGE["ILlmUsageTracker — per-feature per-UTC-day (FR-102)<br/>→ !llmstatus, !health, watchdog (§3.13)"]
        BUILDER["LlmPromptBuilder — effective persona + bot name/version (§3.9) + UTC now + optional context blocks;<br/>the previous presence/bio is never prompt input (FR-169); trust rules (FR-154) enforced here"] --> GATE
        CTX["ChatContextCollector — bounded recent chat of opted-in guilds, never DMs (FR-154/FR-164)"] --> BUILDER
        CLIENT --> VAL["LlmOutputValidator — per-surface limits (presence ≤ 128 single line · bio ≤ 190 · channel message ≤ 2000, §3.21)"]
    end
    VAL --> CONS["consumer: PresenceUpdateService → validated output → IPresenceService (§3.10)<br/>further consumers are started by registered triggers (§3.20) and apply their own sinks<br/>(channel send, memory tables) — never run_command (§3.11)"]
```

| Piece | Role |
|---|---|
| `Llm/ILlmClient.cs` + `Llm/MistralLmClient.cs` | The only seam to the model: `ChatAsync(IReadOnlyList<LlmMessage>, model, …)` → content + token usage, plus `ListModelsAsync()` → the provider's model ids (`!model list`, FR-162); Mistral chat completions via `Llm:ApiKey`; the model is resolved per call by the gate through `ILlmModelResolver` (FR-161); no key → inactive, every feature no-ops (FR-92); interface keeps everything unit-testable without network (FR-95). |
| `LlmGate` | Mandatory entry point — features never call `ILlmClient` directly; checks kill switch + UTC-day budget first, then resolves the calling surface's effective model (`ILlmModelResolver`, per call) and calls and accounts under the surface's feature name (`presence`, `bio`, `chat` (§3.21)) (FR-103/FR-104). |
| `Llm/ILlmUsageTracker.cs` | In-memory per-feature per-UTC-day counters (requests, tokens in/out), UTC rollover via `TimeProvider` (FR-102); exposed via `!llmstatus`/`!health`. |
| `LlmPromptBuilder` | Composable prompt assembly: effective persona (chain below) + bot name/version + UTC now + optional context blocks; the previous presence/bio text is never prompt input (FR-169). Trust rules live here (FR-154): untrusted content is embedded as data-only; output constrained to the requested shape; secrets (NFR-3) are never prompt input. The untrusted chat block is labeled newest-first with a recency instruction. |
| `ChatContextCollector` | Shared bounded chat reader: newest messages from the given guilds' readable channels — the invoking guild for a guild-scoped `!llmupdate`, every opted-in guild for an automatic run — `Llm:ChatContext:MaxMessages` (20) / `MaxCharacters` (4000); never DMs, never unlisted guilds (FR-154). Unreadable channels are skipped, never fail the run. A per-guild allowlist (`GuildLlmChannel` rows, `!llmchannels`, FR-164/165) narrows the read; an empty list keeps all readable channels. Messages are merged newest-first; both caps consume newest-first, so the oldest are dropped first (whole lines, never mid-line — `ChatContextFormatter`); messages older than `Llm:ChatContext:MaxAgeHours` (24) are dropped before the caps. Chat is read only from guilds that opted in via `!llmcontext on` (`GuildSetting.LlmIncludeChat`, default false); DM-triggered runs read no chat. §3.21 reads a small per-channel window through the same `ChatContextFormatter`. |
| `LlmOutputValidator` | Per-surface output rules: presence = non-empty, single line, ≤ 128 chars (FR-93); bio = non-empty, ≤ 190 chars, line breaks allowed (FR-114); channel message ≤ 2000 (§3.21). |

- Hosted feature — `Llm/PresenceUpdateService.cs`: opt-in hosted service running one loop per enabled job — presence (`Llm:PresenceUpdates:Enabled`, interval default 60) and bio (`Llm:BioUpdates:Enabled`, interval default 60), each on its own cadence. Every run builds the prompt through the builder (inputs per FR-169), calls through the gate, validates, and applies via `IPresenceService` (§3.10) — a new presence keeps the current activity *type*. The same instance implements `ILlmUpdateService` for manual `!llmupdate` triggers (FR-163); a semaphore serializes scheduled and manual runs. Automatic runs include chat context from every opted-in guild; a manual run from a guild reads only that guild, and a DM-triggered run reads no chat. The loops deliberately keep this dedicated loop — the migration question is a roadmap task. Startup logs distinguish: inactive (no key or zero budget) / active but no job enabled (manual `!llmupdate` still works) / job started (interval N minutes).

**Commands** (`Commands/LlmCommands/`, registered via `RegisterLlmCommands`; always registered — without `Llm:ApiKey` the gate-dependent commands report the features inactive (FR-92) while `persona`/`llmcontext`/`llmchannels` still work; all slash-eligible per §3.15). LLM settings are separate top-level commands — no unified `!llm` dispatcher (FR-168) — each declaring its own default tier, enforced by the pipeline (FR-17):

| Command | Tier | Behavior |
|---|---|---|
| `llmstatus` | 4 | Report: active/inactive, effective model + layer globally and per surface (FR-161), kill-switch state, job states with intervals, per-feature usage for the current UTC day (FR-102), budget used/limit, consecutive failures. DM-usable. |
| `llmswitch [on\|off]` | 4 | No args: show the kill-switch state. `on`/`off`: set/clear the in-memory kill switch — the gate refuses every call while on; a restart restores the configured state (FR-104). DM-usable. |
| `llmupdate [presence\|bio]` | 4 | Immediately runs an LLM update for one surface (both when omitted), regardless of the scheduled-job flags — still through the gate. Run in an opted-in guild, the prompt includes that guild's recent chat; in DMs, no chat. Replies with the per-surface outcome: applied / inactive / blocked / failed / invalid output (FR-163). DM-usable. |
| `llminterval <presence\|bio> [minutes\|reset]` | 4 | Runtime interval override for one update job (whole minutes, floor 1; `reset` = the configured value). In-memory; the loops read the current interval every tick; `!llmstatus` shows the effective interval, marked `, runtime` when overridden (FR-167). DM-usable. |
| `model [list \| clear \| <name> \| <chat\|presence\|bio> [clear \| <name>]]` | 2 | No args: show the effective model + layer globally and per surface. `list`: the provider's model ids (through the gate's guardrails, FR-162). `<name>`: set the global runtime override; `clear`: remove it. `<surface>` scopes the operation to one surface with its own override. Overrides are persisted in `BotSetting` (`LlmModel`, `LlmModelChat`, `LlmModelPresence`, `LlmModelBio`) and validated against the API list (FR-161). DM-usable. |
| `persona` | 2 | No args: show the effective persona for the current scope — in a guild the server override (when set) plus the global chain, in DMs the global chain. |
| `persona global [<text...>\|clear]` | 2 | Show / set / clear the global runtime persona override (persisted in `BotSetting`, FR-155). DM-usable. |
| `persona server [<text...>\|clear]` | 2 | Show / set / clear this guild's persona override (persisted in `GuildSetting.Persona`, FR-156); guild-only. |
| `llmcontext [on\|off]` | 2 | The per-guild chat-context opt-in (persisted in `GuildSetting.LlmIncludeChat`, default false, FR-154; renamed from `!llmchat`, FR-182). Guild-only. |
| `llmchannels [add\|remove <#channel\|id> \| clear]` | 2 | This guild's channel allowlist (`GuildLlmChannel` rows, FR-164/165): no args shows it (or "all readable channels" when empty); `add`/`remove`/`clear` manage it — `ChatContextCollector` then reads only the listed channels (FR-166). Guild-only. |

§3.21 adds six more separate top-level commands — `llmreply [on\|off]`, `llmreplycap <n\|reset>`, `llmkeywords [clear]`, `llmkeywordadd <kw[, kw...]>`, `llmkeywordremove <kw[, kw...]>` (tier 2) and `llmparticipation [knob [value\|reset]]` (tier 3 = server owner) — same registration pattern. `!settings` (§3.5) keeps only `commandidentifier` and `cooldown`.

**Persona resolution** — every LLM run resolves its persona in order: guild-scoped run with a `GuildSetting.Persona` override → that override; else the global runtime override (`BotSetting`); else `Llm:Persona` config; else the shipped default seed (FR-99/155/156). The `BotSetting`-backed layers all resolve through one generic `Llm/LayeredBotSettingResolver` (runtime override key → config value → shipped default, returning the layer label). **Model resolution per surface** (FR-161): a surface (`chat`/`presence`/`bio`) resolves its own runtime override → its own configuration (`Llm:Chat:Model` / `Llm:PresenceUpdates:Model` / `Llm:BioUpdates:Model`) → the global chain (runtime override → `Llm:Model` → shipped default); the most specific layer wins, and the gate resolves it per call so a `!model` change applies without a restart. The presence/bio job is a global run, so it uses the global chain. Persona text: non-empty, ≤ 2000 chars. Note: tier 2 is per-guild, so any guild's admin can change the *global* persona via `!persona global` — accepted per FR-155.

**Settings** (all under `Llm:`; absent/invalid → defaults, except `ApiKey`, which only gates activity):

| Key | Default | Meaning |
|---|---|---|
| `ApiKey` | *(absent)* | Secret (`appsecrets.json` / env `Llm__ApiKey`, NFR-3); absent → every LLM feature inactive (FR-92). |
| `Model` | `mistral-small-latest` | Chat model (FR-92); the runtime override via `!model` wins over it (FR-161). |
| `Persona` | shipped default seed | Persona seed, configuration-overridable (FR-99). |
| `PresenceUpdates:Enabled` / `:IntervalMinutes` | false / 60 | Opt-in and tick interval, floor 1 min (FR-93). |
| `PresenceUpdates:Model` / `BioUpdates:Model` / `Chat:Model` | *(absent)* | Per-surface model; absent → the global chain (FR-161). |
| `BioUpdates:Enabled` / `:IntervalMinutes` | false / 60 | Bio job opt-in and interval, independent of presence (FR-114). |
| `ChatContext:MaxMessages` / `:MaxCharacters` / `:MaxAgeHours` | 20 / 4000 / 24 | Chat-context bounds (FR-154). |
| `DailyRequestBudget` | 500 | Per-UTC-day request hard stop (FR-103); `0` disables the feature set like an absent key. |
| `Chat:*` | see §4 | Participation knobs (§3.21). |

**Runtime state** (in-memory only; a restart restores the configured state): the kill switch, the per-job update intervals (`LlmRuntimeOptions`, FR-167), the per-feature per-UTC-day usage counters (FR-102), and the consecutive-failure counter. Exposed via `!llmstatus` and `!health` (FR-105); the watchdog alerts on budget exhaustion and on three consecutive failures (FR-106, §3.13).

- Shared failure semantics (FR-94): any client error or invalid output → keep the current state, log, count toward the watchdog's consecutive-failure alert (§3.13), retry next tick; nothing ever crashes the bot.
- Built-in LLM vs. MCP (§3.11): complementary paths. Built-in features use this toolkit with the raw Mistral key; the operator agent can drive the bot via MCP (`send_message`, `run_command`). LLM output never goes through `run_command`.

Tests: `TestLlm.cs` — fake `ILlmClient`, no network: prompt assembly and trust-rule wrapping, chat-context bounds and opt-in filtering, validation boundaries (128/190), the update loop and manual `!llmupdate` outcomes, gate (budget/kill switch/accounting/failure counting), persona and per-surface model resolution chains, the channel allowlist, runtime intervals, chat-context recency. Participation: `TestChatParticipation.cs` per NFR-34 (§3.21).

### 3.13 Watchdog, health reporting & operator notifications — degradation made loud

```mermaid
flowchart TD
    HS["Health snapshot (singleton, feeds !health tier 4 + the watchdog): version (§3.9), uptime, gateway state,<br/>cheap DB probe, pending reminder count, notification channel, backup status, MCP state,<br/>LLM state (§3.12), fuel upload ingestion state (§3.24) — presence/bio deliberately excluded"] --> W["WatchdogService — loop on the shared Scheduling/PeriodicJobHost (Watchdog:CheckIntervalMinutes default 5)<br/>evaluates: gateway down &gt; GatewayDownAlertMinutes (10) · backup failed validation / overdue (interval + 60 min grace)<br/>/ failed-or-overdue restore test · LLM budget exhausted or 3 consecutive LLM failures (§3.12)<br/>· maintenance mode · notification channel unreachable<br/>alert on rising edge, re-alert ≤ hourly (ReAlertMinutes 60), announce recovery once"]
    W --> NP["NotificationPublisher → notification channel (BotSetting key, runtime override !notifychannel,<br/>config Notifications:ChannelId) AND DM to the configured bot owner; without an owner, log only<br/>rate-limited (Notifications:MaxPostsPerMinute default 5); identical consecutive messages collapsed;<br/>a failed post never affects the originating feature; also carries command failures,<br/>retry-exhausted reminders, maintenance/restore outcomes"]
```

**Backup status file**: the sidecar writes `backups/.backup-status` (last successful backup, validation, restore test) into the shared volume — one of two sidecar↔bot channels (the other is the `.requests/` request/result files, §5.2) — seeded on sidecar startup, and a never-recorded restore test gets the interval-plus-grace window so restarts cannot trip false alerts. The sidecar's scheduler wakes every `BACKUP_CHECK_INTERVAL` (default 60 s, §5.2) and checks the restore-test due time on every wake.

Tests: `TestWatchdog.cs` (fakes + `FakeTimeProvider`).

### 3.14 Recurring reminders — the `every` form

Extends §3.8 with nullable `RecurrenceInterval` (null = one-shot). `remindme every <duration> <message...>` reuses the duration parser (start-index overload skips the token); the interval must clear `Reminders:MinRecurrenceMinutes` (default 10). On delivery the row is re-scheduled from the *actual delivery time* (`TimeProvider`), so downtime shifts the schedule instead of bursting; retry exhaustion marks it failed like a one-shot. Numbers are stable across deliveries; `!reminders` marks recurring entries; `!cancelreminder` deletes permanently. Separate per-user cap `Reminders:MaxRecurring` (default 5; `0` disables the form), independent of the 10 one-shot slots. Settings flow from `IConfiguration` through the registration chain (`ReminderSettings.FromConfiguration`, defaults on absent/invalid); intervals render via `ReminderIntervalFormat`.

Tests: `TestReminders.cs`.

### 3.15 Discord application commands — slash commands

Opt-in (`SlashCommands:Enabled`, default false). Execution path — an interaction becomes its equivalent text line and runs through the *real* pipeline, so permissions, cooldowns, audit, and error semantics are identical on both surfaces:

```mermaid
sequenceDiagram
    participant U as Discord user
    participant S as SlashCommandLineBuilder
    participant R as IVirtualCommandRunner
    participant H as CommandHandler (§3.2)
    U->>S: slash interaction
    S->>S: build virtual text line (prefixed with the guild's identifier)
    Note over U: acknowledged with an ephemeral defer
    S->>R: virtual text line
    R->>H: run the full pipeline
    H-->>R: captured reply — bit-identical text to the text surface, carries components
    R-->>U: ephemeral followup (every reply, output and denials) — buttons work on ephemeral replies (§3.19)
```

- **Eligibility** is declared per command via `ICommand.ApplicationCommand` (typed options, a single free-form `arguments` fallback, or none): administrative/configuration commands (permissions, settings, bans, agent tier, presence/bio/images, health, notifications, backups, `quoteoftheday`, the LLM commands, `linkfix`/`linkfixmap`, the reaction-highscore admin commands), invoker-scoped commands (reminders), `/searchquotes`, `/version`, `/help`. Community-facing commands (`quote`, `removequote`, `importquotes`, custom responses, `hello`, `reactionhighscores`) stay text-only — they declare no `ApplicationCommand`.
- On the first gateway Ready, `SlashCommandService` builds one definition per eligible command (validating Discord's limits) and pushes them as one bulk global overwrite (idempotent); failure logs critical and leaves the text surface intact.

Tests: `TestSlashCommands.cs`.

### 3.16 User bot bans — moderation

`BotBan` stops bot abuse without kicking the user from the server: guild-scoped (no effect elsewhere); DMs are never blocked, so banned users keep DM features like reminders. Re-banning updates the record.

- **Enforcement** — pipeline step 2 (§3.2), on both surfaces: while an active record exists, every invocation is dropped with *no reply at all* (audited `Banned`) — not even "unavailable" or a custom response, so an abuser has no reply surface to farm. Exemptions: guild owner, bot owner, operator-agent invocations. Expiry is lazy: a passed `ExpiresAtUtc` is deleted on sight and the user proceeds as unbanned.
- **Commands** (tier 1, guild-only, slash-eligible): `banuser <user> [duration]` (reminder duration parser for the temporary form; the escalation guard of `userpermission` applies — never the invoker, guild owner, or bot owner), `unbanuser` (deliberately unguarded — lifting a restriction is a relief action), `banlist` (soonest expiry first, ≤ 10, expired lifted on sight).

Tests: `TestBotBans.cs`.

### 3.17 Quote of the day — scheduled per-guild publication

```mermaid
flowchart LR
    ANC["anchor (UTC)"] --> T0["t0"] --> T1["t1"] --> T2["t2"] --> MORE["…"]
```

Boundaries = anchor + whole multiples of the interval. First sight of a guild/boundary baselines WITHOUT publishing; boundaries passed while down are skipped (no catch-up burst); each new boundary publishes at most once (failed post → logged, boundary skipped, schedule unchanged; empty guild → log only).

- **Configuration** (new `GuildSetting` columns, migration `AddQuoteOfTheDay`): target channel id (null = off — the only activation switch), template (default `quote of the day: {quote}`), interval minutes (default 24 h), anchor UTC instant (default 00:00 UTC). Entirely UTC — no per-guild time zones. Deployment floor: `QuoteOfTheDay:MinIntervalMinutes` (default 1). The next due time is always derived from configuration, so restarts need no persisted due time.
- **Loop** — `QuoteOfTheDayPublicationService`, a dedicated hosted service (not the due-time `Scheduling/` delivery engine: a failed post must skip its boundary, not retry) whose 10 s poll loop runs on the shared `Scheduling/PeriodicJobHost`. It loads configured guilds and keeps the last consumed boundary per guild in memory (record value-equality detects schedule changes → re-baseline). Maintenance mode pauses the loop on the host; the resume hook drops the boundary memory so the first pass after it re-baselines. Transport: `IQuoteOfTheDayChannelSender` resolves the channel by id on the shared client at publication time (no extra intents). Quote = the shared `QuoteCommand.GetRandomQuoteAsync`, through the template, trimmed at Discord's limit with an ellipsis.
- **Command** — `!quoteoftheday` (tier 2, guild-only, slash-eligible): no args report config or "off"; `channel <#channel|id>` / `channel clear`; `template <text...>` (non-empty, ≤ 500, must contain `{quote}`); `<due time> <interval>` sets the schedule (single duration via the reminder parser's `TryParseFirst`; its end becomes the anchor; interval whole minutes ≥ floor) — e.g. `quoteoftheday 5h 1d`. A schedule change re-baselines; channel/template changes leave the schedule untouched.

Tests: `TestQuoteOfTheDay.cs`.

### 3.18 Unknown-command suggestions — "did you mean?"

- **Matcher** — shared pure helper `Commands/FuzzyMatcher.cs` (bounded two-row Levenshtein + best-selection, lowest distance wins, deterministic tiebreak; each consumer passes its own qualification rule — FR-149). Consumers: `CommandSuggestions.cs` (candidates are the registry's built-in names plus, in a guild, one query of the custom-response names (FR-145); qualification: distance ≤ 2, or prefix hit with a token ≥ 3 chars; at most one name), `!searchquotes` word-level fuzzy matching (FR-150), `search_users` ranking (FR-151), and the §3.21 name mention (FR-172).
- **Pipeline placement** — the final fallthrough of `CommandHandler` step 3, only after built-in and custom-response lookups both failed. Tier filtering runs *before* matching exactly as dispatch computes it — a candidate above the invoker's effective tier is dropped, so higher-tier commands are never revealed (FR-147). Reply: the unchanged "unavailable" line plus `Did you mean !quote?` with the invocation's identifier (FR-148), or unchanged when nothing qualifies. The MCP `run_command` capture picks it up with no special handling; the audit stays `UnknownCommand`. The slash surface never sees this path. Maintenance and bans decline upstream.

Tests: `TestFuzzyMatcher.cs` (matcher boundaries + the pipeline path through the real handler/registry), `TestQuotes.cs` (fuzzy search ranking), `TestMcp.cs` (search ranking, virtual typo invocation).

### 3.19 Interactive pagination — previous/next buttons on paginated lists

Paginated replies carry invoker-owned prev/next buttons (custom id encodes invoker + target page); single-page replies carry none. Two features paginate: `!help` (§3.5) and `!searchquotes` (§3.6).

```mermaid
flowchart TD
    CLICK["click"] --> BPS["ButtonPaginationService — subscribed on the shared client, attached unconditionally;<br/>buttons work on text-surface messages and ephemeral slash replies alike"]
    BPS --> F{"foreign click?"}
    F -->|"yes"| DECL["ephemeral decline — no pipeline run, message untouched"]
    F -->|"no — own click"| H{"feature"}
    H -->|"help"| HELP["re-invoked as virtual 'help &lt;page&gt;' through IVirtualCommandRunner → full pipeline (permissions, cooldown, audit);<br/>message updated in place with the new page + rebuilt buttons"]
    H -->|"search"| SEARCH["page rendered from the QuoteSearchBacklog snapshot (≤ 100 ranked matches per invoker,<br/>replaced by each new search) — no re-query, no pipeline run; a lost/replaced search gets an ephemeral run-it-again reply"]
```

Shared primitives in `Commands/PaginationButtons.cs`: `IPaginationButton` (gateway-free click abstraction — user, custom id, defer, ephemeral reply, in-place modify — so click handling is unit-testable) and the button pair (custom ids per feature, disabled at bounds).

Tests: `TestHelp.cs`, `TestQuotes.cs`.

### 3.20 Context pipeline — registered triggers and collectors

Further LLM stages (memory — roadmap) need many context sources feeding one prompt path. The pipeline generalizes §3.12 into two registries. **Both registration points are plain DI `IEnumerable<T>` in `Program.cs` — adding a source is one interface plus one `AddSingleton` line; the orchestrator, prompt builder, and host never change.**

```mermaid
flowchart TD
    subgraph T["IContextTrigger — sources that START a run"]
        ST["ScheduledTrigger — interval tick on TimeProvider (presence/bio, chat, memory summary job)"]
        MT["MessageTrigger — new message in a per-guild opted-in guild, cadence-bounded<br/>(≤ 1 unsolicited reply per N msgs / M minutes)"]
    end
    subgraph C["IContextCollector — sources that FEED the prompt"]
        CC["ChatContextCollector — recent guild chat (UNTRUSTED, §3.12)"]
        MC["MemoryCollector — per-guild memory tables (trusted)"]
        QC["QuoteCollector · UserProfileCollector · …"]
    end
    ST --> PIPE
    MT -->|"fire — WHEN + request scope only; a trigger never builds prompts or calls the model"| PIPE["LlmPipeline.RunAsync(ContextRequest) — singleton orchestrator<br/>1. run enabled collectors, each isolated (failure → log + skip slice, never fail the run)<br/>2. LlmPromptBuilder assembles the prompt: untrusted slices only in data-marked regions; secrets never input (FR-154)<br/>3. LlmGate: kill switch, UTC-day budget, per-feature accounting (§3.12)<br/>4. ILlmClient call → output validated per surface (LlmOutputValidator)"]
    CC -->|"ContextSlice(name, content, trust)"| PIPE
    MC --> PIPE
    QC --> PIPE
    PIPE -->|"validated output"| SINK["the trigger's own sink: IPresenceService (§3.10) · channel reply · memory tables — never run_command (§3.11)"]
```

Wiring: one hosted `ContextPipelineHost` starts every registered trigger with the shared `RunAsync` callback; collectors are resolved per run from `IEnumerable<IContextCollector>`.

- **`IContextTrigger`** — decides *when* a run starts and supplies the `ContextRequest` (feature name + scope: guild/channel/user, triggering message). Guild-scoped triggers check the per-guild opt-in (`GuildSetting`) and their cadence bounds before firing; a trigger hands the validated result to its own sink.
- **`IContextCollector`** — `Name` + `CollectAsync(ContextRequest) → ContextSlice`. Enabled per run via global `Llm:Collectors:<Name>:Enabled` (default true) plus per-guild opt-in where guild-scoped. Every slice carries a trust level: **untrusted** = channel content (FR-154's data-only rule) · **trusted** = config, persona, database facts.
- **Persona per run** — `LlmPromptBuilder` resolves the effective persona from the `ContextRequest` scope via the §3.12 chain; the global presence/bio runs skip the guild layer.
- **Orchestration rules** — collector failures are isolated (skip the slice); the gate is checked before every model call; one structured log per run (trigger, feature, collectors used, outcome, tokens — never content); restart-safe by construction (nothing pipeline-specific is persisted).
- §3.12 keeps its own loop — it is expressible as `ScheduledTrigger` + collectors, but migrating it is optional; the pipeline exists for the later stages.

Tests: fake `ILlmClient` + fake triggers/collectors — registry resolution, enable/opt-in filtering, trust placement, slice-failure isolation, gate/budget interaction, per-run logging without content.

### 3.21 LLM conversation participation — chat replies

Roadmap Phase #2 Phase B (FR-170–FR-184 in §2.26). Builds **directly on the §3.12 toolkit** — the §3.20 registry pipeline is not used here; the two triggers below are concrete pieces inside one hosted service, so the pipeline can adopt them later unchanged. The adaptive decision layer is roadmap Phase B2 (§3.22 reserved) — Phase B's decider is the heuristic roll only.

```mermaid
flowchart TD
    MR["MessageReceived (own Attach(), ButtonPaginationService pattern — DiscordClient untouched)<br/>ChatParticipationService: activity counters + message trigger (@mention/name/reply/keyword)"] --> CAND{"candidate?"}
    PER["periodic trigger — an IPeriodicJob on the shared Scheduling/PeriodicJobHost (§3.8),<br/>every Llm:Chat:CheckIntervalMinutes"] --> CAND
    CAND -->|"yes"| BOUNDS["hard bounds, per guild (FR-177)"]
    BOUNDS -->|"pass"| ROLL["probability roll: p = base(kind) × activity × boosts, capped (FR-176) → per-guild semaphore"]
    ROLL -->|"pass"| GATE["LlmGate (kill switch, UTC-day budget, feature name 'chat' — FR-102–104, §3.12)"]
    GATE --> BUILD["LlmPromptBuilder — guild-scope persona chain (FR-156) + fixed participation instruction block;<br/>context = triggering message + newest Llm:Chat:ContextMessages of the channel, newest-first<br/>via ChatContextFormatter, untrusted data-marked region, bot lines marked (FR-178)"]
    BUILD --> CLIENT["ILlmClient"]
    CLIENT --> VAL["LlmOutputValidator — channel-message surface: non-empty ≤ 2000 (FR-180)"]
    VAL --> SEND["SendMessageAsync (plain message, AllowedMentions.None)"]
```

Failure anywhere → no message, log without content, watchdog failure count, no retry (FR-181).

- **Opt-in & scope** — `!llmreply on|off` persists `GuildSetting.LlmReplyEnabled` (default false, FR-170); the shared `GuildLlmChannel` allowlist (`!llmchannels`, empty = all readable text channels incl. threads) governs both reading and posting (FR-171); DMs are never read or answered. Never triggers on bots/webhooks, the bot's own messages, command invocations (identifier prefix), non-opted-in guilds, or non-allowlisted channels.
- **Triggers** (FR-172) — message trigger (a real `@` mention of the bot, the bot's name written out, a Discord reply referencing a bot message, or a `GuildLlmKeyword` whole-word case-insensitive hit, FR-174; `@` and name mentions share the mention kind) and periodic trigger (the job above, scanning allowlisted channels with activity in the window).
- **Name mention** (FR-172) — nothing configured: the names are the bot's own guild user in the message's guild — `Nickname` → `GlobalName`/`DisplayName` → `Username`, lowercased, read from the gateway cache per message (a rename or per-guild nickname applies from the next message). A whitespace-delimited word qualifies when `FuzzyMatcher.Distance` (FR-149) to the closest name is ≤ 2 **and** ≤ ⌈name length / 3⌉ (so short names don't fire on unrelated words); a name containing spaces is compared against the message's contiguous window of the same word count.
- **Activity** (FR-175) — in-memory per-(guild, channel) human-message counters over a rolling `Llm:Chat:ActivityWindowMinutes` (60): quiet < 5 (×0.25) · normal 5–29 (×1) · hot ≥ 30 (×2.5); burst ≥ `BurstMessages` (5) within `BurstWindowMinutes` (2) forces hot. Restart resets; re-learns within one window.
- **Probability** (FR-176) — one uniform roll per candidate; `p = base(kind) × activity × boosts`, capped at `MaxProbability`. The knobs are the configured `Llm:Chat:*` defaults (key table in §4), each per-guild overridable at runtime by the server owner via `!llmparticipation` (FR-184, `GuildLlmChatSetting` rows) and resolved per guild on every evaluation.
- **Hard bounds** (FR-177, per guild, checked before the roll, in-memory per-UTC-day counters like FR-102): ≤ 1 unsolicited reply per `MinMessagesBetweenReplies` messages and `MinMinutesBetweenReplies` minutes; ≥ `ChannelCooldownMinutes` since the bot's last reply in that channel; the per-guild daily cap (FR-179); plus the global kill switch + `Llm:DailyRequestBudget` (FR-103/104) as the cross-feature hard stop. Cadence knobs per-guild overridable per FR-184.
- **Context & output** — FR-178/180: triggering message (author username, content, UTC timestamp) + newest `Llm:Chat:ContextMessages` (default 5) of the same channel via REST, newest-first through `ChatContextFormatter`, untrusted data-marked; REST failure degrades to the triggering message only; `Llm:ChatContext:MaxAgeHours` (24) shared with FR-154. Output: plain message, no reply reference, ≤ 2000 chars, `AllowedMentions.None` — never a mention, incl. @everyone/@role; no quoting chat, no user/channel names (FR-154 extended).
- **Commands** (separate top-level per FR-168, all guild-only and slash-eligible) — tier 2: `llmreply [on|off]` (FR-170), `llmreplycap <n|reset>` (FR-179), `llmkeywords [clear]` (FR-174), `llmkeywordadd <kw[, kw...]>` / `llmkeywordremove <kw[, kw...]>` (FR-174); tier 3 (server owner): `llmparticipation [knob [value|reset]]` (FR-184 — lists the knobs with effective value + layer, shows/sets/resets one per-guild override). `!llmstatus` shows the `chat` feature's usage row alongside `presence`/`bio`.
- **Data model** — migration `AddLlmParticipation`: `GuildLlmKeyword` key `(GuildId, Keyword)`, Keyword ≤ 100 chars; `GuildSetting` columns `LlmReplyEnabled` (bool, default false) and `LlmReplyDailyCap` (int, null = configured default). Migration `AddGuildLlmChatSettings`: `GuildLlmChatSetting` key `(GuildId, Key)`, Key ≤ 64, Value ≤ 32 — one per-guild override row per `Llm:Chat:*` knob (FR-184).
- **Plumbing** — hosted `ChatParticipationService` holds the in-memory state (activity counters, per-guild reply timestamps/counters, per-guild semaphores), subscribes `MessageReceived` via its own `Attach()` (like `ButtonPaginationService`), evaluates the message trigger inline; the periodic trigger is an `IPeriodicJob` on the shared `Scheduling/PeriodicJobHost` (§3.8). The knobs resolve per guild on every message and periodic run — configured `Llm:Chat:*` defaults + the guild's `GuildLlmChatSetting` override rows + the daily-cap override (`LlmChatSettings.ApplyOverrides`) — so `!llmparticipation` changes apply from the next message. Intents unchanged (REST reads need no new intent). Runs: gate → builder → client → validator → send, serialized per guild.
- **Trust & failure** — channel content stays untrusted (FR-154): never stored (participation persists no message content — only counters/timestamps), never logged, never executed; secrets never prompt input; validated output goes only to the channel sink, never `run_command` (§3.11). Failure = FR-181 (FR-94 shape): no message, logged without content, watchdog count, no retry, never a crash.

Tests: `TestChatParticipation.cs` per NFR-34.

### 3.22 Reserved — roadmap Phase B2 (adaptive reply decision)

Reserved for the adaptive decision layer (model-gated SKIP/GO, attention score, schedule multiplier, reaction feedback, periodic LLM review) building on §3.21. See [`roadmap.md`](roadmap.md).

### 3.23 Embed-fix link reposts — fixed-embed rewrites for X/Twitter and Reddit

Per-guild opt-in reposting of rewritten links (FR-192–FR-200 in §2.28; test contract NFR-35). A rewrite is a **host swap** — every mirror serves the origin's own path — so the rewrite is purely textual: nothing is resolved, no LLM call, no gate or budget, and no link or message content is ever stored, logged, or shown in `!health`. The only outbound request is FR-200's preview check, and it goes to the mapped mirror, never to the target URL. The member's message content is never edited or deleted; the bot posts one follow-up and may hide the original's embeds (FR-196). Two design decisions are settled here: there is **no static fallback list per origin** (one mirror each, FR-195 — a rate-limited or blocked mirror is repointed with `!linkfixmap`), and the listener is a plain singleton with an `Attach()` rather than a hosted service — it only subscribes, so it follows the `ButtonPaginationService` shape.

```mermaid
flowchart TD
    MR["MessageReceived (own Attach(), ButtonPaginationService pattern — DiscordClient routing untouched)"] --> GATE["textual gate — no DbContext, no database read:<br/>maintenance? · guild channel? · human author (not bot/webhook/self)? · not a command invocation?<br/>any URL whose host is a known origin and not a known mirror?"]
    GATE -->|"no"| DROP["drop"]
    GATE -->|"yes"| MAP["LinkMapping snapshot — shipped defaults + LinkFixMapping overrides, built once, swapped on write"]
    MAP --> OPT{"opted in? GuildSetting.LinkFixEnabled (the only database read, and only for matching messages)"}
    OPT -->|"no"| DROP
    OPT -->|"yes"| REW["LinkRewriter (pure): host match → path-shape eligibility → https host swap (path/query/fragment kept)<br/>→ dedupe on the rewritten URL → MaxLinksPerMessage cap"]
    REW -->|"nothing left"| DROP
    REW --> VID{"Reddit video gate — does each Reddit link's mirror preview declare a video?<br/>(LinkVideoProbe: one bounded request per unseen URL, verdict cached; X links skipped)"}
    VID -->|"nothing left"| DROP
    VID --> COOL{"per-channel cooldown running? (in-memory; ChannelCooldownSeconds, 0 = off)"}
    COOL -->|"running"| DROP
    COOL -->|"clear"| SEND["one SendMessageAsync: reply to the original, one URL per line, AllowedMentions.None<br/>send failure → one log line without content, swallowed, never retried, no watchdog/health signal"]
    SEND -->|"posted, and the repost carried every link of the message"| SUP{"suppress the original's embeds? MessageFlags.SuppressEmbeds (needs Manage Messages)"}
    SUP -->|"refused"| DBG["debug line, embed stays"]
```

**Shipped defaults** — `LinkFix/LinkMappingDefaults.cs`, one table; origins match case-insensitively and tolerate any subdomain:

| Origin host | Mirror host | Path shape |
|---|---|---|
| `x.com` | `fxtwitter.com` | `XStatus` — `/<user>/status/<digits>` |
| `twitter.com` | `fxtwitter.com` | `XStatus` |
| `reddit.com` | `redditez.com` | `RedditThread` — `/r/<sub>/comments/<id>/…` and the app's share form `/r/<sub>/s/<id>` |

Deliberately not shipped: the short or opaque shapes (`redd.it/<id>`, `t.co/…`, `x.com/i/…`) and the equivalent mirrors (`fixupx.com`, `vxtwitter.com`/`fixvx.com`, `rxddit.com`, `vxreddit.com`) — an operator maps those with `!linkfixmap`. No config key names a host: the shipped table plus the runtime rows are the only mapping state.

**Mapping layers** (`LinkFix/LinkMapping.cs`, `LinkMappingEntry.cs`, `LinkMappingStore.cs`):

| Layer | Source | Note |
|---|---|---|
| runtime | `LinkFixMapping` row `(OriginHost, MirrorHost)` | Written only by `!linkfixmap` and only through `ILinkMappingStore`. Survives a restart. |
| shipped | `LinkMappingDefaults` | The default of every origin, and the only layer for a host nobody overrode. |

- Effective map = shipped ∪ overrides, the override winning per origin; an override for an origin the table lacks adds a row (FR-198).
- `KnownMirrorHosts` = every shipped mirror ∪ every override value, and `KnownOrigins` = every shipped origin ∪ every override key. The two sets never overlap: an origin may not be a mirror host (so a rewritten link is never rewritten again) and a mirror host may not be an origin (so a rewrite never points back at the site the feature exists to escape). `!linkfixmap` refuses either crossing, and a stored row that breaks one is dropped on load.
- A stored row is ignored when it is not in canonical bare form (`X.COM`, a scheme, a path, a port) — a hand-edited row can neither inject a scheme, path, or port nor take effect under a key `clear` cannot find.
- Snapshot — the `ILinkMappingStore` singleton holds one immutable `LinkMapping`, built on first use (one `LinkFixMapping` query) and replaced after every successful write. Resolved once per message, so a `!linkfixmap` change applies from the next message (FR-195). A failed load logs and degrades to the shipped defaults; the next message retries.

**Rewrite** — `LinkFix/LinkRewriter.cs` (pure, no Discord types, unit-tested directly):

- URL extraction: every `http://`/`https://` run of non-whitespace characters; trailing `.`, `,`, `)`, `]`, `>` stripped (FR-194). Nothing else in the message is touched.
- Host match: the host equals the origin or ends with `.` + the origin (any subdomain), case-insensitively; `notx.com` never matches `x.com`.
- Path shape: each mapping entry names its shape (`XStatus`, `RedditThread`, or `Any` for an operator-added origin) and the rewriter applies that shape's predicate — the per-site rule rides in the table, so the rewriter has no per-site branch. `XStatus` also rejects the site's own routes (`/i/…`, `/intent/…`, `/share/…`, `/search/…`, `/hashtag/…`). An ineligible URL is dropped on its own; the message's other URLs still post.
- Output: `https://` + the mirror host + the origin's path, query, and fragment verbatim; duplicates collapse on the rewritten string; first-appearance order; `MaxLinksPerMessage` drops the surplus from the tail (FR-197); the joined lines must fit Discord's 2000-char limit, so the tail is dropped there too — one message, never split.

**Detection and skip rules** — `LinkFix/EmbedLinkRepostService.cs`, singleton attached from `DiscordClient` beside the pagination attach (§3.1); the client is an `Attach` argument, not a constructor dependency, so the service holds no gateway state and its per-message path is driven directly by tests; no new intents, no pipeline run, no command cooldown, no audit event. Checks run in this order:

| # | Skip | Why / note |
|---|---|---|
| 1 | maintenance mode active (§5.2) | nothing is scanned, nothing is queued for later |
| 2 | the message is not in a guild channel | DMs are never scanned or answered (FR-192) |
| 3 | the author is a bot or a webhook, incl. the bot itself | also makes a repost loop impossible |
| 4 | the content is a command invocation (the guild's effective identifier) | those belong to the pipeline (FR-193) |
| 5 | no URL whose host is a known origin and not a known mirror | the textual gate: the database is never touched |
| 6 | the guild has not opted in (`GuildSetting.LinkFixEnabled`) | the only database read, one per matching message; deliberately uncached |
| 7 | nothing survives path shape, dedupe, and the cap | — |
| 8 | the link is Reddit and its preview declares no video, or the check failed | the Reddit video gate (FR-200): fail closed, and a filtered message never claims the cooldown |
| 9 | the channel's cooldown is running | in-memory `channel → last repost` over `TimeProvider`; `ChannelCooldownSeconds` 0 or negative = disabled; a restart resets it (FR-197) |
| 10 | the send failed | logged, swallowed, never retried, never a health or watchdog signal (FR-199) |

The window is claimed before the send — a `TryAdd`/`TryUpdate` loop, so two concurrent messages cannot both post — and handed back when the send fails: only a posted repost consumes the cooldown.

**Reddit video gate** — `LinkFix/LinkVideoProbe.cs` behind the `LinkFix/ILinkPreviewProbe.cs` seam (FR-200). A Reddit post is only worth a repost when the fix buys a *video* embed, so each Reddit link is checked against its own mirror URL before the cooldown:

- Each link's path shape travels out of the rewriter (`RewrittenLink(Url, Shape)`), so the gate keys off the table's shape (`RedditThread`) instead of guessing from the host: X/Twitter links and operator-added origins are never checked.
- One `GET` per unseen URL with redirects followed, a bounded read (128 KB), and `LinkFix:VideoProbeTimeoutSeconds`; the request carries a `Discordbot/2.0`-compatible user agent with a `HambotV2-link-preview/1.0` suffix — the mirrors serve unfurl metadata only to Discord's crawler.
- The verdict is one of three: `Video` — `og:video` in any form, matched as a meta declaration; `NoVideo` — other `og:` metadata without it; `NoMetadata` — no `og:` declaration at all, or a read that reached the cap.
- Only `Video` and `NoVideo` are cached, per URL for `LinkFix:VideoProbeCacheMinutes`, in a bounded dictionary (500 entries, memory only). `NoMetadata` is never cached, so a mirror that answers nothing is asked again instead of failing closed for hours.
- A message's Reddit links are checked concurrently, so a slow or dead mirror costs one timeout for the message rather than one per link.
- Fail closed: a timeout, non-2xx, oversized or metadata-free response drops the link and is **not** cached, so the next message retries. A thrown request is logged by exception type only — no URL reaches the log.
- The subscription starts the handler instead of awaiting it: the gateway dispatches `MessageReceived` handlers one at a time, so awaiting a check there would delay every later event by up to the probe timeout.
- `LinkFix:RedditVideoProbe` = false is the escape hatch: every eligible Reddit link is then reposted unchecked.

- **Repost shape** (FR-196): exactly one message, a reply referencing the triggering message (`MessageReference`, `failIfNotExists: false`). The original's previews are then hidden — `IMessage` has no suppress call in Discord.Net 3.20, so the bot PATCHes the message's `flags` to `MessageFlags.SuppressEmbeds`, the only edit allowed on a member's message; it needs Manage Messages and is attempted only after the send succeeded, and only when the repost carried every link of the message. `AllowedMentions.None`: nobody is pinged. The content is the URLs and nothing else. The original message's text is never edited or deleted and no other message is touched. Bot bans never suppress a repost — FR-135 covers replies to the invoker, while a repost serves the channel.
- **Privacy and failure** (FR-199): no URL, host, or message text is stored, logged, or exposed anywhere, `!health` included. Per repost exactly one structured log line (guild, channel, link count, outcome); a failure logs the same plus the exception, never content. Nothing is persisted beyond `GuildSetting.LinkFixEnabled` and the `LinkFixMapping` rows. The preview check is the only outbound request, it goes to the mapped mirror host (never to the target URL), and its verdict is in-memory only.

**Commands** — `Commands/LinkFixCommands/`, registered by `RegisterLinkFixCommands` in the `RegisterAllCommands` chain; both listed under `PermissionsAndSettings`, both slash-eligible with free-form declarations (§3.15), both parsing through `CommandArguments`:

| Command | Tier | Behavior |
|---|---|---|
| `linkfix [on\|off]` | 2 admin | No args: report this guild's state (`on`/`off`, default off). `on`/`off`: persist `GuildSetting.LinkFixEnabled` through `GuildSettingStore`. Exactly one argument — anything else is the usage reply. Guild-only — declines in DMs (FR-192). |
| `linkfixmap [<origin-host> <mirror-host> \| clear <origin-host>]` | 4 bot owner | No args: the effective table, one line per origin with its mirror and layer (`runtime` / `shipped default`) plus the `n/MaxMappings` row count. Set: validate both hostnames, reject an origin that is a known mirror host and a mirror host that is a known origin, enforce the cap for a new origin (an existing row still updates past it), persist through `ILinkMappingStore`, effective from the next message. `clear <origin>`: remove the override — a shipped origin falls back to its default, an override-only origin disappears. Global and DM-usable (FR-198). |

**Hostname validation** — `LinkFix/LinkHostNames.TryNormalize`, pure and shared by the command and the snapshot loader: trim, lowercase, then `^[a-z0-9.-]+$`, ≤ 253 chars, at least two labels, no empty label, no label starting or ending with `-`. A scheme, path, port, userinfo, or wildcard fails with the offending argument named.

**Data model and settings** — migration `AddLinkFix`: `GuildSetting.LinkFixEnabled` (bool, default false, §3.4) and the two-column `LinkFixMapping` table (`OriginHost` the key, `MirrorHost`). A dedicated table rather than namespaced `BotSetting` keys: overrides are a row set, not a scalar. In-memory only: the mapping snapshot and the per-channel cooldown. `LinkFix:*` keys and defaults: §4.

**Plumbing** — `Program.cs` (singleton, §2.1): `LinkFixSettings` parsed from configuration, `ILinkMappingStore` + `LinkMappingStore` (a scope factory for its own reads and writes through the transient `IDatabaseContext`), `ILinkPreviewProbe` + `LinkVideoProbe`, `EmbedLinkRepostService` attached by `DiscordClient`. The commands receive the store and the settings through the `RegisterAllCommands` chain. Nothing is hosted, no intent changes, `!health` gains nothing.

Tests: `BotTests/TestLinkFix.cs` — the pure rewriter over the shipped table, mapping layering, the listener's skip rules and bounds, the repost shape, the Reddit video gate and its cache, the probe's HTTP path over a fake transport, both commands, and that nothing is written to the database or logged as content.

### 3.24 FuelUsageMonitor — Torque upload ingestion, receive path

Torque's *realtime web upload* is a stream, not a file upload: one query-string sample per logging interval, an empty body, and `OK!` as the only success signal (wire contract in [`torque-log-upload-server-wire-format-and-endpoint-requirements.md`](torque-log-upload-server-wire-format-and-endpoint-requirements.md)). This section designs the **receive path** only — FR-201–FR-212 / NFR-36 — so telemetry can start arriving. Trip accumulation, `FuelUsageTrip`, the fuel/distance statistics, the commands and the channel post are the second half and extend this section when that work is scheduled.

```mermaid
flowchart TD
    APP["Torque app — GET or POST with query string (v, session, time, eml, kd, kc, …)<br/>(one per Web Logging Interval, empty body)"] -->|"via TLS proxy"| SVC["FuelUsageIngestionService — FuelUsageMonitor:ListenUri http://0.0.0.0:2526, route ListenPath /fuel/upload<br/>(a request may also carry a body — accepted and discarded, FR-212)<br/>per request, in this order — the request thread does nothing else"]
    SVC --> S1{"1. maintenance mode active (§5.2)?"}
    S1 -->|"yes"| R503["503 — nothing queued"]
    S1 -->|"no"| S2{"2. remote IP over MaxUploadsPerMinute?"}
    S2 -->|"yes"| R429["429 — in-memory minute window"]
    S2 -->|"no"| S3{"3. raw query string longer than MaxQueryBytes?"}
    S3 -->|"yes"| R414["414 — measured undecoded"]
    S3 -->|"no"| S4{"4. PathSecret set and path does not end with it?"}
    S4 -->|"yes"| R404["404"]
    S4 -->|"no"| S5{"5. Authorization bearer ≠ UploadToken?"}
    S5 -->|"yes"| R401["401 — constant-time"]
    S5 -->|"no"| S6{"6. method other than GET/POST?"}
    S6 -->|"yes"| R405["405 — MapMethods"]
    S6 -->|"no"| S7{"7. body present?"}
    S7 -->|"yes — drain and discard, streaming, ≤ MaxBodyBytes"| S8
    S7 -->|"past the cap"| R413["413"]
    S7 -->|"no"| S8{"8. TorqueSampleParser (pure) finds no session/id + time?"}
    S8 -->|"not a sample"| OK1["200 'OK!' and nothing queued"]
    S8 -->|"parse ok"| OK2["9. write 200 'OK!' → Channel.TryWrite(sample)<br/>queue full → dropped, counted, never blocks, never delays the ack"]
    OK2 --> CONS["consumer loop (background) — FuelUsageIngestionStatus: accepted · rejected per reason · dropped ·<br/>bodies discarded (count, bytes) · last accepted UTC · last session · PID key names"]
    CONS --> HEALTH["!health 'fuelusage' row (§3.13) + one Debug event per accepted sample<br/>— no coordinates, no PID values, no eml; nothing persisted"]
```

- **Types** — `FuelUsageMonitor/`, all `internal`:

| Type | Role |
|---|---|
| `FuelUsageMonitorSettings` | Record parsed once from `FuelUsageMonitor:*`; `IsActive` = enabled **and** token set, the `McpConfiguration` rule. |
| `FuelUsageIngestionService` | `BackgroundService`: builds the host, maps the route, owns the channel, runs the consumer loop; awaits both on shutdown. |
| `FuelUsageRequestGate` | The pure decisions above (steps 1–5, 8): takes the query, authorization, raw query, path, remote IP, maintenance flag and returns a status + optional `TorqueSample`. No ASP.NET types, so the whole matrix is unit-testable. |
| `TorqueSampleParser` | Pure: query dictionary → `TorqueSample?`. |
| `TorqueSample` | Record: `Version`, `SessionId`, `DeviceId`, `TimestampUtc`, `Email`, `ProfileName`, `Values` (`IReadOnlyDictionary<string, double>`). |
| `FuelUsageIngestionStatus` (+ `IFuelUsageIngestionStatus`) | Singleton in-memory counters and endpoint state; `Describe()` renders the `!health` row (the `IMcpEndpointStatus` shape). |

- **Parser rules** (FR-206): `time` is `long` epoch milliseconds → `DateTimeOffset.FromUnixTimeMilliseconds`, rejected outside 1970–2100; `session` wins over `id` as the drive key, and a sample needs one of them plus a usable `time`. `v`, `eml` (≤ 320 chars) and `profileName` (≤ 128) are kept verbatim, trimmed and length-capped by fixed constants. Every key starting with `k` and at least two characters long is a PID: `double.TryParse` with `InvariantCulture`, then `double.IsFinite` (so `NaN`/`Infinity` are refusals); an empty or unparsable value drops that one key, never the sample, and `0.0` is a real reading. A repeated key resolves last-occurrence-wins. At most 128 PID keys per sample are carried — the surplus is dropped and counted. `userUnit*`, `defaultUnit*`, `profile*` and any other non-`k` key are ignored.
- **Uploaded bodies** (FR-212): accepted and thrown away. The endpoint streams `Request.Body` through a fixed buffer, counting bytes to `MaxBodyBytes` and keeping none of it — no `IFormFile` binding, no multipart or form parsing, no `Content-Type` or filename read, no temp file, no database row, nothing in a log line. Kestrel's `MaxRequestBodySize` is set to the same cap; the resulting 413 is mapped and counted as a refusal. A body is discarded *before* the ack.
- **Handoff** (FR-207): `Channel.CreateBounded<TorqueSample>` (capacity `QueueCapacity`) driven by `TryWrite` only — a `false` return is a drop. The ack is written before the `TryWrite`, so the app is never held open by the consumer. The consumer loop body is the single replacement point when trip accumulation lands.
- **Health and logs** (FR-208): the `!health` row is `disabled (<reason>)` or `listening at <uri><path>` plus the counters; reasons mirror `McpServerService`'s strings. One `Information` line on start, one `Debug` event per accepted sample (byte count, PID count, key names), one `Debug` line per minute aggregating refusals and drops. A Torque URL carries live GPS coordinates and an email address, so no `eml`, PID value or coordinate ever reaches a log line or the health row.
- **Refusals and failure** (FR-209): the gate never throws; a handler exception is caught, answered `500` and logged without the query. Nothing here counts toward the watchdog or `!health`'s bot-health fields — inbound garbage is external input, not degradation. A failure to start the host logs critical and leaves the gateway running (the MCP host's rule); maintenance mode answers `503` throughout.
- **Hosting** — the second Kestrel host is deliberate, mirroring `McpServerService`: the MCP surface is separately opt-in with its own key, listen address, route and middleware. What is shared stays shared: the constant-time check moves to `Connections/Http/BearerAuthentication.cs` and both hosts call it, as do the status/reason-string and `!health` patterns. `MaxRequestLineSize` is set so the gate's own `414` is authoritative.
- **Config** (`FuelUsageMonitor:*`; absent/invalid → default, parsed once into `FuelUsageMonitorSettings`): keys and defaults in §4.
- **Plumbing** (§2.1): `Program.cs` registers `FuelUsageMonitorSettings.FromConfiguration`, `FuelUsageIngestionStatus` + `IFuelUsageIngestionStatus`, `AddHostedService<FuelUsageIngestionService>`; `ConfigurationValidator` gains the enabled-without-token failure (critical log, non-zero exit — the `Mcp:ApiKey` rule); `HealthReport` takes the optional `IFuelUsageIngestionStatus`. No gateway intents, no database entity, no migration, and `!health` is the only command surface this phase touches.

Tests: `BotTests/TestFuelUsageMonitor.cs` — the gate matrix, parser boundaries, body handling, the ack ordering and drop path, the rate window over `FakeTimeProvider`, `!health` row formatting, and a loopback smoke run over the real host (`FuelUsageWebHost`, production code) on `http://127.0.0.1:0`.

### 3.25 Emoji reaction highscores — tracked emojis, new-highscore announcements, permanent board

FR-215–FR-230 in §2.30. Code in `HambotV2/ReactionHighscores/` + `Commands/ReactionHighscoreCommands/`. Delimitation from the hall-of-fame roadmap task: that one digests the best *messages* on a schedule; this keeps a per-emoji *highscore board*, announces a new highscore at the moment it happens, and maintains a permanent post. When both get built, one reaction intake feeds both.

The §3.1 intent list includes `GuildMessageReactions` (explicit, minimal-intent rule; unprivileged — no portal toggle, C-3 unaffected), and `DiscordClient` attaches the intake like `EmbedLinkRepostService.Attach(_client)` (§3.23). The Discord access goes through the narrow `IReactionHighscoreGateway` seam (message resolution cache-first with one bounded REST fetch, channel/user lookup, guild-emoji validation), so tests run without a live gateway.

```mermaid
flowchart TD
    EVT["guild message — ReactionAdded / ReactionRemoved"] --> SVC["ReactionHighscoreService (attached, not hosted)"]
    SVC --> GATE{"gate — no write unless: emoji ∈ TrackedReactionEmoji(guild) or its alias group (FR-217/230)<br/>message ∉ ExcludedReactionMessage(guild) (FR-220)<br/>reactor is human · reactor ≠ author (FR-229) — bot-authored messages score like any other<br/>(DMs ignored; uncached message → one bounded REST fetch, failure drops the event — FR-216)"}
    GATE -->|"pass"| REC["every tracked-emoji event → reconcile: read the message's current reactors (bounded paged REST per group emoji)<br/>and replace the (message, group) rows — missed events (offline / pre-feature) self-heal"]
    REC --> SCORE["live score = COUNT(DISTINCT ReactorId) over the group's current rows (canonical + alias keys), all-time (FR-219/230)<br/>— one reactor = one vote per (message, group); removing one of the group's emojis keeps the vote while another remains<br/>peak = max live score ever observed for (guild, emoji group, message) — ReactionHighscore.PeakScore, never decreases<br/>(removals lower only the live score); EVERY display (announcement, on-demand board, permanent board) shows peaks, never live counts"]
    SCORE --> LEAD{"peak strictly > incumbent leader's peak for (guild, emoji)?"}
    LEAD -->|"yes"| ANN["announcement (FR-221) — one post per (guild, emoji, message): no post yet → create it, store AnnouncementPostId (FR-226);<br/>tie keeps incumbent · no leader yet = inaugural highscore; peak rises on a message with a post → EDIT that post<br/>in place (new peak), never repost; removal → never creates or edits it"]
    LEAD -->|"no"| BOARD
    ANN --> BOARD["every tracked-emoji ReactionAdded/ReactionRemoved + every admin change → board dirty → re-render<br/>permanent post (if ReactionHighscoreBoardChannelId set, FR-224): create once (store ReactionHighscoreBoardMessageId),<br/>then edit in place; ranks and displays by peak, like !reactionhighscores; re-create once if deleted<br/>edit throttle with deferral (all bot-maintained posts): ≤ 1 edit / PostEditMinIntervalSeconds — an edit due inside the<br/>interval is deferred to lastEdit + PostEditMinIntervalSeconds (TimeProvider-scheduled), changes meanwhile coalesced<br/>into that single edit; identical content → skip"]
```

- **Per-guild uniqueness** (FR-228, mirroring FR-42 for quotes): all tables are keyed by `GuildId`, the announcement/board channels are columns of the per-guild `GuildSetting` row, the intake resolves the guild from the reacted-to message's channel, and every command reads/writes only the invoking guild's rows.
- **Entities** (migrations `AddReactionHighscores` + `AddTrackedReactionEmojiAliases`, §3.4): `TrackedReactionEmoji` key `(GuildId, EmojiKey)` — the canonical emoji of a group: the unicode emoji string, or a custom emoji's mention form `<:name:id>` of any server · `TrackedReactionEmojiAlias` key `(GuildId, AliasKey)` + `GroupKey` — an alias grouped under a canonical emoji (FR-230); score rows keep the raw reacted key, the live score spans the whole group, and peak rows use the canonical key; the displayed emoji is the canonical key when it renders in the posting guild, else the first alias that does (`ResolveDisplayEmoji`) · `ExcludedReactionMessage` key `(GuildId, MessageId)` · `ReactionScore` key `(GuildId, MessageId, EmojiKey, ReactorId)` with `ChannelId`, `AuthorId` — the announcement and the board need channel + author without re-fetching; rows of excluded messages are retained and suppressed at read · `ReactionHighscore` key `(GuildId, EmojiKey, MessageId)` with `PeakScore` + nullable `AnnouncementPostId` — the per-message peak every display shows (never decreases); `AnnouncementPostId` is set on the message's first lead, so later new peaks edit that one post in place. `GuildSetting` gains nullable `ReactionHighscoreChannelId`, `ReactionHighscoreBoardChannelId`, `ReactionHighscoreBoardMessageId` (single upsert path). No message content is stored anywhere — ids and the emoji key only; the jump link is computed at render time by `ReactionHighscoreBoard`, which also renders the announcement and board lines (author as `nickname (username)` when nicknamed, else the username — cache first, one bounded REST fetch on a miss — sent with `AllowedMentions.None`).
- **Commands** (`Commands/ReactionHighscoreCommands/`, registered through the chain; guild-only, decline in DMs):

| Command | Tier | Slash | Behavior |
|---|---|---|---|
| `reactionhighscores [emoji] [top N]` | 0 | no (community-facing) | On-demand board ranked by peak in the invoking channel (FR-222). |
| `reactiontrack <emoji> [<alias>]` | 2 | yes | Track a new emoji, or group `<alias>` under a tracked one (FR-230); cap `MaxTrackedEmojisPerGuild` for groups and per-group aliases; format-only emoji validation — foreign custom emojis allowed (FR-217/223). |
| `reactionuntrack <emoji>` | 2 | yes | Remove a tracked emoji with its aliases, or a single alias (FR-230/223). |
| `reactiontracklist` / `reactiontrackclear` | 2 | yes | List the groups with their aliases / clear everything (FR-223). |
| `reactionhighscoreignore <message-id\|list\|clear>` | 2 | yes | Excluded-message set; cap `MaxExcludedMessagesPerGuild`; suppression, not deletion (FR-220). |
| `reactionhighscorechannel <#channel\|off>` | 2 | yes | Announcement channel (FR-221/223). |
| `reactionhighscoreboard <#channel\|off>` | 2 | yes | Permanent-post channel (FR-224); setting it creates the post once, switching channels posts a fresh board there, `off` leaves the existing post untouched. |

- **DI** — `ReactionHighscoresSettings` record parsed once from `ReactionHighscores:*`; `IReactionHighscoreGateway` + `DiscordReactionHighscoreGateway` over the shared client; `ReactionHighscoreService` attached by `DiscordClient` (intake handlers + scoring/trigger/posting; fresh-scoped `IDatabaseContext` per event); deferred edits are scheduled via the injected `TimeProvider`. All types `internal`.
- **Config** — keys and defaults in §4; compose `REACTIONHIGHSCORES_*` → `ReactionHighscores__*`. The channels and the tracked/excluded sets are runtime state (the commands above), never configuration.
- **Failure semantics** — intake and posting failures are logged (ids + outcome, never content) and swallowed: never thrown into the gateway, never watchdog failures, no hot retries; the next event re-attempts the post (FR-227). A deleted bot-maintained post (`UnknownMessage` on edit) is re-created once and the new id stored.

Tests: `TestReactionHighscores.cs` per NFR-38 — fake gateway seam over InMemory + `FakeTimeProvider`: intake gating, per-event reconcile, distinct-reactor counting and alias grouping, peak semantics, the announcement trigger boundaries, the admin commands, exclusion suppress/restore, board rendering ranked by peak, the permanent post lifecycle, config defaults, cross-guild isolation, and no-content logging.

## 4. Configuration

Absent/invalid values fall back to the defaults below, except secret keys, which only gate activity. Compose `.env` mappings are listed per area.

| Area | Keys (defaults) | Notes |
|---|---|---|
| Core (`appsettings.json`, committed) | `BotConfiguration:BotName`, `LogFormat`, `CommandIdentifier` (`!`), `CooldownSecondsByTier` (missing tiers default 3 s; `0` disables; invalid = absent), `Serilog` (console + daily `logs/` file), optional `Presence`/`Bio` (§3.10) | Required keys validated at startup (`ConfigurationValidator`); missing → critical log + non-zero exit. |
| Secrets (`HambotV2/appsecrets.json`, gitignored) | `Secrets:BotToken`, `ConnectionStrings:DefaultConnection`, optional `Mcp` and `Llm` (`Llm:ApiKey`, §3.12) | Env vars take precedence; the file is `.dockerignore`d and excluded from build/publish output in the csproj (the Worker SDK otherwise copies every `.json` into `bin/` and publish directories), so images and outputs are secret-free. |
| Permissions | `Permissions:BotOwnerDiscordId` (`BOT_OWNER_DISCORD_ID`) | Optional; tier 4 in every guild. |
| MCP (§3.11) | `Mcp:Enabled` (false), `Mcp:ListenUri` (`http://0.0.0.0:2525`), `Mcp:ApiKey` (required when enabled) | Compose: `MCP_ENABLED`/`MCP_API_KEY`/`MCP_LISTEN_URI`, port loopback-only. |
| Watchdog / notifications (§3.13) | `Watchdog:CheckIntervalMinutes` (5), `GatewayDownAlertMinutes` (10), `ReAlertMinutes` (60), `OverdueGraceMinutes` (60); `Notifications:ChannelId`, `MaxPostsPerMinute` (5) | Compose: `WATCHDOG_*`, `NOTIFY_CHANNEL_ID`. |
| Reminders (§3.14) | `Reminders:MinRecurrenceMinutes` (10), `MaxRecurring` (5; `0` disables `every`) | — |
| Quote of the day (§3.17) | `QuoteOfTheDay:MinIntervalMinutes` (1) | Deployment-level interval floor. |
| Slash surface (§3.15) | `SlashCommands:Enabled` (false) | Pagination buttons (§3.19) are always active. |
| Backups (§5.2) | `Backups:Directory`, `Backups:RequestTimeoutSeconds` (300) | Directory holds the sidecar's dumps, the status file, and the `.requests/` delegation files; scheduling itself is compose-side env (`BACKUP_INTERVAL` 24 h, `BACKUP_CHECK_INTERVAL` 60 s, `BACKUP_RETENTION` 7, `BACKUP_TEST_INTERVAL` 30 d, `BACKUP_REQUEST_MAX_AGE_MINUTES` 30, `BACKUP_RCLONE_REMOTE` + S3 credentials). |
| LLM (§3.12) | All `Llm:*` keys — full table in §3.12 | Compose `.env`: `LLM_API_KEY`, `LLM_PERSONA`, `LLM_PRESENCE_UPDATES_ENABLED`, `LLM_PRESENCE_INTERVAL_MINUTES`, `LLM_CHAT_CONTEXT_MAX_MESSAGES`, `LLM_CHAT_CONTEXT_MAX_CHARACTERS`, `LLM_CHAT_CONTEXT_MAX_AGE_HOURS`, `LLM_BIO_UPDATES_ENABLED`, `LLM_BIO_INTERVAL_MINUTES`, `LLM_DAILY_REQUEST_BUDGET` (mapped to `Llm__*`). Runtime persona/model overrides (`!persona`, `!model`) beat the config values; the chat-context opt-in and channel allowlist are runtime-only (`!llmcontext`, `!llmchannels`). |
| LLM chat participation (§3.21) | `Llm:Chat:CheckIntervalMinutes` (15), `MentionProbability` (0.6), `KeywordProbability` (0.4), `PeriodicProbability` (0.08), `MaxProbability` (0.9), `QuestionBoost` (1.5), `AuthorRotationMinutes` (60), `AuthorRotationFactor` (0.5), `ActivityWindowMinutes` (60), `BurstMessages` (5), `BurstWindowMinutes` (2), `MinMessagesBetweenReplies` (10), `MinMinutesBetweenReplies` (30), `ChannelCooldownMinutes` (10), `ContextMessages` (5), `DefaultDailyReplyCap` (20), `Model` (absent → global chain) | Compose `.env`: `LLM_CHAT_*` → `Llm__Chat__*`. Per-guild opt-in/cap/keywords/knob-overrides are runtime-only (`!llmreply`, `!llmreplycap`, `!llmkeywords`, `!llmkeywordadd`, `!llmkeywordremove`, `!llmparticipation`). |
| Context pipeline (§3.20) | `Llm:Triggers:<Name>:Enabled` (true), `Llm:Collectors:<Name>:Enabled` (true) | One key per registered trigger/collector name. |
| Link fix (§3.23) | `LinkFix:MaxLinksPerMessage` (5), `ChannelCooldownSeconds` (0 = disabled), `MaxMappings` (50), `RedditVideoProbe` (true), `VideoProbeTimeoutSeconds` (5), `VideoProbeCacheMinutes` (360), `SuppressOriginalEmbeds` (true) | Compose `.env`: `LINKFIX_*` → `LinkFix__*`. The origin→mirror hosts are runtime state (`!linkfixmap`), never configuration. |
| Fuel usage monitor (§3.24) | `FuelUsageMonitor:Enabled` (false), `ListenUri` (`http://0.0.0.0:2526`), `ListenPath` (`/fuel/upload`), `UploadToken` (required when enabled), `PathSecret` (empty), `MaxUploadsPerMinute` (120), `MaxQueryBytes` (8192), `MaxBodyBytes` (8388608), `QueueCapacity` (1000) | Compose `.env`: `FUELUSAGEMONITOR_*` → `FuelUsageMonitor__*`. The token is a secret (NFR-3/NFR-4) and the only auth for a public endpoint, so the URL the phone app is given must be https. |
| Reaction highscores (§3.25) | `ReactionHighscores:MaxTrackedEmojisPerGuild` (20), `MaxExcludedMessagesPerGuild` (100), `TopCount` (10), `BoardTopCount` (5), `PostEditMinIntervalSeconds` (30) | Compose `.env`: `REACTIONHIGHSCORES_*` → `ReactionHighscores__*`. The announcement/board channels and the tracked/excluded sets are runtime state (`!reactionhighscorechannel`, `!reactionhighscoreboard`, `!reactiontrack`, `!reactionhighscoreignore`), never configuration. |

## 5. Deployment

Containerized via `HambotV2/Dockerfile` (multi-stage .NET 10 build → runtime-only image on the ASP.NET Core base — required by the in-process MCP endpoint). The bot image carries no pg tools: on-demand backup/restore work is delegated to the sidecar (§5.2). Build context is the repo root; the image is secret-free.

```mermaid
flowchart TD
    subgraph COMP["docker-compose.yml"]
        DB["db — postgres:17, healthcheck, db-data volume"]
        BOT["bot — waits for db healthy; env secrets from .env; MCP port published loopback-only;<br/>mounts the shared backups volume"]
        BKP["backup — sidecar (scripts/backup/: postgres:17-alpine + rclone) on the backups volume,<br/>loop runs as the unprivileged backup user; volume root group read-only for the bot,<br/>only .requests/ group-writable → writes dumps + .backup-status, answers the bot's requests"]
    end
    DB -->|"healthy"| BOT
    BOT ---|"shared backups volume"| BKP
```

```bash
cp .env.example .env   # DISCORD_BOT_TOKEN, POSTGRES_PASSWORD
docker compose up -d --build
```

Startup order: **config validation → migrations → gateway login**; any failure is a critical log line and non-zero exit. Compose defaults the connection string to the `db` service (`host.docker.internal` for plain containers).

The Torque upload port (§3.24) is the second published port and the only one deliberately *not* loopback-only: phones on mobile data must reach it, so the operator publishes it through the TLS reverse proxy — Torque sends its bearer token only to an `https://` URL — or keeps it VPN-only over plain HTTP (`FuelUsageMonitor:PathSecret` then carries the secret).

### 5.1 CI/CD pipeline — Jenkins auto-deploy

```mermaid
flowchart TD
    PUSH["push"] --> BUILD["Jenkinsfile: Build (Release, warnings as errors)"] --> TEST["Test (dotnet test, TRX archived)"]
    TEST --> TAG{"tag v&lt;major.minor.patch&gt;?"}
    TAG -->|"no"| STOP["stop (never deploy)"]
    TAG -->|"yes"| DEPLOY["Deploy: SSH to server → scripts/deploy.sh — snapshot running image (rollback point) → pull base images,<br/>build new image before touching containers → safety dump of the live database (.deploy-safety/, newest 3 kept)<br/>→ swap only changed containers (secrets only from the server's gitignored .env) → poll startup lines<br/>('Database migrations applied successfully', 'Discord gateway connection established.', 'Bot version: &lt;expected&gt;')<br/>→ on failure: restore the safety dump, roll back the image, non-zero exit; else prune dangling images, write .deploy-info"]
```

One-time server prep: `hambot-deploy` user in the docker group, clone at `/opt/hambotv2`, `.env` filled there (the pipeline never touches it), SSH key credential in Jenkins (`DEPLOY_HOST/USER/DIR/CREDENTIAL`, SSH Agent plugin). Full guide: [`jenkins-cicd.md`](jenkins-cicd.md).

### 5.2 Database backups

**Sidecar loop** (`scripts/backup/run-backup.sh`): a scheduler that wakes every `BACKUP_CHECK_INTERVAL` (default 60 s) and runs whatever is due. A backup pass — `pg_dump -Fc` → `backups` volume → validate (`pg_restore --list` + size floor; invalid dump deleted, counts for nothing) → prune beyond retention (only after a good dump) → rclone offsite push when configured (failed push is logged, harmless) → write `.backup-status` — runs when `BACKUP_INTERVAL` (default 24 h) has elapsed since the last attempt, with the first pass immediate on startup. The restore-test due check runs on **every wake, independent of the backup schedule**: every `BACKUP_TEST_INTERVAL` (default monthly, and immediately on a fresh deployment) the newest dump is restored into a scratch database, verified, dropped, and recorded. Backup and restore test execute sequentially in the single loop, never concurrently. Runs even while the bot is down; credentials only from `.env`. Each wake first expires stale request files (`.req` older than `BACKUP_REQUEST_MAX_AGE_MINUTES`, default 30 min, never execute) and then processes the bot's on-demand requests from `.requests/` (below). Dumps are written to a `mktemp` name and renamed into place, and same-second names get a `-2` suffix — a planted symlink is replaced, never followed; published files (status, results) are group-readable so the bot can read them. The loop runs as the unprivileged `backup` user (the image entrypoint fixes volume ownership and legacy file modes, then drops via `su-exec`); the bot image joins the same group by gid (2000; named `backupshare` in the bot image — the noble base image already has a `backup` group at gid 34, and volume access goes by gid, not name): the volume root is `2750 backup:backup` (the bot may list/stat dumps and read the status file, nothing more) and only `.requests/` is `2770` group-writable.

**Restore lock** — `.restore-lock` (a directory; `mkdir` is atomic) on the backups volume: while it exists the sidecar loop idles completely — no requests, no scheduled work — so nothing dumps, prunes, or pushes a half-restored database. Every restore takes it: the host script (`docker compose exec backup mkdir/rmdir`) and the sidecar itself around a delegated restore. A lock left behind by a crashed restore is stale; the host script's failure message says how to clear it.

**Restore** — `scripts/restore-backup.sh <dump-file>` is authoritative: validate the dump's catalog → take the restore lock → safety dump of the live database → stop bot → recreate database → `pg_restore` → restart → verify startup lines. Any failure after the drop re-restores the safety dump (drop, recreate, `pg_restore`) and starts the stack again; the safety dump is deleted on success and kept (path printed) if even that fails.

**In-bot commands** (`Commands/BackupCommands/`, all tier 4, DM-usable): `!backup` (on-demand dump + name/size reply), `!backups` (newest first, ≤ 10), `!restorebackup <name>` → confirm. `SidecarBackupManager` (behind `IBackupManager`) delegates the work to the sidecar over request files: the bot writes `.requests/<id>.req` (temp name + rename), the sidecar executes at its next wake and writes `<id>.result`, which the bot polls until `Backups:RequestTimeoutSeconds` (default 300 s); a timeout leaves the request for the sidecar's expiry sweep. The bot never runs pg tools, so no database credential appears in a process argument, and the dump/restore logic exists only in the sidecar script. A restore enters **maintenance mode** (FR-98): a singleton flag whose entry is atomic (`Interlocked.CompareExchange` — a second concurrent restore is refused with an in-channel reply) that declines every other command (and MCP `run_command`) and pauses the delivery engine and quote-of-the-day loop so nothing is marked failed; pooled connections cleared before, guild-settings cache invalidated after. The delegated restore validates the dump's catalog first and runs `pg_restore --clean --if-exists --exit-on-error` (`--clean` cannot combine with `--single-transaction`; a mid-restore failure can leave partial state — the bot says so and the host script is the recovery path).

### 5.3 Weekly dependency security scan

`Jenkinsfile.security` — separate scheduled job (cron `0 4 * * 0`), deliberately not the main job and holding **no credentials**, so a scan can never reach production:

```mermaid
flowchart TD
    B["Build (warnings as errors, no tests)"] --> S["SBOM (pinned dotnet CycloneDX per project + pinned jq)"]
    S --> I["Image (docker build --pull + docker save the deployment image — never pushed or started)"]
    I --> SC["Scan (Trivy over SBOMs + saved tarball, JSON, --exit-code 0: findings never fail a stage; tool/DB failures fail the build)"]
    SC --> R["Report (jq severity summary + fixable/awaiting-upstream split; HIGH/CRITICAL in the deployed tree —<br/>HambotV2 SBOM + image, BotTests excluded — mark the build UNSTABLE, never FAILED);<br/>artifacts under security/ archived (~26 builds)"]
```

Base images are pulled in both builds — the scan's `docker build --pull` and the deploy's `docker compose build --pull` (§5.1) — so a cached base layer cannot pin the report to a runtime/OS patch the registry already replaced. Findings split on `FixedVersion`: one with a published fix clears on the next build once installed; one without is accepted risk — listed, never hidden behind an ignore file. The Jenkins container needs the host Docker socket + CLI mounted for the Image stage (same accepted trade-off as §5.1).

### 5.4 Automated fix PRs for CRITICAL scan findings

`Jenkinsfile.security-fix` — a third job, fired by an `upstream` trigger every time the §5.3 scan job completes (threshold UNSTABLE: SUCCESS and UNSTABLE fire, FAILURE/ABORTED do not — a broken scan never produces a PR). It holds only a GitHub PAT (contents + pull requests write): never deploy or bot credentials, never merges, never touches the running stack.

```mermaid
flowchart TD
    A["Checkout security/autofix-criticals from origin/master"] --> B["copyArtifacts(lastWithArtifacts) from the §5.3 job"]
    B --> C["pinned jq + gh installed into the workspace"]
    C --> D["scripts/security/autofix-criticals.sh — CRITICAL findings only; every direct PackageReference whose package<br/>has a published FixedVersion is bumped to the highest fixed version within the installed major<br/>(a cross-major fix is a breaking-change decision, left for a human)"]
    D --> E["dotnet build + test on the patched tree (red = no PR)"]
    E --> F["git push --force-with-lease (the branch is automation-owned) → gh pr create (draft by default)"]
```

Auto-fixable: CRITICAL NuGet findings with a `FixedVersion` in the installed major that map to a direct `PackageReference` in `HambotV2/HambotV2.csproj` / `BotTests/BotTests.csproj`. Everything else — cross-major fixes, transitive-only packages, no published fix, image/apt layers — is listed in the PR body as manual notes. No actionable CRITICALs → green build, no PR. Full setup guide: [`jenkins-cicd.md`](jenkins-cicd.md) §11.

## 6. Testing

- `BotTests/` (MSTest + Moq) runs without a database or token: Moq doubles the Discord message surface; command/permission tests run against EF Core InMemory through `IDatabaseContext` (isolated database per test); time-sensitive logic uses `FakeTimeProvider`.
- Coverage: each design section names its covering suites in its `Tests:` line. Cross-cutting contracts are asserted once: the registration contract in `TestCommandInfrastructure`, pipeline outcomes + audit in `TestCommandHandler`, startup config validation in `TestConfigurationValidator`.
- Build and run: `dotnet build HambotV2.sln` / `dotnet test HambotV2.sln`. The build is warning-free; CI treats warnings as errors.

## 7. Conventions

- C# with nullable reference types and implicit usings; bot-internal types are `internal` (tests rely on `InternalsVisibleTo`, which also grants Moq's proxy assembly).
- Command names must be lowercase.
- DI lifetimes: `CommandService` singleton; `CommandHandler`, `PermissionsService`, `DatabaseContext` transient — the handler is resolved per message and disposed after use.
- Comments: only non-obvious constraints/whys — a comment the code already says is deleted. Explanations are at most one sentence; longer behavior contracts live in this document and are referenced from code as `See docs/software-design.md §x.y` — at most a design section, never a requirements item: FR-xx/NFR-xx never appear in code, tests, scripts, pipelines, or comments (traceability lives in `docs/software-requirements.md`). XML docs are one or two lines.

## 8. Known Design Considerations / Current Limitations

- CI/CD: the `Jenkinsfile` builds, tests, and auto-deploys version tags only; ordinary pushes (including `master`) never deploy. A second scheduled pipeline (`Jenkinsfile.security`, §5.3) runs the weekly dependency scan and never deploys. A third (`Jenkinsfile.security-fix`, §5.4) turns the scan's CRITICAL findings into an automatically opened fix PR; it never merges.
- Link reposts (§3.23) honor FR-193's skip list only: a member who suppresses a preview by wrapping the URL in `<…>` gets the link reposted anyway. Honoring that intent is an FR-193 change, not a design detail.
