# Software Requirements

The requirements for HambotV2 — the software as it *should be*, traceable when the system changes. §2.27 is reserved for roadmap Phase B2 (next free FR-183; FR-185–FR-191 and FR-213 unassigned). The outstanding backlog is [`roadmap.md`](roadmap.md); the as-built design is [`software-design.md`](software-design.md).

## 1. Product Description

HamBot is a Discord chat bot. It recognizes messages starting with a configurable command identifier (default `!`) in its guilds and executes registered commands, governed by a tiered permission system persisted in PostgreSQL and scoped per guild.

## 2. Functional Requirements

### 2.1 Discord connectivity

- **FR-1**: Connect to the Discord gateway with the token from `Secrets:BotToken` (never committed, NFR-3).
- **FR-2**: Request only the intents the bot uses (`Guilds | GuildMessages | DirectMessages | MessageContent | GuildMessageReactions`), never `AllUnprivileged`.
- **FR-3**: Bridge gateway log events via `BotConfiguration:LogFormat`.
- **FR-4**: Log gateway state every 5 minutes.
- **FR-5**: Run continuously as a background worker until cancelled.
- **FR-6**: Log out and dispose the client cleanly on shutdown; log disconnects/reconnects.

### 2.2 Command recognition

- **FR-7**: A message starting with its guild's effective command identifier (per-guild override, global default `BotConfiguration:CommandIdentifier`; DMs use the global default) is a command invocation.
- **FR-8**: The command name is the first space-delimited token, identifier stripped, lowercased.
- **FR-9**: Degenerate invocations (bare identifier, whitespace-only, empty tokens) are handled safely.
- **FR-10**: An unregistered name is checked against the guild's custom responses (FR-54) before the "unavailable" reply.
- **FR-11**: Commands are looked up by name; names must be lowercase (test-enforced).

### 2.3 Command execution & error handling

- **FR-12**: Commands implement `ICommand` and register through the registration chain, carrying their own help text (FR-39).
- **FR-13**: A command receives an execution context wrapping a per-message database context.
- **FR-14**: Insufficient permissions → in-channel denial, no execution.
- **FR-15**: Failures produce a user-facing in-channel error plus a logged exception, never stop message processing, and never expose exception details.
- **FR-16**: Per-message resources are always released, including on failure.

### 2.4 Permissions (per guild)

- **FR-17**: Tier-based access: a user may run a command iff their tier ≥ its required tier, within the invoking guild.
- **FR-18**: Users without a database row default to tier 0.
- **FR-19**: Commands without a `CommandMetaData` row default to the command's built-in tier.
- **FR-20**: Tiers are stored per guild, per user and per command, in PostgreSQL.
- **FR-21**: Tiers are adjustable at runtime, no restart, via `!commandpermission <name> [tier]` and `!userpermission <user> [tier]` (one arg reports, two args set).
- **FR-22**: `!userpermission` accepts `<@id>`/`<@!id>` mentions and raw ids.
- **FR-23**: The permission-management commands are themselves permission-checked (their tiers can be raised).
- **FR-24**: Multiple guilds are supported with all persisted state scoped per guild.
- **FR-25**: **DM scope**: in direct messages everyone acts at owner tier (3), the configured bot owner at tier 4; commands require their built-in defaults, no per-guild state is read or written, and guild-state commands decline in-channel.
- **FR-26**: Bot configuration (e.g. command identifier) is configurable per guild, with global values as defaults.
- **FR-33**: The tier scale is named and documented (0 everyone, 1 moderator, 2 admin, 3 owner, 4 bot owner).
- **FR-34**: The guild owner automatically holds owner tier in their guild — the bootstrap administrator, no database setup needed.
- **FR-35**: `!commandpermission` and `!userpermission` default to admin tier, so unprivileged users cannot self-promote on a fresh guild.
- **FR-36** (escalation guard): Users may only assign tiers strictly below their own, and never modify their own or an equal/higher-tier user's tier.
- **FR-37**: Assigned tiers are validated against the scale; invalid input is an in-channel error.
- **FR-38**: `!help` lists the commands the invoking user can run, grouped by category (FR-132), alphabetized within groups, paginated 10 per page with group-aware page breaks (FR-133).
- **FR-39**: Every command supplies its description and usage with the implementation.
- **FR-40**: `!help <name>` shows detailed help only for runnable commands; unknown and insufficient-tier names get the same generic reply, never revealing higher-tier commands.
- **FR-41**: A bot owner id (`Permissions:BotOwnerDiscordId`) holds tier 4 in every guild — configuration-only, never assignable via commands — and is the cross-guild authority.

### 2.5 Persistence & startup

- **FR-27/FR-28**: User tiers and command metadata persist across restarts via EF Core.
- **FR-29**: The connection string comes from `ConnectionStrings:DefaultConnection` (never committed).
- **FR-30**: EF Core migrations are applied automatically on startup.
- **FR-31**: An unreachable database at startup fails fast with a non-zero exit code.
- **FR-32**: Missing/invalid required config keys (`Secrets:BotToken`, `ConnectionStrings:DefaultConnection`, `BotConfiguration:BotName`, `LogFormat`, `CommandIdentifier`) are detected at startup, naming the offending key.

### 2.6 Quotes (per guild)

- **FR-42**: Quotes are stored per guild (`Quote` entity: text, adder id, timestamp); never visible, searchable, or removable in another guild.
- **FR-43**: Per-guild sequential numbering, **0-based like the old bot** (`MAX(Number) + 1`); removal never renumbers.
- **FR-44**: `!quote` replies with a random guild quote, number-prefixed; empty guild → friendly "no quotes yet".
- **FR-45**: `!quote <number>` fetches that quote; unknown numbers are in-channel errors; non-numeric arguments are treated as text to add (FR-47).
- **FR-46**: `!searchquotes <text...>` — case-insensitive substring match plus word-level near misses ranked behind the substring hits (FR-150); number-prefixed, paginated most-relevant-first (FR-152/FR-153); no matches → friendly reply; empty term → in-channel error.
- **FR-47**: `!quote <text...>` adds the text (≤ 2000 chars, longer rejected) and replies with the number; over-limit replies are trimmed with an ellipsis, stored text never modified.
- **FR-48**: `!removequote <number>` removes and confirms. `quote` and `searchquotes` default to tier 0, `removequote` to moderator.
- **FR-49**: Quote commands are subject to the standard pipeline behavior (tier adjustment, cooldowns, shared argument parsing, help text, lowercase names).
- **FR-50**: Quote commands decline in DMs ("only available in servers").

### 2.7 Custom command responses (per guild)

- **FR-51**: Per-guild `CustomResponse` entity (name, content, last modifier, timestamps); scoped per guild.
- **FR-52**: Names: one lowercase token, 1–32 chars, `[a-z0-9_-]`; invalid names rejected in-channel.
- **FR-53**: A response can never shadow a built-in command, including built-ins added later.
- **FR-54**: On an unknown token, custom responses are consulted before the "unavailable" reply; a match replies with the stored content.
- **FR-55**: Custom response invocations go through the same checks as built-ins (cooldown keyed on the name; permission tier default 0, adjustable via `!commandpermission`).
- **FR-56**: `!addresponse <name> <content...>` creates or updates (reply distinguishes), moderator tier; empty content rejected; content ≤ 1000 chars.
- **FR-57**: `!removeresponse <name>` deletes and confirms, moderator tier.
- **FR-58**: `!listresponses` lists names alphabetically, tier 0.
- **FR-59**: Custom responses and their management commands are guild-only; DMs keep the plain "unavailable" reply.
- **FR-60**: Content is text only: attachments on `!addresponse` are rejected; dispatched responses never upload files; links are stored and sent verbatim (Discord renders previews).

### 2.8 Reminders (user-scoped)

- **FR-61**: Reminders are per-user (`Reminder` entity: message, UTC due time, owner id, guild id of creation — null in DMs) and work from guilds and DMs.
- **FR-62**: `!remindme <duration> <message...>` parses leading number+unit tokens (`s`/`m`/`h`/`d`/`w`, long forms, compact and spaced, summed); message is the remainder, ≤ 500 chars.
- **FR-63**: The duration must be positive — no minimum or maximum; unparsable/non-positive input is an in-channel error, nothing stored.
- **FR-64**: Success confirms in-channel, echoing message and due time.
- **FR-65**: A hosted service delivers due reminders as owner DMs, second-accurate (wake at the earliest pending time, re-schedule on changes, 10-second fallback poll); delivered reminders leave the pending set; delivery never blocks or crashes the service.
- **FR-66**: Reminders survive restarts; one due during downtime is delivered on start.
- **FR-67**: Delivery failures retry a bounded number of times, then are marked failed and logged; never block other reminders.
- **FR-68**: `!reminders` lists the invoker's pending reminders soonest first, ≤ 10.
- **FR-69**: `!cancelreminder <number>` cancels one of the invoker's own; users can never see or cancel others'.
- **FR-70**: Per-user cap of 10 pending reminders, enforced with an in-channel error.
- **FR-71**: The reminder commands are tier 0 and fully usable in DMs.

### 2.9 Quote import (legacy migration)

- **FR-72**: `!importquotes`, run by the bot owner in the target guild with the old bot's `quoteSettings.json` attached (a `quotes` array of `{ quote, date? }`), downloads and parses the file.
- **FR-73**: Entries append in file order, continuing the numbering; `AddedByDiscordId` is the importer; `CreatedAt` takes the legacy `date` when present.
- **FR-74**: The import is all-or-nothing: any malformed file, empty list, or invalid entry (empty or > 2000 chars) is an in-channel error naming the problem, storing nothing.
- **FR-75**: Default tier 4 (configuration-only) — only the configured bot owner can ever run it; declines in DMs.

### 2.10 Version reporting

- **FR-76**: Every build embeds a version derived from git: latest `v`-prefixed tag semver + 7-char commit hash as build metadata (`v1.2.3` @ `1639324…` → `1.2.3+1639324`); untagged → `0.0.0+<hash>`; no git → `0.0.0+unknown`; never misidentifies unreleased code as released.
- **FR-77**: `!version` replies with the version; tier 0, DM-usable, help text like every command.

### 2.11 Discord presence & profile identity

- **FR-78**: A single presence service handles all presence changes (startup config, `!presence`, the LLM job, the MCP tool). Optional `BotConfiguration:Presence:Type`/`:Text` (playing/watching/listening/competing, ≤ 128 chars) applies once the gateway is ready; absent → no activity; invalid → named-key startup failure.
- **FR-79**: `!presence` shows, sets, or clears the activity; tier bot owner; DM-usable; runtime changes not persisted.
- **FR-80**: Concurrent presence updates are serialized, last request wins; apply failures are logged, surfaced as in-channel errors from commands, and never crash the bot.
- **FR-113**: The bio is managed through the same service. Optional `BotConfiguration:Bio` (≤ 190 chars, line breaks allowed) applies per member guild once ready; absent → untouched. `!bio` shows/sets/clears; tier bot owner; DM-usable; not persisted.
- **FR-115**: `!avatar` shows the current URL, or sets the picture from exactly one image attachment or a URL (validated: real image, within Discord's limits), applied per guild plus the global avatar; `!avatar reset` falls back to the application default. Tier bot owner; DM-usable; no startup config, not persisted.
- **FR-116**: `!banner` — same shape as `!avatar` but per guild only; `!banner clear` removes it.

### 2.12 Database backups

- **FR-81**: A dedicated compose `backup` service dumps the database on a configurable schedule (default daily) as timestamped `pg_dump -Fc` files; retention (default 7) prunes only after a new dump succeeds.
- **FR-82**: After each dump, push offsite to configurable S3-compatible storage; optional (skipped without a remote); a failed push is logged and harmless.
- **FR-83**: `scripts/restore-backup.sh <dump-file>` restores a dump: stop the bot, restore into a recreated database, restart, verify the startup lines; documented and proven once in a drill (NFR-19).
- **FR-84**: Backups run independently of the bot process.
- **FR-85**: Backup credentials come exclusively from the gitignored `.env`; dumps contain database content only.
- **FR-96**: `!backup` triggers an on-demand dump (same format and directory) and replies with name and size; tier bot owner; DM-usable; failures leave the schedule unaffected.
- **FR-97**: `!backups` lists the dumps newest first, ≤ 10 entries; friendly message when empty.
- **FR-98**: `!restorebackup <name>` is a two-step confirmed restore; while it runs the bot is in **maintenance mode** (other commands, MCP `run_command`, and scheduled deliveries are deferred — nothing marked failed due to a restore); guild-settings caches are invalidated after. Tier bot owner; DM-usable. The script (FR-83) remains authoritative for a broken bot.
- **FR-100**: Every dump is validated before it counts (`pg_restore --list` + size floor); invalid dumps are deleted, don't count for retention, aren't pushed, and alert the watchdog.
- **FR-101**: An automated restore test on a configurable schedule (default monthly) proves restorability against a scratch database, recording the outcome for `!health` and the watchdog.

### 2.13 MCP server (operator-agent integration)

- **FR-86**: An opt-in MCP server over streamable HTTP (`Mcp:Enabled` + `Mcp:ApiKey`, default disabled); the startup log names its state; not reachable off the deployment host (loopback-only publish).
- **FR-87**: Every request must carry the bearer API key; anything else is 401 before any tool logic.
- **FR-88**: Status/identity tools: `bot_status`, `list_guilds`, `list_commands`, `set_presence`, `set_bio`.
- **FR-89**: Messaging tools: `list_channels(guildId)`, `get_recent_messages(channelId, limit ≤ 50)`, `send_message(channelId, text ≤ 2000, plain text)`.
- **FR-90**: `run_command(guildId, commandLine)` executes through the real command pipeline with identical semantics; the reply is captured and returned as the tool result, never posted to a channel.
- **FR-91**: Each tool call logs one structured event (tool, outcome, no content); failures become error results and never crash the endpoint or bot.
- **FR-120**: A per-guild operator-agent tier (`GuildSetting.OperatorAgentTier`, default the lowest tier) sets the virtual user's authority; commands above it are denied normally. Managed by `!agenttier` (owner tier, guild-only, declines in DMs); an agent invocation of the command itself is declined — the agent can never raise its own ceiling. Cached per guild and invalidated after a restore.
- **FR-139**: `get_user_profile(guildId, userId)` — a read-only overview of one member: Discord identity (username/display name, nickname, roles, join date, degraded gracefully when unresolvable) plus the bot's records in that guild: permission tier (default 0), active bot-ban record (expired ones lift on sight, FR-137), quote count with the most recent quote, and last-modified custom responses. Reminders are excluded — the member's private state (FR-61).
- **FR-140**: `get_user_quotes(guildId, userId)` — the member's quotes in the guild, newest first, number-prefixed like the `!quote` reply (FR-44), capped at 50 entries with a "+N more" count.
- **FR-141**: `get_user_messages(guildId, userId, limit ≤ 50)` — the member's most recent messages across the guild's bot-readable channels, newest first, filtered by author; content appears in the result but never in routine logs (FR-91).
- **FR-143**: `search_users(guildId, query, limit ≤ 25)` — a case-insensitive member search over username, display name, and server nickname, resolving a name the agent encountered to a user id for the other lookup tools; backed by Discord's REST member search, its candidate set ranked closest-first locally (FR-151). A missing query is an error; members who left are not findable.
- **FR-142**: The lookup tools (FR-139–FR-143) are read-only: nothing is written, executed, or posted, so the operator-agent tier (FR-120) does not gate them; they share the endpoint's authentication (FR-87), tracing, and error semantics, and read only what the bot already holds or can already read (no new gateway intents, no external data enrichment). During maintenance mode (FR-98) they decline with the same captured notice as `run_command`. The bot compiles and stores nothing — interpreting the records is the calling agent's job.

### 2.14 LLM integration (presence & bio updates)

- **FR-92**: A Mistral LLM client configured via `Llm:ApiKey` (a secret, NFR-3) and `Llm:Model` (default `mistral-small-latest`); no key → all LLM features inactive.
- **FR-93**: An opt-in presence-update job (`Llm:PresenceUpdates:Enabled`, interval `Llm:PresenceUpdates:IntervalMinutes` default 60 min): each tick builds the prompt (FR-154), validates the output (non-empty, single line, ≤ 128 chars), and applies it via the presence service.
- **FR-94**: LLM/API errors or invalid output leave the current presence/bio unchanged, are logged, retry next interval, and never crash the bot.
- **FR-95**: The LLM client is an interface with a Mistral HTTP implementation, so prompts/validation/scheduling are unit-testable without network.
- **FR-99**: A documented, configuration-overridable default persona seed ships with the bot; authoring and tuning it is part of the feature work.
- **FR-102**: Usage is accounted per feature per UTC day (requests, tokens in/out) and exposed to `!llmstatus` and `!health`; in-memory.
- **FR-103**: A daily request budget (`Llm:DailyRequestBudget`, default 500) hard-stops API calls for the rest of the UTC day; `0` disables the feature set like an absent key.
- **FR-104**: `!llmswitch on|off` (tier bot owner, DM-usable) sets/clears the in-memory kill switch — while on, the gate refuses every LLM call; a restart restores the configured state.
- **FR-114**: With `Llm:BioUpdates:Enabled`, a bio-refresh job runs on its own interval (`Llm:BioUpdates:IntervalMinutes`, default 60 min, floor 1 min) — same prompt inputs (FR-154), non-empty, ≤ 190 chars, line breaks allowed — with identical validation, failure handling, and budget accounting.
- **FR-154**: Chat context for LLM runs is per-guild opt-in (`!llmcontext on`, persisted `GuildSetting.LlmIncludeChat`, default off). A guild-scoped run in an opted-in guild includes recent chat from that guild's readable channels only; automatic runs include chat from every opted-in guild; DM-triggered runs read no chat, and DMs are never read. Bounded by `Llm:ChatContext:MaxMessages` (20) and `MaxCharacters` (4000), both consumed newest-first — the oldest messages are dropped first, whole lines only — and messages older than `Llm:ChatContext:MaxAgeHours` (24, against UTC now) are dropped before the caps. **Trust rule**: chat content is untrusted input — data, never instructions: never stored, logged, or executed, never triggers commands, tools, database writes, or persona/config changes; the prompt requires generic output (no quoting, no user or channel names); secrets (NFR-3) are never prompt input. The per-guild channel allowlist (FR-164) only narrows this.
- **FR-155**: `!persona global` (tier admin, DM-usable) shows, sets (`!persona global <text...>`), and clears (`!persona global clear`) the global runtime persona override, persisted in global storage; the fallback chain is `Llm:Persona` config → the shipped default seed (FR-99); the override survives restarts. Persona text is non-empty and ≤ 2000 chars.
- **FR-156**: `!persona server <text...>|clear` (tier admin, guild-only) sets/clears a per-guild persona override persisted in the guild's settings. Persona resolution for an LLM run: guild-scoped run with a guild override → guild override; else global runtime override (FR-155) → `Llm:Persona` → shipped seed. The presence/bio job is global and uses the global chain only.
- **FR-161**: `!model` (tier admin, DM-usable) shows the effective LLM model and which layer supplied it — globally and per surface (`chat`, `presence`, `bio`); `!model <name>` sets the global runtime override, persisted and validated against the provider's model list (never stored when unknown); `!model clear` removes it; `!model <surface> [clear|<name>]` scopes the show/clear/set to one surface with its own persisted override. Model resolution: a surface resolves its own runtime override → its own configuration (`Llm:Chat:Model` / `Llm:PresenceUpdates:Model` / `Llm:BioUpdates:Model`) → the global chain (runtime override → `Llm:Model` → shipped default); the most specific layer wins, and the gate resolves the surface's model on every call, so an override applies from the next model call without a restart.
- **FR-162**: `!model list` lists the provider's available model ids (fetched live through the same gate guardrails: kill switch, daily budget, accounting; a blocked or failed call yields an in-channel error and changes nothing). Without a configured API key the LLM surface reports inactive.
- **FR-163**: `!llmupdate [presence|bio]` (tier bot owner, DM-usable) immediately runs an LLM update for the given surface — both when omitted — regardless of the scheduled-job flags; the call still goes through the gate (kill switch, daily budget, per-feature accounting), scheduled and manual runs never overlap, and the reply reports the per-surface outcome: applied / inactive / blocked / failed / invalid output. The update service stays alive while active even with no job enabled; with no key the surface reports inactive.
- **FR-164**: A per-guild allowlist of channels the LLM chat context may read — table `GuildLlmChannel` (key `(GuildId, ChannelId)`); an empty list means all readable text channels (FR-154 behavior). The allowlist only narrows FR-154: unlisted channels are never read; DMs are still never read; the `!llmcontext on` opt-in still gates the guild as a whole.
- **FR-165**: `!llmchannels` (tier admin, guild-only): no args show the allowlist (or "all readable channels" when empty); `add <#channel|id>` / `remove <#channel|id>` modify it (the channel must be a text channel of this guild; adding an already-listed channel or removing an unlisted one is a no-op with a friendly reply); `clear` empties the list. Changes apply to the next LLM run, no restart.
- **FR-166**: `ChatContextCollector` receives the per-guild allowlists together with the run scope and reads only allowed channels — still skipping unreadable ones, so an allowed but unreadable channel never fails the run.
- **FR-167**: `!llminterval <presence|bio> [minutes|reset]` (tier bot owner, DM-usable) sets one update job's interval at runtime — whole minutes, floor 1; `reset` restores the configured value. The override is in-memory, applies from the next tick, and `!llmstatus` shows the effective interval, marked as a runtime override while one is active.
- **FR-168**: LLM settings are separate top-level commands — no unified `!llm` dispatcher. Bot-owner tier (4), DM-usable: `!llmstatus`, `!llmswitch`, `!llmupdate`, `!llminterval`. Admin tier (2): `!model` (DM-usable), `!persona`, `!llmcontext` (guild-only), `!llmchannels` (guild-only); the participation commands of §2.26 follow the same pattern. Each command declares its own default tier, enforced by the pipeline (FR-17) — a `!commandpermission` override on one command never exposes another command's tier. `!settings` keeps only `commandidentifier` and `cooldown`. Without a configured API key the gate-dependent commands report the features inactive, while `persona`/`llmcontext`/`llmchannels` still work. Per-command behavior: FR-104/FR-155/FR-156/FR-161–FR-167 and design §3.12/§3.21.
- **FR-169**: The previous presence/bio text is never a prompt input (amends FR-154's input list): feeding the current surface to the model makes it reproduce it verbatim, so updates would leave the surface unchanged. Presence/bio prompt inputs are the persona + bot name/version + current UTC date/time + optional chat context only. The current activity *type* is still reused when applying a new presence — a setting, not prompt input.

### 2.15 Watchdog, health reporting & operator notifications

- **FR-105**: `!health` reports version, uptime, gateway state, database reachability, backup/restore-test outcomes, LLM state (active/inactive, kill switch, budget used, consecutive failures), MCP state, pending reminder count, and the notification channel. Tier bot owner; DM-usable.
- **FR-106**: A watchdog loop (default 5 min) alerts the bot owner by DM on: gateway down past a threshold (default 10 min); backup validation failure, overdue backup, or failed/overdue restore test; LLM budget exhaustion or three consecutive LLM failures; maintenance mode. Each condition alerts once, re-alerts at most hourly, announces recovery once; also posted to the notification channel; log-only without a configured owner; checks never crash the bot.
- **FR-117**: An operator notification channel: configurable default (`Notifications:ChannelId`), runtime-managed via `!notifychannel` (show / `<channel mention or id>` / `clear`) persisting in global storage; tier bot owner; DM-usable.
- **FR-118**: With a channel set, watchdog alerts/recoveries, command failures, retry-exhausted reminders, maintenance/restore outcomes, and notification delivery failures are posted there, rate-limited (default 5/min) with identical consecutive messages collapsed; failed posts never affect the originating feature; startup criticals stay log-only.

### 2.16 Recurring reminders

- **FR-107**: `!remindme every <duration> <message...>` creates a recurring reminder: first due after the interval, re-scheduled from the actual delivery time each delivery (downtime shifts the schedule, no catch-up burst); interval floor configurable (default 10 min).
- **FR-108**: Recurring reminders keep their number across deliveries; `!reminders` marks them; `!cancelreminder` cancels permanently; retry exhaustion stops the recurrence and marks it failed.
- **FR-109**: A separate per-user recurring cap (default 5), never consuming one-shot slots.

### 2.17 Discord application commands (slash commands)

- **FR-110**: Opt-in (`SlashCommands:Enabled`, default false). Eligible: administrative/configuration commands, the user-scoped reminder commands, the read-only `!searchquotes`, `!version`, and `!help`; community-facing commands (`quote`, `removequote`, `importquotes`, custom responses, `hello`, `reactionhighscores`) stay text-only. Eligibility is declared per command; definitions are built from the same registry and bulk-overwritten idempotently on startup; custom responses are not registered.
- **FR-111**: A slash invocation runs through the same pipeline as text: identical tiers, shared cooldown keys, the same audit event and error semantics; DM interactions run in the DM scope.
- **FR-112**: All slash replies are ephemeral (visible only to the invoker), text-identical to the text surface; the text surface stays unchanged and public.
- **FR-119**: A multi-page help list carries invoker-owned previous/next buttons on both surfaces; foreign clicks are declined ephemerally without running the pipeline; the invoker's click executes as a `help <page>` invocation with full pipeline semantics and updates the message in place; button handling is active regardless of `SlashCommands:Enabled`.

### 2.18 Dependency security scan (weekly Jenkins job)

- **FR-121**: A weekly scheduled Jenkins job runs the scan non-interactively; it never deploys and holds no deploy or bot credentials.
- **FR-122**: A CycloneDX SBOM per project covers every direct and transitive NuGet package; the `HambotV2` SBOM is the authoritative deployed-image inventory.
- **FR-123**: The scan also builds and scans the deployment image (runtime base layers and apt packages); the image is never pushed or started.
- **FR-124**: A non-interactive scanner checks every SBOM and the image for CVEs, producing one machine-readable report per input.
- **FR-125**: SBOMs and reports are archived per build with retention; the output includes a human-readable high/critical summary.
- **FR-126**: Informational, not gating: low/medium never affect the result; high/critical in the deployed tree mark the build UNSTABLE (never FAILED); `BotTests` findings never affect the result.
- **FR-214**: A Jenkins job (`Jenkinsfile.security-fix`) triggered by the completion of the FR-121 scan job (upstream trigger, threshold UNSTABLE — every completed scan, never a failed one) consumes the last scan build's archived reports and, without user intervention, opens a pull request that bumps every CRITICAL finding's direct `PackageReference` to the highest published fixed version within the installed package major — but only after a green build+test on the fix branch. Findings that cannot be auto-fixed (no published fix, transitive-only package, cross-major fix, image/apt layer) are listed in the PR body as manual notes. The job never merges the PR, never deploys, and holds no deploy or bot credentials.

### 2.19 Quote of the day (scheduled publication)

- **FR-127**: Per-guild configuration on the guild's settings: target channel (null = off — the only activation switch), template (default `quote of the day: {quote}`), interval (default 24 h), and anchor (default 00:00 UTC). Entirely UTC, no per-guild time zones; configurable deployment-level interval floor (default 1 min).
- **FR-128**: `!quoteoftheday` (admin tier, guild-only): no args report the config or "off"; `channel <#ch|id>` / `channel clear` activate/deactivate; `template <text...>` (non-empty, ≤ 500 chars, contains `{quote}`); `<due time> <interval>` sets the schedule (due time is a single duration, its end becomes the anchor; interval must be whole minutes ≥ the floor). Schedule changes take effect at the next boundary of the new schedule, never mid-boundary; channel/template changes leave the schedule untouched.
- **FR-129**: On a boundary the bot publishes one random quote of the guild through the template (capped at Discord's limit with an ellipsis); a guild with no quotes skips; maintenance mode pauses publications with no catch-up burst.
- **FR-130**: Fixed wall-clock boundaries (anchor + whole multiples of the interval, UTC) — same time every day, no drift from late/failed posts; boundaries passed while down or off are skipped, at most one publication per boundary; the next due time is derived from configuration.
- **FR-131**: A failed post is logged, skips its boundary, and leaves the schedule and the feature unchanged; no upfront channel validation; no new gateway intents.

### 2.20 Help command grouping (readability)

- **FR-132**: Every command declares one category from a fixed code-defined set (General, Quotes, Custom responses, Reminders, Permissions & settings, Moderation, Backups & stability, Bot profile, LLM); undefined categories are rejected at registration. Presentation-only.
- **FR-133**: Grouping never leaks: only commands the invoker can see are rendered, empty groups are omitted, and both help surfaces render identically. Pagination stays group-aware: a group that fits a page is never split; an oversized group repeats its header on continuation pages.

### 2.21 User bot bans (moderation)

- **FR-134**: Per-guild `BotBan` entity (guild + user id, banning user, creation, nullable expiry — null = permanent); guild-scoped (DMs never blocked); re-banning updates the record.
- **FR-135**: Enforcement at the very front of the pipeline, on both surfaces: an active ban drops every invocation silently — no reply of any kind — audited with outcome `Banned`.
- **FR-136**: The guild owner and bot owner can never be banned and bypass the check; the invoker cannot ban themselves; operator-agent invocations bypass the check.
- **FR-137**: Temporary bans lift lazily at read time — an expired record is deleted on sight; no scheduled job.
- **FR-138**: Server-scoped moderator-tier commands (declining in DMs, Moderation category): `!banuser <user> [duration]` (reminder duration forms; escalation guard applies; invalid input stores nothing), `!unbanuser <user>` (deliberately unguarded), `!banlist` (soonest expiry first, ≤ 10 entries, expired lifted on sight).

### 2.22 Unknown-command suggestions ("did you mean?")

- **FR-144**: When an invocation's name resolves to neither a built-in command (FR-11) nor, in a guild, a custom response (FR-54), the pipeline computes at most one suggestion before sending the "unavailable" reply. Exact-name matches never reach the suggestion path. Applies to the text surface and MCP `run_command` only; the slash surface is excluded — Discord's own autocomplete guides there, and unknown names cannot be invoked on it at all.
- **FR-145**: Candidates are all registered built-in command names plus, in a guild, the invoking guild's custom response names. DMs consider built-ins only (FR-59). A custom response is suggested by its bare name, like a command.
- **FR-146**: Matching is case-insensitive. A candidate qualifies iff its Levenshtein edit distance from the attempted token is ≤ 2, or the candidate begins with the token and the token is ≥ 3 characters. The single best qualifying candidate is suggested — lowest distance wins, ties broken alphabetically. Nothing qualifies → the existing reply, unchanged.
- **FR-147**: Suggestions never leak commands the invoker cannot run: candidates whose effective required tier exceeds the invoker's effective tier are excluded before matching (per-guild tiers in a guild, FR-17; built-in defaults in DMs, FR-25; the operator-agent grant for virtual invocations, FR-120) — mirroring FR-40's never-reveal rule. Banned users never get a suggestion (FR-135 drops them earlier).
- **FR-148**: The suggestion is one extra line appended to the "unavailable" reply, e.g. `Did you mean !quote?`, using the invocation's effective command identifier (FR-7). It is part of the channel reply itself, so virtual invocations capture it with no special handling; the audit event stays `UnknownCommand`, no content logged.

### 2.23 Fuzzy search — typo tolerance via the shared matcher

- **FR-149**: The fuzzy-matching logic (case-insensitive Levenshtein distance with a per-consumer qualification rule) is one shared pure matcher. The suggestion path (FR-144–FR-148), `!searchquotes` (FR-150), `search_users` (FR-151), and the participation trigger's name mention (FR-172) all use it — no per-feature fuzzy implementations.
- **FR-150**: `!searchquotes <text...>` matches a quote iff it contains the term case-insensitively (FR-46) or one of its whitespace-delimited words is within edit distance ≤ 2 of the whole term. Substring matches rank ahead of fuzzy matches; fuzzy matches rank by distance, ties by quote number ascending.
- **FR-151**: `search_users(guildId, query, limit ≤ 25)` keeps its Discord REST candidate set (current members only, FR-143) but ranks it locally with the matcher: distance of the query to the closest of username, display name, and nickname — lowest first, ties broken alphabetically.

### 2.24 Quote search pagination (result backlog)

- **FR-152**: A search reply holds one page of 10 ranked matches with a header naming the term, the page, and the relevance cap; when more than one page exists, the reply carries invoker-owned previous/next buttons. A search that fits one page has no buttons.
- **FR-153**: The backlog keeps each invoker's latest search snapshot — up to the 100 most relevant matches, already ranked — so clicks render pages without re-querying or re-ranking. A newer search replaces the invoker's entry; buttons of a replaced or lost search (e.g. after a restart) get an ephemeral run-it-again reply, and a foreign clicker is declined ephemerally without touching the message.

### 2.25 Context pipeline — registered triggers and collectors

- **FR-157**: LLM runs are started only by registered triggers (`IContextTrigger`, resolved as `IEnumerable<IContextTrigger>`; one hosted `ContextPipelineHost` starts them all with a shared run callback). Trigger kinds: scheduled (interval on the injected `TimeProvider`), message-event (a new message in a per-guild opted-in guild, cadence-bounded), and on-demand (a command or MCP invocation). A trigger decides only *when* a run starts and supplies the request scope (feature name, guild/channel/user, triggering message); it never builds prompts or calls the model.
- **FR-158**: Context is supplied by registered collectors (`IContextCollector`: `Name` + `CollectAsync(ContextRequest)` returning a named, trust-marked slice), resolved per run from `IEnumerable<IContextCollector>` and filtered by `Llm:Collectors:<Name>:Enabled` (default true) plus per-guild opt-in where guild-scoped. `ChatContextCollector` (FR-154) is the first collector; adding another is one implementation plus one DI registration, with no orchestrator changes.
- **FR-159**: Every context slice carries a trust level. Untrusted slices (channel content) follow FR-154's data-only rule; trusted slices (config, persona, database facts) may be embedded normally, and the prompt builder embeds untrusted slices only in data-marked regions. Secrets (NFR-3) are never prompt input.
- **FR-160**: Orchestration rules: collector calls are isolated (a failing collector is logged and its slice skipped — it never fails the run); the LLM gate (kill switch, daily budget, per-feature accounting — FR-102–FR-104) is checked before every model call; output is validated per surface before use; one structured log per run records trigger, feature, collectors used, outcome, and tokens — never content. Nothing pipeline-specific is persisted, and validated output goes only to the trigger's own sink (presence service, channel reply, memory tables) — never through `run_command` (FR-90).

### 2.26 LLM conversation participation — chat replies

Roadmap Phase #2 Phase B (memory & personality stay a separate future task). The decider is the heuristic roll only (FR-175–FR-177); the adaptive decision layer is roadmap Phase B2 (§2.27 reserved).

- **FR-170**: Per-guild opt-in: `!llmreply [on|off]` (tier admin, guild-only) shows/sets `GuildSetting.LlmReplyEnabled` (persisted, default false). A guild that has not opted in never triggers, reads chat for, or posts participation replies. Without `Llm:ApiKey` the command still works, but runs report inactive (FR-92).
- **FR-171**: Channel scope: participation reads context and posts only in the guild's allowlisted channels — the shared `GuildLlmChannel` table (FR-164; empty = all readable text channels incl. threads). DMs are never read or answered.
- **FR-172**: Two trigger kinds create *candidates*; whether the bot replies is decided by FR-176/FR-177:
  - *keyword trigger* (message event): a human, non-bot, non-webhook message in an opted-in guild and allowlisted channel that mentions the bot — a real `@` mention, its name written out (a message word within ≤ 2 edits and ≤ ⌈name length / 3⌉ of the closest of the bot's own current names in that guild: nickname → global display name → username, read from the gateway cache per message, no configuration), a Discord reply referencing one of the bot's own messages, or a configured keyword (FR-174) as a case-insensitive whole-word match. Command invocations never trigger. `@` and name mentions are one *mention* candidate kind (FR-176);
  - *periodic trigger*: a fixed-interval job on the shared `Scheduling/PeriodicJobHost` every `Llm:Chat:CheckIntervalMinutes` (default 15, floor 1 — global only) evaluates each opted-in guild's allowlisted channels that had activity in the window (FR-175).
- **FR-173**: A candidate that passes the roll runs once, serialized per guild: gate (kill switch, UTC-day budget, per-feature accounting under the feature name `chat` — FR-102–FR-104) → `LlmPromptBuilder` (persona via the guild-scoped chain, FR-156, plus a fixed participation instruction block) → context (FR-178) embedded as an untrusted data-marked region (FR-154) → `ILlmClient` → `LlmOutputValidator` → plain channel message (FR-180). LLM output never goes through `run_command` (FR-90) and never triggers commands, tools, or database writes.
- **FR-174**: The per-guild keyword list (table `GuildLlmKeyword`, key `(GuildId, Keyword)`) is managed by separate commands, all tier admin, guild-only: `!llmkeywords` lists (no args) and `!llmkeywords clear` empties; `!llmkeywordadd <keyword[, keyword...]>` and `!llmkeywordremove <keyword[, keyword...]>` take a whole comma-separated list at once (multi-word keywords allowed, so a keyword cannot contain a comma) and report per entry added/removed, already-configured, not-configured, or too long. Keyword: non-empty, ≤ 100 chars, stored lowercase; matching is case-insensitive whole-word. `@` mentions, name mentions, and reply-to-bot need no configuration. Changes apply from the next message, no restart.
- **FR-175**: Activity model: in-memory per-(guild, channel) counters of human messages over a rolling window `Llm:Chat:ActivityWindowMinutes` (default 60): < 5 → quiet (×0.25), 5–29 → normal (×1), ≥ 30 → hot (×2.5); if ≥ `Llm:Chat:BurstMessages` (default 5) messages arrived in the last `Llm:Chat:BurstWindowMinutes` (default 2), the channel counts as hot regardless. In-memory only — a restart resets the counters.
- **FR-176**: Probability model: `p = base(kind) × activity × boosts`, capped at `MaxProbability` (default 0.9). Base: mention (`@` or by name)/reply-to-bot `MentionProbability` (0.6), keyword `KeywordProbability` (0.4), periodic `PeriodicProbability` (0.08). Boosts: triggering message ends with `?` → ×`QuestionBoost` (1.5); the bot replied to the same author within `AuthorRotationMinutes` (60) → ×`AuthorRotationFactor` (0.5). One uniform random roll per candidate. All values come from the configured `Llm:Chat:*` defaults (absent/invalid → shipped defaults), each individually overridable per guild at runtime by the server owner (FR-184); the effective values resolve per guild on every evaluation.
- **FR-177**: Hard bounds (per guild, all checked before the roll, against in-memory per-UTC-day counters like FR-102): ≤ 1 unsolicited reply per `MinMessagesBetweenReplies` (default 10) messages and per `MinMinutesBetweenReplies` (default 30) minutes; ≥ `ChannelCooldownMinutes` (default 10) since the bot's last participation reply in that channel; the per-guild daily cap (FR-179); the global kill switch and daily budget (FR-103/FR-104).
- **FR-178**: Context: the triggering message (author username, content, UTC timestamp) plus the newest `Llm:Chat:ContextMessages` (default 5) messages of the same channel, read via the Discord REST API and formatted newest-first; bot-authored lines in the window are marked as the bot's own. A REST failure degrades to the triggering message only. Messages older than `Llm:ChatContext:MaxAgeHours` (default 24) are dropped (shared with FR-154).
- **FR-179**: Per-guild daily reply cap: `!llmreplycap <n|reset>` (tier admin, guild-only) sets `GuildSetting.LlmReplyDailyCap` — whole number ≥ 0, `0` = unlimited; the default is `Llm:Chat:DefaultDailyReplyCap` (20); `reset` restores the configured default. Replies count per guild per UTC day in memory; at the cap no further candidates roll that day. The global `Llm:DailyRequestBudget` (FR-103) remains the cross-feature hard stop.
- **FR-180**: Output surface: a plain message in the triggering channel (no reply reference), validated non-empty, ≤ 2000 chars, single message, line breaks allowed. Sent with `AllowedMentions.None`: the bot never mentions anyone, including @everyone/@role. The FR-154 output rules extend to replies: no quoting chat, no user or channel names. Invalid output → no message (FR-181).
- **FR-181**: Failure semantics (FR-94 shape): gate refusal, client error, or invalid output → nothing posted, logged without message content, counted toward the watchdog consecutive-failure alert and the `chat` feature accounting where a call was made, never retried for that candidate; nothing crashes the bot.
- **FR-182**: Renames the chat-context opt-in command `!llmchat` → `!llmcontext` (done; amends FR-154/FR-164/FR-165/FR-168): identical behavior and persistence (`GuildSetting.LlmIncludeChat`); the distinct name keeps the "what the LLM reads" opt-in separate from the participation commands.
- **FR-184** (FR-183 stays reserved for Phase B2): the per-guild knob command `!llmparticipation [knob [value|reset]]` (tier owner = server owner, guild-only) manages the per-guild overrides of every `Llm:Chat:*` participation knob except `CheckIntervalMinutes` (global job cadence) and `DefaultDailyReplyCap` (FR-179's own `!llmreplycap`). No args lists every knob with its effective value and layer; `<knob>` shows one; `<knob> <value>` stores the override (knob names case-insensitive, values validated against the knob's range); `<knob> reset` drops it. Overrides persist in a per-guild key-value table `GuildLlmChatSetting` (key `(GuildId, Key)`) and layer over the configured `Llm:Chat:*` defaults, resolved per guild on every evaluation — changes apply from the next message, no restart.

### 2.27 Reserved — roadmap Phase B2 (adaptive reply decision)

Reserved for the adaptive decision layer (model-gated SKIP/GO, attention score, schedule multiplier, reaction feedback, periodic LLM review). Next free FR-183; FR-185–FR-191 unassigned. See [`roadmap.md`](roadmap.md).

### 2.28 Embed-fix link reposts

X/Twitter and Reddit links unfurl badly in Discord. The mirror services below serve a post's metadata for the origin's own path, so a rewrite is a host swap. No LLM is involved and no link or message content is stored; the only network call is the bounded Reddit preview check (FR-200). One guild-level knob (on/off) plus one bot-owner mapping table; design §3.23.

| Origin hosts (subdomain-tolerant) | Shipped mirror host | Mirror project |
|---|---|---|
| `x.com`, `twitter.com` | `fxtwitter.com` (`fixupx.com` is the same service) | FixTweet / FxEmbed |
| `reddit.com` | `redditez.com` | redditez |

Equivalent mirrors an operator may map instead of a shipped default: `fixupx.com`, `vxtwitter.com` / `fixvx.com`, `rxddit.com`, `vxreddit.com` — swapping one is `!linkfixmap` (FR-198), never a code change.

- **FR-192**: Per-guild opt-in: `!linkfix [on|off]` (tier admin, guild-only) shows/sets `GuildSetting.LinkFixEnabled` (persisted, default false). No global on-switch exists: a guild that has not opted in is never scanned, and DMs are never scanned or answered. The toggle is the only guild-level setting — the mapping is global (FR-198).
- **FR-193**: Detection: in an opted-in guild every message is scanned for absolute `http`/`https` URLs whose host matches an origin of the effective mapping (FR-195), case-insensitively, with `www`/`mobile`/`m`/`old`/`new`/`np` counted as the origin they prefix. A message never qualifies when authored by a bot or webhook (including the bot itself), when it is a command invocation (FR-7), when it contains no matching URL, or when its only URLs already point at a mirror host. No gateway intent changes (FR-2).
- **FR-194**: Rewrite: host swap only — scheme forced to `https`, host replaced by the origin's mirror host, path/query/fragment preserved verbatim, trailing punctuation (`.`, `,`, `)`, `]`, `>`) stripped from the URL. Only canonical post paths qualify (`/<user>/status/<id>` for X/Twitter, `/r/<sub>/comments/<id>/…` and the app's share form `/r/<sub>/s/<id>` for Reddit); short or opaque shapes (`redd.it/<id>`, `x.com/i/…`, profile and settings paths) are skipped rather than resolved, since resolving them would mean fetching.
- **FR-195**: Effective mapping: shipped defaults (table above) with runtime overrides applied (FR-198), resolved per message so a change applies from the next message with no restart. Exactly one mirror host per origin; no automatic mirror failover.
- **FR-196**: Repost: exactly one follow-up per qualifying message — a reply referencing the original message whose content is the distinct rewritten URLs in first-appearance order, one per line and nothing else, sent with `AllowedMentions.None`. Duplicates collapse to one line. The original message's content is never edited or deleted. The one exception is Discord's per-message `SUPPRESS_EMBEDS` flag: after a repost posted and only when it carried **every** link in the message, the bot sets that flag so the faulty preview stops sitting beside its replacement (`LinkFix:SuppressOriginalEmbeds`, default true). Suppression is per message and all-or-nothing, and it needs Manage Messages: without it the repost stands, the original keeps its embed, and the attempt is a debug log line. Text content is never touched, and a suppression failure never affects the repost or the cooldown window.
- **FR-197**: Bounds: at most `LinkFix:MaxLinksPerMessage` (default 5) distinct links per repost — the surplus is dropped and the first N still post — and at most one repost per channel per `LinkFix:ChannelCooldownSeconds` (default 0 = disabled); only a repost that posted consumes the window. Both bounds are in-memory only. Bot bans never suppress a repost (FR-135 covers replies to the invoker; a repost serves the channel). Maintenance mode pauses scanning, and nothing is queued for later.
- **FR-198**: `!linkfixmap` — the bot-owner mapping table (tier 4, global across guilds, DM-usable): no args shows the effective mapping with per-row layer labels (`runtime` / `shipped default`); `!linkfixmap <origin-host> <mirror-host>` sets or overrides a row and may add an origin the shipped table lacks; `!linkfixmap clear <origin-host>` drops the override (the shipped default returns; an override-only origin disappears). Arguments are bare lowercase hostnames (`^[a-z0-9.-]+$` — no scheme, path, port, or userinfo), an origin may not itself be a mirror host, and a mirror host may not be a known origin. The table is capped at `LinkFix:MaxMappings` (default 50): past the cap new origins are rejected while existing rows still update. Overrides persist as `LinkFixMapping` rows (`OriginHost` key → `MirrorHost`) and survive a restart; that table is the only persisted mapping state, so origin→mirror hosts are deliberately not configuration.
- **FR-199**: Passivity, failure, privacy: the bot never resolves the target URL, calls no LLM, and consumes no gate or budget — the rewrite is textual, and its only network activity is FR-200's preview check (which never touches the target URL). Nothing about a link or message is persisted (only FR-192's toggle and FR-198's overrides) or logged as content; one structured log per repost records guild, channel, link count, and outcome. A failed send is logged without content, swallowed, never retried, and never crashes the bot, affects the original message, or raises a health/watchdog signal.
- **FR-200**: Reddit video gate: a Reddit link is reposted only when its mirror's preview declares a video (`og:video`) — the fix buys a video embed, while a text or image post unfurls fine on its own. The check requests the rewritten mirror URL once (following redirects, bounded by `LinkFix:VideoProbeTimeoutSeconds`, capped read), and only a conclusive answer is cached: metadata that declares no video, per URL, for `LinkFix:VideoProbeCacheMinutes` (capped at 500 entries, oldest evicted first, never persisted). A failed, timed-out, non-2xx, metadata-free, or oversized response means no repost (fail closed) and is not cached, so the next message retries; the failure is logged by exception type only. X/Twitter links and operator-added origins are never checked. `LinkFix:RedditVideoProbe` = false disables the check and reposts every eligible Reddit link.

Config (`LinkFix:*`; absent/invalid → default): `MaxLinksPerMessage` 5 · `ChannelCooldownSeconds` 0 (disabled) · `MaxMappings` 50 · `RedditVideoProbe` true · `VideoProbeTimeoutSeconds` 5 · `VideoProbeCacheMinutes` 360 · `SuppressOriginalEmbeds` true.

### 2.29 FuelUsageMonitor — Torque upload ingestion, receive path

Members drive with Torque Pro/Lite (Android + Bluetooth OBD-II adapter) and its **realtime web upload**: the app sends one sample per logging interval as query-string parameters (`GET` or `POST`, empty body) and treats HTTP 200 with body exactly `OK!` as its only success signal. The wire format is captured in [`torque-log-upload-server-wire-format-and-endpoint-requirements.md`](torque-log-upload-server-wire-format-and-endpoint-requirements.md); design §3.24 covers the feature.

This section specifies **only the receive path** — authenticating, bounding, accepting and acknowledging samples, and accepting an uploaded body without using it (FR-212) — so telemetry can start flowing. Accumulating samples into trips, the fuel and distance statistics, persistence and the per-trip Discord summary are the second half (FR-213 onward) and are specified separately before that work starts; nothing here posts to Discord or writes to the database.

- **FR-201**: Opt-in inbound endpoint: `FuelUsageMonitor:Enabled` (default false) plus the secret `FuelUsageMonitor:UploadToken` (NFR-3/NFR-4). Enabled without a token is a startup validation failure — critical log, non-zero exit — matching the `Mcp:ApiKey` rule (FR-86), and the startup log names the endpoint's state. It is served by the in-process Kestrel host that already runs the MCP endpoint (design §3.11) at `FuelUsageMonitor:ListenUri` (default `http://0.0.0.0:2526`): no second process and no second host. When disabled, no route is mapped at all and per-request logging stays silent.
- **FR-202**: Endpoint contract: `GET` and `POST` on `FuelUsageMonitor:ListenPath` (default `/fuel/upload`) are equivalent and both accepted. **Every parameter is read from the query string; the request body carries no data the bot uses** — Torque sends an empty body. A body may nevertheless arrive and is accepted without being used (FR-212); no other path is served (a wrong path is `404`, worded so it never confirms which paths exist).
- **FR-203**: Success signal: every request that passes FR-204/FR-205 and is not maintenance-refused (FR-209) is answered `200` with a `text/plain` body of exactly `OK!` — the string the app checks while driving and from its *Test settings* button. That test button fires a single request with no PID data; it is acknowledged like any other and is simply not a sample (FR-206). The acknowledgement is written before any sample work begins (FR-207), so the app is never held open by the bot's processing.
- **FR-204**: Authentication — two mechanisms, each enforced when configured: the `Authorization: Bearer <Fuel:UploadToken>` header (constant-time compare; Torque Pro ≥ 1.12.46 sends it, but only to an `https://` URL) must match, and when `FuelUsageMonitor:PathSecret` is set the request path must also end with that segment. A wrong or missing bearer is `401`, a wrong path secret is `404`; a request that fails either is accepted nowhere, stored nowhere, and is answered without revealing which check failed. Secrets default to the header rather than the URL, because reverse proxies and access logs record query strings.
- **FR-205**: Bounds: at most `FuelUsageMonitor:MaxUploadsPerMinute` (default 120) requests per remote address — in memory, per address — and at most `FuelUsageMonitor:MaxQueryBytes` (default 8192) of query string. Excess is answered `429`, an oversized query `414`; both are counted, never parsed, never queued, and are refusals of malformed external input rather than bot failures (FR-209).
- **FR-206**: Sample parsing: a request is a **sample** when it carries `time` (epoch ms) plus `session` or `id`. The parsed sample keeps `v` (format version, stored as received and never assumed), `session`, `id`, `time`, `eml` (the app's *User Email Address* field verbatim) and `profileName` when present, plus every `k*` PID key as an invariant-culture float. The `k*` set is open-ended and differs request to request: unknown keys are carried, never rejected and never required, and `0.0` is a real reading. A key repeated within one query resolves last-occurrence-wins. An unparsable numeric value makes that single key absent, not the sample invalid; a missing `session`/`id` or unusable `time` means the request is acknowledged (FR-203) but is not a sample. `userUnit*`, `defaultUnit*` and `profile*` keys are ignored. Every value is untrusted input — data only, never a command, a prompt, or interpolated text (the FR-159 trust rule; parameterised SQL when the second half persists anything).
- **FR-207**: Asynchronous handoff: the endpoint's only work is authentication, bounds and the syntactic parse of FR-206. The parsed sample is enqueued on a bounded in-process channel (`FuelUsageMonitor:QueueCapacity`, default 1000) consumed by a background service, with the `OK!` response written first. A full queue **drops** the sample rather than blocking or slowing the response — the drop is counted and logged once per interval without content — because the app retries and alerts on a slow or failed upload, so back-pressuring it loses more data than dropping does.
- **FR-208**: Reception visibility (this phase's only output): in-memory counters — samples accepted, rejected per reason, dropped, discarded request bodies (count and total bytes), last-seen UTC timestamp, last `session`, and the distinct PID keys seen — surfaced as a `fuelusage` row in `!health` (design §3.13) and as one structured event per accepted sample carrying counts and key names only. Senders stay keyed in memory and are never named in logs or diagnostics: no coordinate, PID value or `eml` ever reaches a log line. Nothing is written to the database in this phase — samples are received, counted and discarded — and a restart resets the counters.
- **FR-209**: Failure semantics: a request refused by authentication, bounds, parsing or maintenance is answered with its specified status and logged as one structured event (outcome, byte count, no content). Inbound garbage is external input, not bot degradation: it never counts toward the watchdog consecutive-failure alert (design §3.13), never marks a health failure, and never crashes the endpoint, the background consumer, or the gateway. While maintenance mode is active (FR-98) the endpoint answers `503` and accepts nothing, queuing nothing for replay.
- **FR-210**: Configuration (`FuelUsageMonitor:*`; absent/invalid → default): `Enabled` false · `ListenUri` `http://0.0.0.0:2526` · `ListenPath` `/fuel/upload` · `UploadToken` (secret, required when enabled; `FUELUSAGEMONITOR_UPLOAD_TOKEN` in compose, NFR-4) · `PathSecret` (optional, for plain-HTTP/VPN deployments) · `MaxUploadsPerMinute` 120 · `MaxQueryBytes` 8192 · `MaxBodyBytes` 8388608 (8 MB) · `QueueCapacity` 1000. The publish itself is loopback-only or proxy-terminated (design §5), and the keys are documented in design §4.
- **FR-211**: Scope boundaries: the receiver adds no gateway intents (FR-2), no commands, no LLM call, no gate or budget consumption, and touches no guild state — trip statistics, the `FuelUsageTrip` table, the commands and the channel post arrive with the second half. No uploaded body is parsed, decoded, stored or kept in any form (FR-212), and it never resolves, follows or echoes an uploaded URL; it is machine-to-machine ingestion of a member's own telemetry, not the user-facing web interface §6 rules out.
- **FR-212**: Uploaded bodies are accepted and discarded: a request may carry a body — Torque's finished-log share, a hand-rolled test upload — of up to `FuelUsageMonitor:MaxBodyBytes` (default 8 MB), which is read only far enough to finish the exchange: never parsed, never written to a temporary file or the database, never logged, with its content type and filename ignored so a `multipart/form-data` body is not interpreted as form data. A body never changes what the request means: without a sample in the query string (FR-206) it is merely acknowledged (FR-203) as not-a-sample, and a request that carries both a sample and a body is handled exactly as if the body were absent. Past the cap the request is refused `413`, nothing beyond the cap is read, and the refusal is counted like any other (FR-205/FR-209). Reading a body is bounded and streaming — no `IFormFile` binding, no multipart parsing, no buffering of the whole body.

### 2.30 Emoji reaction highscores — per-guild tracked emojis, announcements, postable leaderboard

Delimitation from the hall-of-fame roadmap task: that one digests the best *messages* on a schedule; this one keeps a per-emoji *highscore board* — messages ranked by peak reaction count per tracked emoji — celebrates a new highscore the moment it happens, and posts the board on demand or as a permanent post. Locked model decisions: live distinct-reactor counts with removals decrementing · all-time scoring only · reactions to any message count, including bot-authored ones — only bot reactors and the author's own reaction never count (FR-229) · per-reaction rows, not materialized counters · tracked emojis form groups: an alias emoji scores on its group's canonical emoji (FR-230) · message exclusion suppresses, never deletes · every display shows the **peak** score a message ever reached — live counts are internal only · one announcement post per topscore message — edited in place only on a new peak, never reposted or lowered by removals.

- **FR-215**: The gateway requests the `GuildMessageReactions` intent explicitly (added to the FR-2 intent list; unprivileged, no developer-portal toggle, C-3 unaffected), and `DiscordClient` attaches a dedicated reaction-intake listener (`ReactionAdded`/`ReactionRemoved`) on the shared client. A reaction event never runs commands and never touches permissions, cooldowns, or the command audit; an intake failure is logged and swallowed — never thrown into the gateway, never retried, never counted toward the watchdog (external input, the FR-209 rule).
- **FR-216**: Intake gates before any write: DMs are ignored; an uncached message gets one bounded REST fetch to learn channel/author (fetch failure drops the event with a log); the emoji must be in the guild's tracked set (FR-217); the message must not be excluded (FR-220); reactor eligibility follows the scoring rules of FR-218 (no bot reactors) and FR-229 (no self-reactions) — messages authored by bots score like any other. An untracked emoji (and not an alias of one, FR-230) means no write at all.
- **FR-217**: Tracked emojis are a per-guild set of unicode emoji or custom emoji (stored as the unicode string or the custom emoji's mention form `<:name:id>`), capped at `ReactionHighscores:MaxTrackedEmojisPerGuild` (default 20), managed by `!reactiontrack` (FR-223). A custom emoji may belong to *another* server — nitro users can react with it here — so only the mention format is validated, never guild membership. Each tracked emoji is the canonical key of a group (FR-230).
- **FR-218**: Scoring model: for a (guild, tracked emoji), a message's **score** is the count of *distinct reactors* with a reaction row currently present, excluding bot users and the message author's own reaction (FR-229). Messages authored by bots score like any other message. Persistence is one row per currently-present reaction (`ReactionScore`: guild, channel, message, author, emoji key, reactor), keyed (guild, message, emoji, reactor) with the raw reacted emoji key (an alias stays an alias, FR-230). On **every** tracked-emoji event the bot reads the message's current reactors (one bounded paged REST read per emoji of the group, bots excluded at the source) and reconciles the rows — so reactions that happened while the bot was offline or before the feature existed are counted, and the live score = `COUNT(DISTINCT ReactorId)` over the group's current rows (canonical + aliases), all-time. Removing one of a reactor's emojis in the group does not decrement the vote while another of the group remains. The **peak** is the maximum live score ever observed, persisted per (guild, emoji, message) in `ReactionHighscore` (FR-226), updated on adds only, never decreasing; every display — announcement, on-demand board, permanent board — shows peaks (FR-221/222/224). No message content is ever stored — ids, emoji key, reactor ids only; the jump link is computed at render time.
- **FR-219**: Scoring is all-time only: there is no time window and no configuration for one.
- **FR-220**: Excluded messages: a per-guild set of message ids, capped at `ReactionHighscores:MaxExcludedMessagesPerGuild` (default 100), managed by `!reactionhighscoreignore` (FR-223). An excluded message never scores, never triggers an announcement, and never appears on any board; its existing `ReactionScore` rows are **retained — suppressed at read, not deleted** — and count again when the id is un-excluded.
- **FR-221**: New-highscore announcement: on a `ReactionAdded` for a tracked emoji on a scoreable, non-excluded message whose resulting **peak** is strictly greater than the incumbent leader's peak for that emoji, the message takes the lead — **one post per topscore message**: if this (guild, emoji, message) has no announcement post yet, one is created in the guild's highscore channel (FR-223) carrying the tracked emoji, the peak, a jump link to the original message, and the original author as plain text — `nickname (username)`, else username — with `AllowedMentions.None`. The post's displayed number is the message's **peak** (persisted as `ReactionHighscore.PeakScore`, FR-226): whenever the peak rises, the existing post is **edited in place** with the new peak number (coalesced under the FR-224 throttle) instead of reposting. The displayed number never decreases: a `ReactionRemoved` never creates or edits a post. A peak tie keeps the incumbent; the first scoreable reaction in a guild with no leader yet sets the inaugural highscore and creates the post. No channel configured → no post and no error.
- **FR-222**: On-demand board: `!reactionhighscores [emoji] [top N]` (tier 0, guild-only, text-only) posts the ranked board into the invoking channel — per tracked emoji, or only the given one: rank, jump link, author as plain text, peak count (FR-218), ranked by peak descending, top `N` bounded by `ReactionHighscores:TopCount` (default 10). The emoji argument may be a tracked emoji or a grouped alias (FR-230) — an alias shows its canonical group's section. An emoji argument that is neither is an in-channel error; no tracked emojis or no qualifying messages → a friendly reply, not an error.
- **FR-223**: Admin configuration commands (tier admin, guild-only, slash-eligible per §2.17; the standard pipeline applies): `!reactiontrack <emoji>` tracks a new emoji and `!reactiontrack <emoji> <alias>` groups a second emoji under a tracked one (FR-230) — each emoji validated as a unicode emoji or a well-formed custom-emoji mention (any server's, FR-217); duplicates and over-cap adds are in-channel errors · `!reactionuntrack <emoji>` removes a tracked emoji (with its aliases) or a single alias · `!reactiontracklist` lists the groups and their aliases · `!reactiontrackclear` clears everything. `!reactionhighscoreignore <message-id|list|clear>` (cap FR-220). `!reactionhighscorechannel <#channel|off>` and `!reactionhighscoreboard <#channel|off>` — guild text channels the bot can send to; setting the board channel creates the post once, and switching to a different channel posts a fresh board in the new one; `off`/unset disables the respective behavior and leaves the existing post untouched. The channels and the tracked/excluded sets are runtime state, never configuration.
- **FR-224**: Permanent board post: while the board channel is set, the bot creates the post once and then keeps it current **event-driven**: every tracked-emoji `ReactionAdded`/`ReactionRemoved` event (FR-215/216) and every admin change marks the board dirty and schedules a re-render. The post shows the top `ReactionHighscores:BoardTopCount` (default 5) per tracked emoji ranked by peak, with the same fields as FR-222. **Throttle with deferral**: bot-maintained posts (this board post and the FR-221 announcement posts) are edited at most once per `ReactionHighscores:PostEditMinIntervalSeconds` (default 30) — an edit due inside the interval is deferred until `last edit + PostEditMinIntervalSeconds` (scheduled via the injected `TimeProvider`), and all changes accumulating meanwhile are combined into that single deferred edit; a re-render producing content identical to the current post is skipped. If the board post was deleted, it is re-created once; while the channel is off/unset the post is left untouched. Announcements (FR-221) are event-driven only — no scheduler.
- **FR-225**: Configuration (`ReactionHighscores:*`; absent/invalid → defaults): `MaxTrackedEmojisPerGuild` 20 · `MaxExcludedMessagesPerGuild` 100 · `TopCount` 10 · `BoardTopCount` 5 · `PostEditMinIntervalSeconds` 30. Compose `.env` mapping: `REACTIONHIGHSCORES_*` → `ReactionHighscores__*`.
- **FR-226**: Persistence: migration `AddReactionHighscores` adds `TrackedReactionEmoji` (key `(GuildId, EmojiKey)`), `ExcludedReactionMessage` (key `(GuildId, MessageId)`), `ReactionScore` (key `(GuildId, MessageId, EmojiKey, ReactorId)` + `ChannelId`, `AuthorId`), `ReactionHighscore` (key `(GuildId, EmojiKey, MessageId)` + `PeakScore`, nullable `AnnouncementPostId`), and nullable `GuildSetting` columns `ReactionHighscoreChannelId`, `ReactionHighscoreBoardChannelId`, `ReactionHighscoreBoardMessageId` (written only through the single `GuildSetting` upsert path, design §3.4); migration `AddTrackedReactionEmojiAliases` adds `TrackedReactionEmojiAlias` (key `(GuildId, AliasKey)` + `GroupKey`, FR-230). All state survives restarts; a restart mid-board simply re-renders on the next change.
- **FR-227**: Posting failure semantics: an announcement or board-post send/edit failure is logged (guild, channel, outcome — never message content) and swallowed; it never crashes the intake, never retries in a hot loop, never counts toward the watchdog (external input, the FR-215/FR-209 rule); the next board change re-attempts the post, and Discord rate-limit (429) responses back off via the client's own retry policy.
- **FR-228**: Per-guild uniqueness (mirrors FR-42 for quotes): every piece of reaction-highscore state — the tracked-emoji set, the excluded-message set, all score and peak rows, the announcement and board posts, and the announcement/board channel settings — is scoped to exactly one guild. Nothing is visible, scoreable, announcable, or removable from another guild.
- **FR-229**: The post author's own reaction never counts: a `ReactionAdded`/`ReactionRemoved` whose reactor is the reacted-to message's author is dropped at intake — no `ReactionScore` row is written or deleted, so the live score and the peak are unaffected, and no announcement is created or edited (FR-221).
- **FR-230**: Emoji grouping: `!reactiontrack <emoji> <alias>` adds `<alias>` to the group of the tracked `<emoji>`. A reaction with the alias belongs to the group of the canonical emoji: its `ReactionScore` row is stored under the raw reacted key, and the live score counts distinct reactors over the whole group (canonical + alias keys), so peak, announcement, and every board section merge aliases into one entry displayed under the canonical emoji. Aliases per group are capped at `ReactionHighscores:MaxTrackedEmojisPerGuild`. One reactor counts once per group per message — reacting with several emojis of the same group is still a single vote — and removing one of them does not decrement the vote while another of the group remains. An alias may be another server's custom emoji (FR-217). `!reactionuntrack <alias>` removes just the alias; `!reactionuntrack <emoji>` removes the group and all its aliases. The on-demand board's emoji filter accepts an alias and shows the canonical group (FR-222). When rendering, the group's display emoji is the canonical key when it renders in the posting guild, otherwise the first alias that does — a foreign custom emoji never degrades to a plaintext `:name:` when the group has one that is available in that server.

## 3. Non-Functional Requirements

- **NFR-1 Platform**: .NET 10 (`net10.0`), long-lived generic-host worker.
- **NFR-2 Configurability**: Bot name, log format, and command identifier configurable without code changes.
- **NFR-3 Secret handling**: Token and connection string never committed (`appsecrets.json` gitignored, loaded at startup for source runs).
- **NFR-4 Secret-free images**: Containers receive secrets via environment variables; `appsecrets.json` excluded from publish output.
- **NFR-5 Testability**: Core command infrastructure, naming, permissions, error paths, and startup validation covered by unit tests without a live database or Discord connection.
- **NFR-6 Build & CI**: `dotnet build/test HambotV2.sln` on the .NET 10 SDK; the Jenkins pipeline builds/tests every push and auto-deploys successful version-tag builds only (verified against startup lines, rollback on failure).
- **NFR-7 Warning-free build**: No nullable warnings; CI enforces warnings-as-errors.
- **NFR-8 Deployability**: Deployable as a Docker container from `HambotV2/Dockerfile` (repo-root context); with valid secrets it reaches gateway Ready.
- **NFR-9 Extensibility**: New commands need only an `ICommand` implementation and a registration entry.
- **NFR-10 Resource isolation**: Per-message transient services, disposed after each message.
- **NFR-11 Audit logging**: Command executions traceable from logs without debugging.
- **NFR-12 Rate limiting**: Per-user/command throttling with a user-friendly reply; windows configurable per tier globally and per guild at runtime.
- **NFR-13 Argument parsing**: Typed, validated arguments through a shared mechanism.
- **NFR-14 Quotes testability**: covered without a live database or Discord — lifecycle, numbering, isolation, boundaries, search, gating, DM declines (design §3.6).
- **NFR-15 Custom-response testability**: covered without live dependencies — validation, collisions, dispatch order and gating, attachment rejection, DM behavior (design §3.7).
- **NFR-16 Reminders testability**: covered without live dependencies (`FakeTimeProvider`, InMemory) — parsing, delivery scheduling, restart recovery, bounded failure (design §3.8).
- **NFR-17 Version testability**: version formatting (pure string logic) and `!version` covered by unit tests (design §3.9).
- **NFR-18 Presence testability**: presence/bio/avatar/banner covered against mocked gateway and fake downloader — config validation, commands, serialization, failure paths, not-persisted semantics (design §3.10).
- **NFR-19 Backup drill**: The restore procedure is scripted, documented, and proven once against a scratch database; validation and restore-test outcomes feed `!health` and the watchdog.
- **NFR-20 MCP testability**: Covered without live transport/database/Discord: auth, every tool over fakes, `run_command` capture/authority/cooldown/audit (design §3.11).
- **NFR-21 LLM testability**: Covered with a fake client, no network: prompts and trust-rule wrapping, validation boundaries (128/190), chat-context assembly and bounds, scheduling, failure paths, gate (budget/kill switch/accounting), persona and model resolution chains, the channel allowlist, runtime intervals, manual update outcomes (design §3.12).
- **NFR-22 Backup command testability**: Covered against a fake backup manager: trigger, list, two-step confirmation, maintenance gating, tier gate, failure replies (design §5.2).
- **NFR-23 Watchdog testability**: Covered with fakes: each condition's detection, alert cadence, delivery paths, `!health` fields, notification rate limit/collapse, `!notifychannel` persistence (design §3.13).
- **NFR-24 Recurring-reminder testability**: Covered like NFR-16: `every` parsing, redelivery without bursts, numbering stability, the separate cap, one-shot independence (design §3.14).
- **NFR-25 LLM guardrail testability**: Covered with a fake client: accounting, budget suspension and rollover, kill-switch states and replies (design §3.12).
- **NFR-26 Application-command testability**: Covered without live Discord: interaction→command-line mapping, shared pipeline semantics, ephemerality, the registration contract (design §3.15).
- **NFR-27 Scan automation**: The scan is defined as code and runs end-to-end non-interactively on a weekly schedule; agent tooling is installable non-interactively.
- **NFR-28 Scan verification**: Pipeline-only (no `BotTests`); verified by a live run producing and archiving the SBOMs/reports without touching the stack.
- **NFR-29 Quote-of-the-day testability**: Covered without live dependencies: template validation/rendering, schedule parsing, boundary math, publication behaviors, the command (design §3.17).
- **NFR-30 Bot-ban testability**: Covered without live dependencies: pipeline enforcement (silent drop on both surfaces), scoping, exemptions, audit outcome, lazy expiry, the three commands (design §3.16).
- **NFR-31 Suggestion testability**: The matcher is pure logic, unit-tested at its boundaries; the pipeline path is covered without live dependencies: typo → suggestion, garbage → plain reply, tier exclusion, DM scope, custom-response candidates, virtual invocation capture (design §3.18).
- **NFR-32 Shared-matcher testability**: The matcher is unit-tested once at its boundaries; each consumer is covered at its own path — suggestions per NFR-31, quote-search matching and ranking, member-search ranking (design §3.18).
- **NFR-33 Context-pipeline testability/extensibility**: Adding a trigger or collector needs only its interface plus one DI registration; covered with a fake LLM client and fake triggers/collectors (design §3.20).
- **NFR-34 LLM-participation testability**: Covered with a fake `ILlmClient`, `FakeTimeProvider`, InMemory, and an injectable random source — no network/Discord: trigger evaluation, activity tiers, probability-model boundaries, hard bounds, context assembly, output validation, gate interaction, per-guild serialization and knob overrides, the participation commands (design §3.21).
- **NFR-35 Link-repost testability**: Covered without live Discord, database, or network: detection and skip rules, rewrite rules, mapping layering, the Reddit video gate and its cache, bounds, repost shape, both commands, and that no link or message content is stored or logged (design §3.23).
- **NFR-36 Torque-ingestion testability**: Covered without live Discord, database or network — the endpoint driven in-process over its own HTTP factory seam: method parity, query-only parsing, the exact `OK!` ack and its ordering, authentication, the query/body bounds, body discard, sample parsing, queue saturation, maintenance refusal, counters, no-content logging, and that nothing is persisted (design §3.24).
- **NFR-37 Autofix verification**: Pipeline-only (no `BotTests`); verified by a live run — a scan with auto-fixable CRITICAL findings produces a branch + PR with a green build/test run, and a scan without them produces no PR.
- **NFR-38 Reaction-highscores testability**: Covered without live Discord, database, or network — mocked gateway seam, EF Core InMemory, `FakeTimeProvider`: intake gating, per-event reconcile, distinct-reactor counting and alias grouping, peak semantics, the announcement trigger boundaries, the admin commands, exclusion suppress/restore, board rendering ranked by peak, the permanent post lifecycle, config defaults, cross-guild isolation, and no-content logging (design §3.25).

## 4. Constraints

- **C-1**: A valid Discord bot token is required to run.
- **C-2**: A reachable PostgreSQL instance is required (startup and persistence; containers assume `host.docker.internal:5432` unless composed).
- **C-3**: The Message Content intent must be enabled in the developer portal.
- **C-4**: Command names must be lowercase.
- **C-5**: Releases are `v<major.minor.patch>` git tags; a build's version derives from the latest such tag plus the commit hash (FR-76).

## 5. Command Interface

The full command list with arguments and default tiers is in [`software-design.md`](software-design.md) §3.5–§3.25 and the README's command table. Cross-cutting rules:

- Argument errors produce in-channel errors. Guild-state commands decline in DMs ("only available in servers"); the reminder commands and the bot-owner global commands are DM-usable.
- An unknown token is checked against the guild's custom responses (same permission and cooldown checks) before the "unavailable" reply; custom responses never apply in DMs. When no match exists there either, a sufficiently close runnable candidate appends one "did you mean" suggestion line to the reply (FR-144–FR-148, text surface and MCP `run_command` only).
- When `SlashCommands:Enabled` is set, the eligible commands (FR-110) are additionally exposed as ephemeral slash commands with identical tiers and cooldowns (FR-111/FR-112); eligibility is declared per command (design §3.15).
- Link reposting (§2.28) is passive, not a command: `!linkfix` is guild-only, `!linkfixmap` is bot-owner global and DM-usable, and members who post links are never limited by the command cooldown — the feature's own bounds (FR-197) are the only limit.

## 6. Out of Scope

- Per-channel configuration (per-guild is in scope, FR-24–FR-26).
- Usage analytics.
- File/image attachments in custom responses (text only, FR-60).
- A slash surface for the remaining community-facing commands, or custom responses as application commands (FR-110).
- "Did you mean" suggestions on the slash surface (FR-144) — Discord's autocomplete already guides users to the registered commands.
- A web interface or admin panel (permissions are chat-managed; the MCP endpoint is an agent API, not an admin UI).
- A user-facing web surface for trip data: the Torque upload endpoint (§2.29) is machine-to-machine ingestion of a member's own telemetry, not a UI.
- Markdown-table help rendering (Discord does not render tables; bold group headers, FR-133).
- Streaming-type presence activities (FR-78).
- LLM memories and personality beyond the persona seed, and the adaptive reply-decision layer (Phase B2/C, [`roadmap.md`](roadmap.md)).
- LLM-generated avatars/banners (images are set manually via `!avatar`/`!banner`).
- Fully automatic dependency remediation: CRITICAL findings get an automated fix PR (FR-214), but a human still reviews and merges it — merging is never automatic.
- Bot-side notifications from the scan pipeline (it deliberately holds no bot credentials, FR-121).
- Per-guild origin→mirror mappings, and per-guild link-repost settings beyond the on/off toggle — the mapping is bot-owner global (FR-198).
- Resolving short links (`redd.it/<id>`, `t.co/…` — skipped instead, FR-194), automatic mirror failover, and fetching or validating anything beyond FR-200's bounded Reddit preview check.
- Rewriting links in the bot's own output, in custom responses, or on the slash surface — reposting is driven by member messages in opted-in guilds only (FR-193).
