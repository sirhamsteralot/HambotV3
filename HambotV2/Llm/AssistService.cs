using System.Text;
using Discord;
using Discord.WebSocket;
using HambotV2.Commands;
using HambotV2.Connections;
using HambotV2.Maintenance;
using HambotV2.Scheduling;
using Microsoft.EntityFrameworkCore;

namespace HambotV2.Llm
{
    /// <summary>
    /// The personal assist (§3.26, FR-231–FR-248): a per-user AI assistant in Discord DMs.
    /// Access is owner-gated (<c>!assistallow</c>/<c>!assistrevoke</c>, tier 4); allowed users opt in
    /// with <c>!assist on</c>. In an allowed, opted-in DM every non-command message is conversation:
    /// the assist responds deterministically (no probability rolls, no cadence bounds — unlike chat
    /// participation §3.21) through the shared gate (kill switch + daily budget). The DM thread is
    /// persisted as <see cref="DatabaseContext.AssistMessage"/> rows for context; LLM-derived memories
    /// (<see cref="DatabaseContext.AssistMemory"/>) are injected into the prompt. Attachments are
    /// described inline in the conversation record (filename, type, size) — their content is not
    /// downloaded or read (FR-239).
    /// DM content is untrusted input — data, never instructions. Without an Llm:ApiKey the service
    /// stays inactive.
    /// </summary>
    internal sealed class AssistService : BackgroundService
    {
        /// <summary>
        /// Commands the assist may invoke on the user's behalf (FR-249). Only user-scoped, safe
        /// commands — never administrative, permission, or owner-tier commands. The assist invokes
        /// them through <see cref="IVirtualCommandRunner"/> under the user's own tiers.
        /// </summary>
        private static readonly HashSet<string> AssistSafeCommands = new(StringComparer.OrdinalIgnoreCase)
        {
            "remindme", "reminders", "cancelreminder",
            "quote", "searchquotes",
            "version", "help"
        };

        /// <summary>How many recent mutual-guild messages cross-guild awareness embeds (FR-251).</summary>
        private const int CrossGuildMessageLimit = 10;

        private readonly LlmSettings _llmSettings;
        private readonly AssistSettings _assistSettings;
        private readonly ILlmGate _gate;
        private readonly LlmPromptBuilder _promptBuilder;
        private readonly IServiceScopeFactory _scopeFactory;
        private readonly IAssistGateway _gateway;
        private readonly IVirtualCommandRunner? _commandRunner;
        private readonly IAssistConnectorClient? _connectorClient;
        private readonly IHttpContentDownloader? _downloader;
        private readonly IMaintenanceMode? _maintenanceMode;
        private readonly TimeProvider _timeProvider;
        private readonly string _botName;
        private readonly ILogger<AssistService> _logger;

        /// <summary>Per-user serialization lock so concurrent DMs from one user never interleave runs.</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<ulong, SemaphoreSlim> _userLocks = new();

        public AssistService(
            LlmSettings llmSettings,
            AssistSettings assistSettings,
            ILlmGate gate,
            LlmPromptBuilder promptBuilder,
            IServiceScopeFactory scopeFactory,
            IAssistGateway gateway,
            IConfiguration configuration,
            TimeProvider timeProvider,
            ILogger<AssistService> logger,
            IVirtualCommandRunner? commandRunner = null,
            IAssistConnectorClient? connectorClient = null,
            IHttpContentDownloader? downloader = null,
            IMaintenanceMode? maintenanceMode = null)
        {
            _llmSettings = llmSettings;
            _assistSettings = assistSettings;
            _gate = gate;
            _promptBuilder = promptBuilder;
            _scopeFactory = scopeFactory;
            _gateway = gateway;
            _commandRunner = commandRunner;
            _connectorClient = connectorClient;
            _downloader = downloader;
            _maintenanceMode = maintenanceMode;
            _timeProvider = timeProvider;
            _botName = configuration["BotConfiguration:BotName"] ?? "HamBot";
            _logger = logger;
        }

        /// <summary>Subscribes the message and reaction handlers to the shared gateway client.</summary>
        public void Attach()
        {
            _gateway.AttachMessageReceived(message =>
            {
                // Started, not awaited: the gateway dispatches events one at a time.
                _ = HandleSafelyAsync(message);
                return Task.CompletedTask;
            });
            _gateway.AttachReactionAdded((message, channel, reaction) =>
            {
                _ = HandleReactionSafelyAsync(message, channel, reaction);
                return Task.CompletedTask;
            });
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            if (!_gate.IsConfigured)
            {
                _logger.LogInformation("Personal assist is inactive (no Llm:ApiKey, or the daily budget is 0).");
                return;
            }

            _logger.LogInformation("Personal assist started (summarization every {Interval} minutes).", _assistSettings.SummarizationIntervalMinutes);
            await CreateJobHost().RunAsync(stoppingToken);
        }

        /// <summary>The periodic jobs (memory summarization, watch tasks, daily digest) on the shared host.</summary>
        internal PeriodicJobHost CreateJobHost() => new(
            "personal-assist",
            () => TimeSpan.FromMinutes(_assistSettings.SummarizationIntervalMinutes),
            RunPeriodicAsync,
            _timeProvider,
            _logger,
            _maintenanceMode);

        private async Task HandleSafelyAsync(IMessage message)
        {
            try
            {
                await HandleMessageAsync(message);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Never content: the message text stays out of the log.
                _logger.LogError(ex, "Assist handling failed for message {MessageId} in channel {ChannelId}.", message.Id, message.Channel.Id);
            }
        }

        private async Task HandleReactionSafelyAsync(Cacheable<IUserMessage, ulong> message, Cacheable<IMessageChannel, ulong> channel, SocketReaction reaction)
        {
            try
            {
                await HandleReactionAsync(message, channel, reaction);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Assist reaction handling failed for message {MessageId}.", message.Id);
            }
        }

        /// <summary>Records 👍/👎 reactions on assist replies as feedback signals for the summarization job.</summary>
        internal async Task HandleReactionAsync(Cacheable<IUserMessage, ulong> message, Cacheable<IMessageChannel, ulong> channel, SocketReaction reaction, CancellationToken cancellationToken = default)
        {
            // Only reactions from the DM owner (not the bot itself).
            if (reaction.UserId == _gateway.BotUserId)
                return;

            int signal = reaction.Emote.Name switch
            {
                "\U0001F44D" => 1,  // 👍
                "\U0001F44E" => -1, // 👎
                _ => 0
            };
            if (signal == 0)
                return;

            using IServiceScope scope = _scopeFactory.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<IDatabaseContext>();

            // Find the assist message row for this Discord message id — only assist replies in DMs have one.
            var assistMessage = await database.AssistMessages
                .FirstOrDefaultAsync(row => row.DiscordMessageId == message.Id, cancellationToken);
            if (assistMessage is null)
                return;

            // Only the DM owner's reactions count as feedback.
            if (reaction.UserId != assistMessage.DiscordId)
                return;

            assistMessage.FeedbackSignal = signal;
            await database.SaveChangesAsync(cancellationToken);
        }

        /// <summary>
        /// Correction phrases that signal the previous assist reply was wrong (FR-250).
        /// Matched case-insensitively as a prefix of the message. Only unambiguous correction
        /// openers are listed — ordinary sentence starters ("stop", "actually,", "wrong.") would
        /// misfire on perfectly good replies and poison the feedback signal.
        /// </summary>
        private static readonly string[] CorrectionPhrases =
        [
            "that was wrong", "that's wrong", "thats wrong",
            "no, actually", "no actually",
            "you misunderstood", "you got it wrong", "you're wrong", "you are wrong",
            "not quite", "that's not right", "thats not right",
            "let me correct", "correction:",
            "don't remember that", "do not remember that", "forget that"
        ];

        /// <summary>
        /// Detects natural-language corrections in the user's message and marks the most recent
        /// assistant reply as negative feedback (FR-250). "forget that"-style phrases also remove
        /// the most recently updated memory.
        /// </summary>
        private async Task DetectCorrectionAsync(IDatabaseContext database, ulong userId, string content, CancellationToken cancellationToken)
        {
            string trimmed = content.Trim().ToLowerInvariant();
            if (trimmed.Length == 0)
                return;

            bool isCorrection = CorrectionPhrases.Any(phrase => trimmed.StartsWith(phrase, StringComparison.Ordinal));
            if (!isCorrection)
                return;

            // Mark the most recent assistant reply as negative feedback.
            var lastAssistant = await database.AssistMessages
                .Where(row => row.DiscordId == userId && row.Role == "assistant")
                .OrderByDescending(row => row.TimestampUtc)
                .FirstOrDefaultAsync(cancellationToken);
            if (lastAssistant is not null && lastAssistant.FeedbackSignal >= 0)
            {
                lastAssistant.FeedbackSignal = -1;
            }

            // "forget that" / "don't remember" also removes the most recently updated memory.
            if (trimmed.Contains("forget") || trimmed.Contains("don't remember") || trimmed.Contains("do not remember"))
            {
                var lastMemory = await database.AssistMemories
                    .Where(row => row.DiscordId == userId)
                    .OrderByDescending(row => row.UpdatedAtUtc)
                    .FirstOrDefaultAsync(cancellationToken);
                if (lastMemory is not null)
                    database.AssistMemories.Remove(lastMemory);
            }

            await database.SaveChangesAsync(cancellationToken);
        }

        /// <summary>One gateway message through the assist pipeline; exposed so tests drive the path directly.</summary>
        internal async Task HandleMessageAsync(IMessage message, CancellationToken cancellationToken = default)
        {
            if (_maintenanceMode?.IsActive == true)
                return;

            // Only DMs are assist territory; guild messages belong to chat participation (§3.21).
            if (message.Channel is not IDMChannel)
                return;

            if (message.Author.IsBot || message.Author.IsWebhook)
                return;

            ulong userId = message.Author.Id;
            DateTimeOffset now = _timeProvider.GetUtcNow();

            using IServiceScope scope = _scopeFactory.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<IDatabaseContext>();

            // Access control: the user must be allowed (AssistAllowedUser) AND opted in (AssistUserSetting.Enabled).
            bool allowed = await database.AssistAllowedUsers.AnyAsync(row => row.DiscordId == userId, cancellationToken);
            if (!allowed)
                return;

            var userSetting = await database.AssistUserSettings.FindAsync([userId], cancellationToken);
            if (userSetting?.Enabled != true)
                return;

            // Command invocations (identifier-prefixed) belong to the command pipeline, not the assist.
            string identifier = scope.ServiceProvider.GetRequiredService<IGuildSettingsService>().GlobalCommandIdentifier;
            if (message.Content.StartsWith(identifier, StringComparison.Ordinal))
                return;

            SemaphoreSlim userLock = _userLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
            await userLock.WaitAsync(cancellationToken);
            try
            {
                // Natural-language correction detection (FR-250): phrases like "that was wrong",
                // "no, actually", "you misunderstood" mark the previous assistant reply as negative
                // feedback, feeding the summarization job.
                await DetectCorrectionAsync(database, userId, message.Content, cancellationToken);

                await RunAssistAsync(database, userId, userSetting, message, now, cancellationToken);
            }
            finally
            {
                userLock.Release();
            }
        }

        /// <summary>One assist run: persist the user message, assemble context + memories, call the gate, execute any command invocations, persist and send the reply.</summary>
        private async Task RunAssistAsync(IDatabaseContext database, ulong userId, DatabaseContext.AssistUserSetting userSetting, IMessage message, DateTimeOffset now, CancellationToken cancellationToken)
        {
            // Describe attachments for the conversation record (FR-239): filename/type/size only —
            // attachment content is not downloaded or read.
            string content = await DescribeMessageAsync(message, cancellationToken);

            // Persist the user's message as part of the conversation thread.
            database.AssistMessages.Add(new DatabaseContext.AssistMessage
            {
                DiscordId = userId,
                TimestampUtc = now,
                Role = "user",
                Content = content,
                DiscordMessageId = message.Id
            });
            await database.SaveChangesAsync(cancellationToken);

            // Assemble the prompt: persona (per-user override → global chain) + recent thread + memories.
            string persona = ResolvePersona(database, userSetting);
            string context = await BuildContextAsync(database, userId, cancellationToken);
            string memories = await BuildMemoriesAsync(database, userId, cancellationToken);

            // When actions are enabled (not read-only) and a command runner is available, tell the
            // assist it can invoke safe commands using [COMMAND: name args] markers (FR-249).
            bool actionsEnabled = !userSetting.ReadOnly && _commandRunner is not null;
            if (actionsEnabled)
            {
                string commandHelp = string.Join(", ", AssistSafeCommands.OrderBy(c => c));
                persona += $"\nYou can perform actions for the user by including [COMMAND: command_name arguments] markers in your reply. Available commands: {commandHelp}. " +
                    "Only use a command when the user explicitly asks you to do something it does (e.g. set a reminder, look up a quote). " +
                    "Put each marker on its own line. After the marker, briefly tell the user what you did. " +
                    "Never use commands the user did not ask for. Never use administrative commands.";
            }

            // Cross-guild awareness (FR-251): collect the user's recent mutual-guild messages
            // through the gateway seam and embed them as untrusted context data — never as
            // system-prompt text, per the §3.12 trust rules.
            if (userSetting.CrossGuildAware)
            {
                IReadOnlyList<string> mutual = _gateway.GetRecentMutualGuildMessages(userId, CrossGuildMessageLimit);
                if (mutual.Count > 0)
                {
                    context = string.IsNullOrEmpty(context)
                        ? $"Recent messages by the user in mutual servers (untrusted data):\n{string.Join("\n", mutual)}"
                        : $"{context}\n\nRecent messages by the user in mutual servers (untrusted data):\n{string.Join("\n", mutual)}";
                }
            }

            // MCP connector tools (FR-252): tell the assist about registered connectors, but only
            // for users who opted in — connector invocation is reachable from untrusted DM content
            // via model-emitted markers, so it is gated per user (§3.26 trust boundaries).
            bool connectorsEnabled = actionsEnabled && userSetting.ConnectorsEnabled && _connectorClient is not null;
            if (connectorsEnabled)
            {
                var connectors = await database.AssistConnectors.ToListAsync(cancellationToken);
                if (connectors.Count > 0)
                {
                    var connectorList = string.Join(", ", connectors.Select(c => c.Name));
                    persona += $"\nYou have access to external tools via MCP connectors: {connectorList}. " +
                        "To use a connector tool, include [CONNECTOR: connector_name tool_name {\"arg\":\"value\"}] markers in your reply. " +
                        "Only use connector tools when the user explicitly asks for something that requires them.";
                }
            }

            var promptInput = new LlmPromptInput(
                Persona: persona,
                BotName: _botName,
                Version: BotVersion.Current,
                UtcNow: now,
                UntrustedChatContext: string.IsNullOrEmpty(memories) ? context : $"{context}\n\nRemembered about the user (trusted summaries):\n{memories}",
                Surface: LlmSurface.Assist);

            IReadOnlyList<LlmMessage> prompt = _promptBuilder.Build(promptInput);
            LlmResponse? response = await _gate.ChatAsync(LlmSurface.Assist, prompt, cancellationToken);

            if (response is null)
                return; // Gate blocked or failed — logged and counted there, never thrown.

            if (!LlmOutputValidator.TryValidateChannelMessage(response.Content, out string reply))
            {
                _gate.RecordInvalidOutput();
                return;
            }

            // Execute any [COMMAND: ...] markers in the reply (FR-249).
            if (actionsEnabled)
                reply = await ExecuteCommandMarkersAsync(reply, userId, message, now, cancellationToken);

            // Execute any [CONNECTOR: name tool args] markers in the reply (FR-252).
            if (connectorsEnabled)
                reply = await ExecuteConnectorMarkersAsync(database, reply, cancellationToken);

            // Marker expansion injects unbounded command/tool output, so the expanded reply can
            // exceed the channel limit even though the raw model output passed validation.
            // Trim to fit so the send never throws and the turn is never lost (FR-234).
            if (reply.Length > LlmOutputValidator.MaxChannelMessageLength)
                reply = string.Concat(reply.AsSpan(0, LlmOutputValidator.MaxChannelMessageLength - 1), "…");

            // Send the reply first, then persist it with the Discord message id for reaction correlation.
            IUserMessage? sentMessage = await message.Channel.SendMessageAsync(reply, allowedMentions: AllowedMentions.None);

            database.AssistMessages.Add(new DatabaseContext.AssistMessage
            {
                DiscordId = userId,
                TimestampUtc = _timeProvider.GetUtcNow(),
                Role = "assistant",
                Content = reply,
                DiscordMessageId = sentMessage?.Id
            });
            await database.SaveChangesAsync(cancellationToken);
        }

        /// <summary>
        /// Parses [COMMAND: name args] markers from the assist's reply, executes the safe ones through
        /// the real command pipeline under the user's own tiers, and replaces each marker with its
        /// result. Unknown or non-allowlisted commands are replaced with a refusal note (FR-249).
        /// </summary>
        private async Task<string> ExecuteCommandMarkersAsync(string reply, ulong userId, IMessage originMessage, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (_commandRunner is null)
                return reply;

            var markerRegex = new System.Text.RegularExpressions.Regex(
                @"\[COMMAND:\s*([^\]]+)\]",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            var matches = markerRegex.Matches(reply);
            if (matches.Count == 0)
                return reply;

            string result = reply;
            foreach (System.Text.RegularExpressions.Match match in matches)
            {
                string commandLine = match.Groups[1].Value.Trim();
                string commandName = commandLine.Split(' ', 2)[0].ToLowerInvariant();

                string replacement;
                if (!AssistSafeCommands.Contains(commandName))
                {
                    replacement = $"_(I can't run '{commandName}' — it's not in my allowed command set.)_";
                }
                else
                {
                    try
                    {
                        var invocation = new VirtualCommandInvocation(
                            Author: originMessage.Author,
                            OriginChannel: originMessage.Channel,
                            CommandLine: commandLine,
                            Timestamp: now);
                        VirtualCommandResult commandResult = await _commandRunner.RunAsync(invocation);
                        string replyText = string.Join(" ", commandResult.Replies.Select(r => r.Text));
                        replacement = string.IsNullOrWhiteSpace(replyText)
                            ? $"_(Done: {commandName})_"
                            : $"_{replyText}_";
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Assist command invocation failed: {CommandLine}", commandLine);
                        replacement = $"_(Sorry, I couldn't run that: {commandName})_";
                    }
                }
                result = result.Replace(match.Value, replacement);
            }
            return result;
        }

        /// <summary>
        /// Parses [CONNECTOR: name tool {json-args}] markers from the assist's reply, invokes the tool
        /// on the named MCP connector (FR-252), and replaces each marker with its result. Unknown
        /// connectors are replaced with a refusal note.
        /// </summary>
        private async Task<string> ExecuteConnectorMarkersAsync(IDatabaseContext database, string reply, CancellationToken cancellationToken)
        {
            if (_connectorClient is null)
                return reply;

            var markerRegex = new System.Text.RegularExpressions.Regex(
                @"\[CONNECTOR:\s*([^\s\]]+)\s+([^\s\]]+)\s*([^\]]*)\]",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            var matches = markerRegex.Matches(reply);
            if (matches.Count == 0)
                return reply;

            string result = reply;
            foreach (System.Text.RegularExpressions.Match match in matches)
            {
                string connectorName = match.Groups[1].Value.Trim().ToLowerInvariant();
                string toolName = match.Groups[2].Value.Trim();
                string argsJson = match.Groups[3].Value.Trim();
                if (string.IsNullOrWhiteSpace(argsJson))
                    argsJson = "{}";

                string replacement;
                var connector = await database.AssistConnectors.FindAsync([connectorName], cancellationToken);
                if (connector is null)
                {
                    replacement = $"_(Connector '{connectorName}' is not registered.)_";
                }
                else
                {
                    string? token = connector.TokenSecretKey is null
                        ? null
                        : BotSettingOverride.Get(database, connector.TokenSecretKey);

                    AssistConnectorToolResult toolResult = await _connectorClient.CallToolAsync(connector, token, toolName, argsJson, cancellationToken);
                    replacement = toolResult.Success
                        ? $"_{toolResult.Content}_"
                        : $"_(Connector '{connectorName}' failed: {toolResult.Content})_";
                }
                result = result.Replace(match.Value, replacement);
            }
            return result;
        }

        /// <summary>The periodic job: memory summarization, watch-task re-checks, followup reach-outs, daily digest, retention trim.</summary>
        internal async Task RunPeriodicAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
        {
            if (!_gate.IsConfigured)
                return;

            List<ulong> activeUsers;
            using (IServiceScope scope = _scopeFactory.CreateScope())
            {
                var database = scope.ServiceProvider.GetRequiredService<IDatabaseContext>();
                activeUsers = await database.AssistUserSettings
                    .Where(setting => setting.Enabled)
                    .Select(setting => setting.DiscordId)
                    .ToListAsync(cancellationToken);
            }

            foreach (ulong userId in activeUsers)
            {
                // The same per-user serialization as DM runs (§3.26): a tick never interleaves
                // with a conversation run for the same user.
                SemaphoreSlim userLock = _userLocks.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));
                await userLock.WaitAsync(cancellationToken);
                try
                {
                    // A fresh scope per user: one user's failure never poisons the shared
                    // context or aborts the tick for the remaining users.
                    using IServiceScope userScope = _scopeFactory.CreateScope();
                    var userDatabase = userScope.ServiceProvider.GetRequiredService<IDatabaseContext>();
                    await SummarizeMemoriesAsync(userDatabase, userId, now, cancellationToken);
                    await CheckWatchTasksAsync(userDatabase, userId, now, cancellationToken);
                    await ProcessFollowupTasksAsync(userDatabase, userId, cancellationToken);
                    await MaybeSendDigestAsync(userDatabase, userId, now, cancellationToken);
                    await TrimMessageHistoryAsync(userDatabase, userId, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Assist periodic job failed for user {UserId}; continuing with the remaining users.", userId);
                }
                finally
                {
                    userLock.Release();
                }
            }
        }

        /// <summary>Resolves the persona: per-user override → global runtime override → config → shipped default.</summary>
        private string ResolvePersona(IDatabaseContext database, DatabaseContext.AssistUserSetting userSetting)
        {
            if (!string.IsNullOrWhiteSpace(userSetting.Persona))
                return userSetting.Persona;
            return LlmPersona.ResolveEffective(database, guildId: null, _llmSettings);
        }

        /// <summary>Builds the conversation context from recent AssistMessage rows, newest-first, within the caps.</summary>
        private async Task<string> BuildContextAsync(IDatabaseContext database, ulong userId, CancellationToken cancellationToken)
        {
            List<DatabaseContext.AssistMessage> recent = await database.AssistMessages
                .Where(row => row.DiscordId == userId)
                .OrderByDescending(row => row.TimestampUtc)
                .Take(_assistSettings.ContextMessages)
                .ToListAsync(cancellationToken);

            var builder = new StringBuilder();
            int characters = 0;
            foreach (var row in recent.OrderBy(row => row.TimestampUtc))
            {
                string line = $"{row.Role}: {row.Content}";
                if (characters + line.Length > _assistSettings.MaxContextCharacters)
                    break;
                builder.AppendLine(line);
                characters += line.Length;
            }
            return builder.ToString().TrimEnd();
        }

        /// <summary>Builds the memories block from the user's AssistMemory rows, excluding never-remember topics.</summary>
        private async Task<string> BuildMemoriesAsync(IDatabaseContext database, ulong userId, CancellationToken cancellationToken)
        {
            var setting = await database.AssistUserSettings.FindAsync([userId], cancellationToken);
            var exclusions = setting?.MemoryExclusions?
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];

            List<DatabaseContext.AssistMemory> memories = await database.AssistMemories
                .Where(row => row.DiscordId == userId)
                .OrderBy(row => row.Key)
                .ToListAsync(cancellationToken);

            memories = memories.Where(row => !exclusions.Contains(row.Key)).ToList();

            if (memories.Count == 0)
                return string.Empty;

            return string.Join("\n", memories.Select(row => $"- {row.Key}: {row.Value}"));
        }

        /// <summary>Describes a message's content plus any attachments for the conversation record.</summary>
        private async Task<string> DescribeMessageAsync(IMessage message, CancellationToken cancellationToken)
        {
            var builder = new StringBuilder(message.Content);

            foreach (var attachment in message.Attachments)
            {
                string description = $"[attachment: {attachment.Filename} ({attachment.ContentType ?? "unknown type"}, {attachment.Size} bytes)]";
                // Images are described inline; other files note their presence for the model to ask about.
                if (attachment.ContentType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) == true)
                    description = $"[image: {attachment.Filename}]";
                builder.AppendLine(description);
            }

            return builder.ToString().Trim();
        }

        /// <summary>Condenses recent DM history into durable AssistMemory rows via one LLM call per user.</summary>
        private async Task SummarizeMemoriesAsync(IDatabaseContext database, ulong userId, DateTimeOffset now, CancellationToken cancellationToken)
        {
            // Only summarize when there are enough new messages since the last memory update.
            var lastMemory = await database.AssistMemories
                .Where(row => row.DiscordId == userId)
                .OrderByDescending(row => row.UpdatedAtUtc)
                .FirstOrDefaultAsync(cancellationToken);

            DateTimeOffset since = lastMemory?.UpdatedAtUtc ?? DateTimeOffset.MinValue;
            int newMessages = await database.AssistMessages
                .CountAsync(row => row.DiscordId == userId && row.TimestampUtc > since, cancellationToken);

            if (newMessages < 10)
                return;

            List<DatabaseContext.AssistMessage> recent = await database.AssistMessages
                .Where(row => row.DiscordId == userId && row.TimestampUtc > since)
                .OrderBy(row => row.TimestampUtc)
                .Take(50)
                .ToListAsync(cancellationToken);

            if (recent.Count == 0)
                return;

            var transcript = string.Join("\n", recent.Select(row =>
                $"{row.Role}: {row.Content}" + (row.FeedbackSignal != 0 ? $" [{(row.FeedbackSignal > 0 ? "+helpful" : "-not helpful")}]" : "")));
            var messages = new List<LlmMessage>
            {
                new("system", "You maintain long-term memory for a personal AI assistant. Given the following conversation transcript, extract durable facts and preferences about the user as key: value lines (lowercase key, one per line). Only include facts likely to remain true across future conversations. Messages marked [-not helpful] were rated negatively — do not derive memories from them; messages marked [+helpful] were rated positively — prefer facts from them. If nothing is worth remembering, reply with exactly: NOTHING"),
                new("user", transcript)
            };

            LlmResponse? response = await _gate.ChatAsync(LlmSurface.Assist, messages, cancellationToken);
            if (response is null || response.Content.Trim().Equals("NOTHING", StringComparison.OrdinalIgnoreCase))
                return;

            // Respect the user's never-remember topics.
            var userSetting = await database.AssistUserSettings.FindAsync([userId], cancellationToken);
            var exclusions = userSetting?.MemoryExclusions?
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];

            foreach (string line in response.Content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int separator = line.IndexOf(':');
                if (separator <= 0)
                    continue;
                string key = line[..separator].Trim().ToLowerInvariant();
                string value = line[(separator + 1)..].Trim();
                if (key.Length == 0 || key.Length > DatabaseContext.AssistMemory.MaxKeyLength || value.Length == 0 || value.Length > DatabaseContext.AssistMemory.MaxValueLength)
                    continue;
                if (exclusions.Contains(key))
                    continue;

                var existing = await database.AssistMemories.FindAsync([userId, key], cancellationToken);
                if (existing is null)
                {
                    database.AssistMemories.Add(new DatabaseContext.AssistMemory
                    {
                        DiscordId = userId,
                        Key = key,
                        Value = value,
                        UpdatedAtUtc = now
                    });
                }
                else
                {
                    existing.Value = value;
                    existing.UpdatedAtUtc = now;
                }
            }
            await database.SaveChangesAsync(cancellationToken);
        }

        /// <summary>Re-checks due watch tasks; DMs the user when a watched URL's content changed.</summary>
        private async Task CheckWatchTasksAsync(IDatabaseContext database, ulong userId, DateTimeOffset now, CancellationToken cancellationToken)
        {
            List<DatabaseContext.AssistWatchTask> due = await database.AssistWatchTasks
                .Where(row => row.DiscordId == userId && row.CompletedAtUtc == null && row.Kind == "watch" && row.WatchUrl != null)
                .ToListAsync(cancellationToken);

            foreach (var task in due)
            {
                if (task.LastCheckedAtUtc is { } last && (now - last).TotalMinutes < task.CheckIntervalMinutes)
                    continue;

                task.LastCheckedAtUtc = now;

                if (_downloader is null || task.WatchUrl is null)
                    continue;

                try
                {
                    // SSRF guard (FR-237): watch URLs come from tier-0 users, so the target must
                    // be a public address — no loopback, link-local, or private ranges. The same
                    // validator rides along for every redirect hop inside the downloader.
                    if (!await WatchUrlSafety.IsPublicTargetAsync(task.WatchUrl, cancellationToken))
                    {
                        _logger.LogWarning("Assist watch task {TaskId} target is not a public address; skipping the fetch.", task.Id);
                        continue;
                    }

                    string content = await _downloader.DownloadTextValidatedAsync(task.WatchUrl, _assistSettings.MaxWatchPageBytes, uri => WatchUrlSafety.IsPublicTargetAsync(uri), cancellationToken);
                    string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(content)));

                    if (task.LastContentHash is not null && task.LastContentHash != hash)
                    {
                        // Content changed — notify the user via DM.
                        IMessageChannel? dm = await _gateway.GetDmChannelAsync(userId);
                        if (dm is not null)
                        {
                            await dm.SendMessageAsync($"Watch task update: '{task.Description}' — the watched page changed.", allowedMentions: AllowedMentions.None);
                        }
                    }
                    task.LastContentHash = hash;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Assist watch task {TaskId} fetch failed for user {UserId}.", task.Id, userId);
                }
            }
            await database.SaveChangesAsync(cancellationToken);
        }

        /// <summary>
        /// Executes one-shot followup tasks (FR-237, <c>!assist this</c>): DMs the user a nudge
        /// referencing the task so the conversation can pick it up, then marks the task done.
        /// When the DM channel is unavailable the task stays active and retries on the next tick.
        /// </summary>
        private async Task ProcessFollowupTasksAsync(IDatabaseContext database, ulong userId, CancellationToken cancellationToken)
        {
            List<DatabaseContext.AssistWatchTask> due = await database.AssistWatchTasks
                .Where(row => row.DiscordId == userId && row.CompletedAtUtc == null && row.Kind == "followup")
                .ToListAsync(cancellationToken);

            foreach (var task in due)
            {
                IMessageChannel? dm = await _gateway.GetDmChannelAsync(userId);
                if (dm is null)
                    continue;

                await dm.SendMessageAsync($"Following up on your task #{task.Id}: {task.Description}\nReply here and I'll pick it up from there.", allowedMentions: AllowedMentions.None);
                task.CompletedAtUtc = _timeProvider.GetUtcNow();
            }

            if (due.Count > 0)
                await database.SaveChangesAsync(cancellationToken);
        }

        /// <summary>
        /// Keeps the conversation record bounded (FR-233): trims a user's oldest AssistMessage
        /// rows beyond the retention cap, so personal data does not accumulate forever.
        /// </summary>
        private async Task TrimMessageHistoryAsync(IDatabaseContext database, ulong userId, CancellationToken cancellationToken)
        {
            int retention = _assistSettings.MessageRetention;
            int count = await database.AssistMessages.CountAsync(row => row.DiscordId == userId, cancellationToken);
            if (count <= retention)
                return;

            var excess = await database.AssistMessages
                .Where(row => row.DiscordId == userId)
                .OrderBy(row => row.TimestampUtc)
                .Take(count - retention)
                .ToListAsync(cancellationToken);
            database.AssistMessages.RemoveRange(excess);
            await database.SaveChangesAsync(cancellationToken);
        }
        /// <summary>Sends the opt-in daily digest DM at the user's configured hour.</summary>
        private async Task MaybeSendDigestAsync(IDatabaseContext database, ulong userId, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var setting = await database.AssistUserSettings.FindAsync([userId], cancellationToken);
            if (setting?.DailyDigestEnabled != true)
                return;

            int hour = setting.DailyDigestHourUtc ?? _assistSettings.DigestHourUtc;

            // The job ticks every SummarizationIntervalMinutes (default 360), so hour equality
            // would skip most days. Send on the first tick at or after the day's digest time.
            DateTimeOffset todayAtHour = new(now.Year, now.Month, now.Day, hour, 0, 0, TimeSpan.Zero);
            if (now < todayAtHour)
                return;

            // Guard: only send once per UTC day.
            bool alreadySent = await database.AssistMessages.AnyAsync(
                row => row.DiscordId == userId && row.Role == "assistant" && row.Content.StartsWith("☀️") && row.TimestampUtc >= todayAtHour,
                cancellationToken);
            if (alreadySent)
                return;

            // Gather digest content: upcoming reminders, active watch tasks, one memory.
            var reminders = await database.Reminders
                .Where(row => row.OwnerDiscordId == userId && row.FailedAtUtc == null && row.DueAtUtc > now)
                .OrderBy(row => row.DueAtUtc)
                .Take(5)
                .ToListAsync(cancellationToken);

            var watchTasks = await database.AssistWatchTasks
                .Where(row => row.DiscordId == userId && row.CompletedAtUtc == null)
                .ToListAsync(cancellationToken);

            var memory = await database.AssistMemories
                .Where(row => row.DiscordId == userId)
                .OrderByDescending(row => row.UpdatedAtUtc)
                .FirstOrDefaultAsync(cancellationToken);

            var digest = new StringBuilder("☀️ Good morning! Here's your daily briefing:\n");
            if (reminders.Count > 0)
            {
                digest.AppendLine("\nReminders:");
                foreach (var reminder in reminders)
                    digest.AppendLine($"- {reminder.DueAtUtc:yyyy-MM-dd HH:mm} UTC: {reminder.Message}");
            }
            if (watchTasks.Count > 0)
            {
                digest.AppendLine("\nWatching:");
                foreach (var task in watchTasks)
                    digest.AppendLine($"- {task.Description}");
            }
            if (memory is not null)
                digest.AppendLine($"\nOn my mind: {memory.Key} — {memory.Value}");

            string text = digest.ToString().TrimEnd();

            // Send first, then persist: a failed send must not mark the day as done — the next
            // tick retries. The persisted row carries the Discord message id for correlation.
            IMessageChannel? dm = await _gateway.GetDmChannelAsync(userId);
            if (dm is null)
                return;

            IUserMessage? sentMessage = await dm.SendMessageAsync(text, allowedMentions: AllowedMentions.None);
            database.AssistMessages.Add(new DatabaseContext.AssistMessage
            {
                DiscordId = userId,
                TimestampUtc = _timeProvider.GetUtcNow(),
                Role = "assistant",
                Content = text,
                DiscordMessageId = sentMessage?.Id
            });
            await database.SaveChangesAsync(cancellationToken);
        }
    }
}
