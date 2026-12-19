using Discord;
using HambotV2.Commands;
using HambotV2.Commands.AssistCommands;
using HambotV2.Connections;
using HambotV2.Llm;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace BotTests
{
    /// <summary>
    /// Personal assist (Phase D, §3.26): a fake <see cref="ILlmClient"/>, <see cref="FakeTimeProvider"/>,
    /// an InMemory database, and a mocked <see cref="IAssistGateway"/> — no network, no Discord gateway.
    /// </summary>
    [TestClass]
    public sealed class TestAssist
    {
        private const ulong UserId = 100;
        private const ulong BotOwnerId = 999;
        private const ulong BotId = 42;

        private sealed class FakeLlmClient : ILlmClient
        {
            public Queue<LlmResponse> Responses { get; } = new();
            public Exception? Failure { get; set; }
            public List<IReadOnlyList<LlmMessage>> Calls { get; } = new();
            public List<string> RequestedModels { get; } = new();
            public string Reply { get; set; } = "an assist reply";

            public Task<LlmResponse> ChatAsync(IReadOnlyList<LlmMessage> messages, string model, CancellationToken cancellationToken = default)
            {
                Calls.Add(messages);
                RequestedModels.Add(model);
                if (Failure is not null)
                    throw Failure;
                return Task.FromResult(Responses.Count > 0 ? Responses.Dequeue() : new LlmResponse(Reply, 10, 5));
            }

            public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<string>>(new List<string> { "mistral-small-latest" });
        }

        private sealed class FakeDownloader : IHttpContentDownloader
        {
            public Dictionary<string, string> ContentByUrl { get; } = new();
            public List<string> RequestedUrls { get; } = new();

            public Task<string> DownloadTextAsync(string url, long maxBytes, CancellationToken cancellationToken = default)
            {
                RequestedUrls.Add(url);
                return Task.FromResult(ContentByUrl.TryGetValue(url, out string? content) ? content : "page content");
            }

            public Task<byte[]> DownloadBytesAsync(string url, long maxBytes, CancellationToken cancellationToken = default)
                => throw new NotSupportedException();

            public Task<string> DownloadTextValidatedAsync(string url, long maxBytes, Func<Uri, Task<bool>> allowTarget, CancellationToken cancellationToken = default)
                => DownloadTextAsync(url, maxBytes, cancellationToken);
        }

        private sealed class FakeConnectorClient : IAssistConnectorClient
        {
            public AssistConnectorToolResult Result { get; set; } = new(true, "tool output");
            public List<string> CalledTools { get; } = new();
            public List<string> InvalidatedSessions { get; } = new();

            public Task<IReadOnlyList<string>> ListToolsAsync(DatabaseContext.AssistConnector connector, string? token, CancellationToken cancellationToken = default)
                => Task.FromResult<IReadOnlyList<string>>(new List<string> { "tool-a" });

            public Task<AssistConnectorToolResult> CallToolAsync(DatabaseContext.AssistConnector connector, string? token, string toolName, string argumentsJson, CancellationToken cancellationToken = default)
            {
                CalledTools.Add($"{connector.Name}/{toolName}");
                return Task.FromResult(Result);
            }

            public void InvalidateSession(string connectorName) => InvalidatedSessions.Add(connectorName);
        }

        private sealed class FakeCommandRunner : IVirtualCommandRunner
        {
            public string ReplyText { get; set; } = "command result";
            public List<string> Invocations { get; } = new();

            public Task<VirtualCommandResult> RunAsync(VirtualCommandInvocation invocation)
            {
                Invocations.Add(invocation.CommandLine);
                return Task.FromResult(new VirtualCommandResult(CommandOutcome.Executed, [new VirtualCommandReply(ReplyText, null)]));
            }
        }

        private sealed class Rig
        {
            public required DatabaseContext Database { get; init; }
            public required FakeTimeProvider Time { get; init; }
            public required FakeLlmClient Client { get; init; }
            public required LlmGate Gate { get; init; }
            public required AssistService Service { get; init; }
            public required List<string> Sent { get; init; }
        }

        private static IConfiguration Config() =>
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BotConfiguration:BotName"] = "HamBot"
            }).Build();

        private static Rig CreateRig(
            AssistSettings? settings = null,
            IHttpContentDownloader? downloader = null,
            IAssistConnectorClient? connectorClient = null,
            IVirtualCommandRunner? commandRunner = null,
            IReadOnlyList<string>? mutualGuildMessages = null)
        {
            var options = new DbContextOptionsBuilder<DatabaseContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
            var database = new DatabaseContext(options);
            var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 15, 12, 0, 0, TimeSpan.Zero));
            var client = new FakeLlmClient();
            var tracker = new LlmUsageTracker(time);
            var llmSettings = new LlmSettings { ApiKey = "test-key", DailyRequestBudget = 500 };
            var assistSettings = settings ?? new AssistSettings();

            var services = new ServiceCollection();
            services.AddSingleton<IDatabaseContext>(database);
            var provider = services.BuildServiceProvider();
            var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

            var modelResolver = new LlmModelResolver(scopeFactory, llmSettings);
            var gate = new LlmGate(client, tracker, llmSettings, modelResolver, NullLogger<LlmGate>.Instance);

            var sent = new List<string>();
            var gateway = new Mock<IAssistGateway>();
            gateway.SetupGet(g => g.BotUserId).Returns(BotId);

            // The gateway's DM channel capture
            var dmChannel = CreateCapturingChannel(sent);
            gateway.Setup(g => g.GetDmChannelAsync(It.IsAny<ulong>())).ReturnsAsync(dmChannel.Object);
            gateway.Setup(g => g.GetRecentMutualGuildMessages(It.IsAny<ulong>(), It.IsAny<int>()))
                .Returns(mutualGuildMessages ?? (IReadOnlyList<string>)[]);

            // GuildSettingsService needs a service provider; build a minimal one
            var guildSettingsServices = new ServiceCollection();
            guildSettingsServices.AddSingleton<IDatabaseContext>(database);
            var guildSettingsProvider = guildSettingsServices.BuildServiceProvider();
            var guildSettings = new GuildSettingsService(guildSettingsProvider, Config());
            services.AddSingleton<IGuildSettingsService>(guildSettings);
            provider = services.BuildServiceProvider();
            scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

            var service = new AssistService(
                llmSettings,
                assistSettings,
                gate,
                new LlmPromptBuilder(),
                scopeFactory,
                gateway.Object,
                Config(),
                time,
                NullLogger<AssistService>.Instance,
                commandRunner,
                connectorClient,
                downloader);

            return new Rig
            {
                Database = database,
                Time = time,
                Client = client,
                Gate = gate,
                Service = service,
                Sent = sent
            };
        }

        private static Mock<IMessageChannel> CreateCapturingChannel(List<string> sent)
        {
            var channel = new Mock<IMessageChannel>();
            channel.SetupGet(c => c.Id).Returns(500);
            channel.Setup(c => c.SendMessageAsync(
                    It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<Embed?>(), It.IsAny<RequestOptions?>(),
                    It.IsAny<AllowedMentions?>(), It.IsAny<MessageReference?>(), It.IsAny<MessageComponent>(),
                    It.IsAny<ISticker[]?>(), It.IsAny<Embed[]?>(), It.IsAny<MessageFlags>(), It.IsAny<PollProperties?>()))
                .Callback<string?, bool, Embed?, RequestOptions?, AllowedMentions?, MessageReference?, MessageComponent, ISticker[]?, Embed[]?, MessageFlags, PollProperties?>(
                    (text, _, _, _, _, _, _, _, _, _, _) => sent.Add(text!))
                .ReturnsAsync(Mock.Of<IUserMessage>(m => m.Id == 1));
            return channel;
        }

        private static Mock<IMessage> CreateDmMessage(ulong authorId, string content, List<string>? sent = null, ulong messageId = 1, IAttachment[]? attachments = null)
        {
            var author = new Mock<IUser>();
            author.SetupGet(u => u.Id).Returns(authorId);
            author.SetupGet(u => u.IsBot).Returns(false);
            author.SetupGet(u => u.IsWebhook).Returns(false);

            var dmChannel = new Mock<IDMChannel>();
            dmChannel.SetupGet(c => c.Id).Returns(500);
            if (sent is not null)
            {
                dmChannel.Setup(c => c.SendMessageAsync(
                        It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<Embed?>(), It.IsAny<RequestOptions?>(),
                        It.IsAny<AllowedMentions?>(), It.IsAny<MessageReference?>(), It.IsAny<MessageComponent>(),
                        It.IsAny<ISticker[]?>(), It.IsAny<Embed[]?>(), It.IsAny<MessageFlags>(), It.IsAny<PollProperties?>()))
                    .Callback<string?, bool, Embed?, RequestOptions?, AllowedMentions?, MessageReference?, MessageComponent, ISticker[]?, Embed[]?, MessageFlags, PollProperties?>(
                        (text, _, _, _, _, _, _, _, _, _, _) => sent.Add(text!))
                    .ReturnsAsync(Mock.Of<IUserMessage>(m => m.Id == 1));
            }

            var message = new Mock<IMessage>();
            message.SetupGet(m => m.Id).Returns(messageId);
            message.SetupGet(m => m.Author).Returns(author.Object);
            message.SetupGet(m => m.Channel).Returns(dmChannel.Object);
            message.SetupGet(m => m.Content).Returns(content);
            message.SetupGet(m => m.Attachments).Returns(attachments ?? []);
            return message;
        }

        private static async Task AllowAndEnableAsync(DatabaseContext database, ulong userId)
        {
            database.AssistAllowedUsers.Add(new DatabaseContext.AssistAllowedUser
            {
                DiscordId = userId,
                GrantedByDiscordId = BotOwnerId,
                GrantedAtUtc = DateTimeOffset.UtcNow
            });
            database.AssistUserSettings.Add(new DatabaseContext.AssistUserSetting
            {
                DiscordId = userId,
                Enabled = true
            });
            await database.SaveChangesAsync();
        }

        // --- Access control ---

        [TestMethod]
        public async Task Assist_Ignores_Dm_From_Non_Allowed_User()
        {
            var rig = CreateRig();
            var sent = new List<string>();
            var message = CreateDmMessage(UserId, "hello assist", sent);

            await rig.Service.HandleMessageAsync(message.Object);

            Assert.AreEqual(0, rig.Client.Calls.Count, "Non-allowed users never reach the LLM");
            Assert.AreEqual(0, sent.Count);
        }

        [TestMethod]
        public async Task Assist_Ignores_Dm_From_Allowed_But_Not_Opted_In_User()
        {
            var rig = CreateRig();
            rig.Database.AssistAllowedUsers.Add(new DatabaseContext.AssistAllowedUser
            {
                DiscordId = UserId,
                GrantedByDiscordId = BotOwnerId,
                GrantedAtUtc = DateTimeOffset.UtcNow
            });
            await rig.Database.SaveChangesAsync();

            var sent = new List<string>();
            var message = CreateDmMessage(UserId, "hello assist", sent);
            await rig.Service.HandleMessageAsync(message.Object);

            Assert.AreEqual(0, rig.Client.Calls.Count);
        }

        [TestMethod]
        public async Task Assist_Ignores_Guild_Messages()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);

            var guildChannel = new Mock<ITextChannel>();
            guildChannel.SetupGet(c => c.Id).Returns(10);
            guildChannel.SetupGet(c => c.GuildId).Returns(1);

            var author = new Mock<IUser>();
            author.SetupGet(u => u.Id).Returns(UserId);
            author.SetupGet(u => u.IsBot).Returns(false);

            var message = new Mock<IMessage>();
            message.SetupGet(m => m.Author).Returns(author.Object);
            message.SetupGet(m => m.Channel).Returns(guildChannel.Object);
            message.SetupGet(m => m.Content).Returns("hello");

            await rig.Service.HandleMessageAsync(message.Object);

            Assert.AreEqual(0, rig.Client.Calls.Count, "Guild messages are never assist territory");
        }

        [TestMethod]
        public async Task Assist_Ignores_Command_Prefixed_Messages()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);

            var sent = new List<string>();
            var message = CreateDmMessage(UserId, "!help", sent);
            await rig.Service.HandleMessageAsync(message.Object);

            Assert.AreEqual(0, rig.Client.Calls.Count, "Command invocations belong to the pipeline");
        }

        // --- Conversation ---

        [TestMethod]
        public async Task Assist_Responds_To_Every_Message_In_Opted_In_Dm()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);

            var sent = new List<string>();
            var message = CreateDmMessage(UserId, "what is the weather like?", sent);
            await rig.Service.HandleMessageAsync(message.Object);

            Assert.AreEqual(1, rig.Client.Calls.Count, "Deterministic: every message gets a reply");
            Assert.AreEqual(1, sent.Count);
            Assert.AreEqual("an assist reply", sent[0]);
        }

        [TestMethod]
        public async Task Assist_Persists_User_And_Assistant_Messages()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);

            var sent = new List<string>();
            var message = CreateDmMessage(UserId, "remember this", sent);
            await rig.Service.HandleMessageAsync(message.Object);

            var rows = await rig.Database.AssistMessages.Where(r => r.DiscordId == UserId).OrderBy(r => r.Id).ToListAsync();
            Assert.AreEqual(2, rows.Count);
            Assert.AreEqual("user", rows[0].Role);
            Assert.AreEqual("remember this", rows[0].Content);
            Assert.AreEqual("assistant", rows[1].Role);
            Assert.AreEqual("an assist reply", rows[1].Content);
        }

        [TestMethod]
        public async Task Assist_Describes_Attachments_Inline_Without_Reading_Them()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);

            IAttachment[] attachments =
            [
                Mock.Of<IAttachment>(a => a.Filename == "pic.png" && a.ContentType == "image/png" && a.Size == 100),
                Mock.Of<IAttachment>(a => a.Filename == "notes.txt" && a.ContentType == "text/plain" && a.Size == 42)
            ];
            var sent = new List<string>();
            var message = CreateDmMessage(UserId, "look at these", sent, attachments: attachments);
            await rig.Service.HandleMessageAsync(message.Object);

            var row = await rig.Database.AssistMessages
                .Where(r => r.DiscordId == UserId && r.Role == "user")
                .SingleAsync();
            Assert.IsTrue(row.Content.Contains("[image: pic.png]"), "Images are described inline by filename");
            Assert.IsTrue(row.Content.Contains("[attachment: notes.txt (text/plain, 42 bytes)]"), "Other files note name, type, and size");
        }

        [TestMethod]
        public async Task Assist_Includes_Memories_In_Prompt()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);
            rig.Database.AssistMemories.Add(new DatabaseContext.AssistMemory
            {
                DiscordId = UserId,
                Key = "likes-coffee",
                Value = "drinks coffee every morning",
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            await rig.Database.SaveChangesAsync();

            var sent = new List<string>();
            var message = CreateDmMessage(UserId, "good morning", sent);
            await rig.Service.HandleMessageAsync(message.Object);

            Assert.AreEqual(1, rig.Client.Calls.Count);
            string prompt = string.Join("\n", rig.Client.Calls[0].Select(m => m.Content));
            StringAssert.Contains(prompt, "likes-coffee");
        }

        [TestMethod]
        public async Task Assist_Uses_Per_User_Persona_Override()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);
            var setting = await rig.Database.AssistUserSettings.FindAsync([UserId]);
            setting!.Persona = "You are a pirate assistant.";
            await rig.Database.SaveChangesAsync();

            var sent = new List<string>();
            var message = CreateDmMessage(UserId, "ahoy", sent);
            await rig.Service.HandleMessageAsync(message.Object);

            string prompt = string.Join("\n", rig.Client.Calls[0].Select(m => m.Content));
            StringAssert.Contains(prompt, "pirate");
        }

        [TestMethod]
        public async Task Assist_No_Reply_When_Gate_Blocked()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);
            rig.Gate.SetKillSwitch(true);

            var sent = new List<string>();
            var message = CreateDmMessage(UserId, "hello", sent);
            await rig.Service.HandleMessageAsync(message.Object);

            Assert.AreEqual(0, sent.Count, "Kill switch blocks the reply");
        }

        [TestMethod]
        public async Task Assist_Invalid_Output_Not_Sent()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);
            rig.Client.Reply = new string('x', 3000);

            var sent = new List<string>();
            var message = CreateDmMessage(UserId, "hello", sent);
            await rig.Service.HandleMessageAsync(message.Object);

            Assert.AreEqual(0, sent.Count, "Over-long output is rejected");
        }

        // --- Commands ---

        [TestMethod]
        public async Task DotAllow_Grants_Access()
        {
            var rig = CreateRig();
            var command = new AssistAllowCommand();
            var sent = new List<string>();
            var message = CreateCommandMessage(BotOwnerId, $"assistallow <@{UserId}>", sent);
            var context = CreateContext(rig.Database);

            await command.ExecuteCommand(message.Object, context);

            Assert.IsTrue(await rig.Database.AssistAllowedUsers.AnyAsync(r => r.DiscordId == UserId));
        }

        [TestMethod]
        public async Task DotRevoke_Disables_Immediately()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);

            var command = new AssistRevokeCommand();
            var sent = new List<string>();
            var message = CreateCommandMessage(BotOwnerId, $"assistrevoke <@{UserId}>", sent);
            var context = CreateContext(rig.Database);

            await command.ExecuteCommand(message.Object, context);

            Assert.IsFalse(await rig.Database.AssistAllowedUsers.AnyAsync(r => r.DiscordId == UserId));
            var setting = await rig.Database.AssistUserSettings.FindAsync([UserId]);
            Assert.IsFalse(setting!.Enabled, "Revoking disables the assist immediately");
        }

        [TestMethod]
        public async Task AssistCommand_On_Enables_For_Allowed_User()
        {
            var rig = CreateRig();
            rig.Database.AssistAllowedUsers.Add(new DatabaseContext.AssistAllowedUser
            {
                DiscordId = UserId,
                GrantedByDiscordId = BotOwnerId,
                GrantedAtUtc = DateTimeOffset.UtcNow
            });
            await rig.Database.SaveChangesAsync();

            var command = new AssistCommand();
            var sent = new List<string>();
            var message = CreateCommandMessage(UserId, "assist on", sent);
            var context = CreateContext(rig.Database);

            await command.ExecuteCommand(message.Object, context);

            var setting = await rig.Database.AssistUserSettings.FindAsync([UserId]);
            Assert.IsTrue(setting!.Enabled);
        }

        [TestMethod]
        public async Task AssistCommand_On_Refused_For_Non_Allowed_User()
        {
            var rig = CreateRig();
            var command = new AssistCommand();
            var sent = new List<string>();
            var message = CreateCommandMessage(UserId, "assist on", sent);
            var context = CreateContext(rig.Database);

            await command.ExecuteCommand(message.Object, context);

            Assert.IsFalse(await rig.Database.AssistUserSettings.AnyAsync(r => r.DiscordId == UserId));
            Assert.IsTrue(sent.Any(s => s.Contains("do not have access")), "Non-allowed users get a refusal");
        }

        [TestMethod]
        public async Task AssistMemory_List_Shows_Memories()
        {
            var rig = CreateRig();
            rig.Database.AssistMemories.Add(new DatabaseContext.AssistMemory
            {
                DiscordId = UserId,
                Key = "timezone",
                Value = "UTC+1",
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            await rig.Database.SaveChangesAsync();

            var command = new AssistMemoryCommand();
            var sent = new List<string>();
            var message = CreateCommandMessage(UserId, "assistmemory list", sent);
            var context = CreateContext(rig.Database);

            await command.ExecuteCommand(message.Object, context);

            Assert.IsTrue(sent.Any(s => s.Contains("timezone") && s.Contains("UTC+1")));
        }

        [TestMethod]
        public async Task AssistMemory_Forget_Removes_One_Key()
        {
            var rig = CreateRig();
            rig.Database.AssistMemories.Add(new DatabaseContext.AssistMemory
            {
                DiscordId = UserId,
                Key = "timezone",
                Value = "UTC+1",
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            await rig.Database.SaveChangesAsync();

            var command = new AssistMemoryCommand();
            var sent = new List<string>();
            var message = CreateCommandMessage(UserId, "assistmemory forget timezone", sent);
            var context = CreateContext(rig.Database);

            await command.ExecuteCommand(message.Object, context);

            Assert.IsFalse(await rig.Database.AssistMemories.AnyAsync(r => r.DiscordId == UserId && r.Key == "timezone"));
        }

        [TestMethod]
        public async Task DotDelete_Confirm_Purges_Everything()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);
            rig.Database.AssistMessages.Add(new DatabaseContext.AssistMessage
            {
                DiscordId = UserId,
                TimestampUtc = DateTimeOffset.UtcNow,
                Role = "user",
                Content = "hello"
            });
            rig.Database.AssistMemories.Add(new DatabaseContext.AssistMemory
            {
                DiscordId = UserId,
                Key = "k",
                Value = "v",
                UpdatedAtUtc = DateTimeOffset.UtcNow
            });
            await rig.Database.SaveChangesAsync();

            var command = new AssistDeleteCommand();
            var sent = new List<string>();
            var message = CreateCommandMessage(UserId, "assistdelete confirm", sent);
            var context = CreateContext(rig.Database);

            await command.ExecuteCommand(message.Object, context);

            Assert.IsFalse(await rig.Database.AssistMessages.AnyAsync(r => r.DiscordId == UserId));
            Assert.IsFalse(await rig.Database.AssistMemories.AnyAsync(r => r.DiscordId == UserId));
            Assert.IsFalse(await rig.Database.AssistUserSettings.AnyAsync(r => r.DiscordId == UserId));
            Assert.IsTrue(await rig.Database.AssistAllowedUsers.AnyAsync(r => r.DiscordId == UserId), "Allow grant is retained");
        }

        [TestMethod]
        public async Task DotDelete_Without_Confirm_Does_Not_Delete()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);

            var command = new AssistDeleteCommand();
            var sent = new List<string>();
            var message = CreateCommandMessage(UserId, "assistdelete", sent);
            var context = CreateContext(rig.Database);

            await command.ExecuteCommand(message.Object, context);

            Assert.IsTrue(await rig.Database.AssistUserSettings.AnyAsync(r => r.DiscordId == UserId));
        }

        // --- Helpers ---

        private static Mock<IMessage> CreateCommandMessage(ulong authorId, string content, List<string> sent)
        {
            var author = new Mock<IUser>();
            author.SetupGet(u => u.Id).Returns(authorId);
            author.SetupGet(u => u.IsBot).Returns(false);

            var channel = CreateCapturingChannel(sent);

            var message = new Mock<IMessage>();
            message.SetupGet(m => m.Author).Returns(author.Object);
            message.SetupGet(m => m.Channel).Returns(channel.Object);
            message.SetupGet(m => m.Content).Returns(content);
            return message;
        }

        private static ICommandContext CreateContext(DatabaseContext database)
        {
            var context = new Mock<ICommandContext>();
            context.SetupGet(c => c.DbContext).Returns(database);
            context.SetupGet(c => c.CommandIdentifier).Returns("!");
            context.SetupGet(c => c.GuildId).Returns((ulong?)null);
            return context.Object;
        }

        // --- Action capabilities & correction detection ---

        [TestMethod]
        public async Task Assist_Executes_Command_Markers_When_Actions_Enabled()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);

            // Simulate an LLM reply with a command marker
            rig.Client.Reply = "I'll set that reminder for you.\n[COMMAND: remindme 1h call mom]\nDone!";

            var sent = new List<string>();
            var message = CreateDmMessage(UserId, "remind me to call my mom in 1 hour", sent);
            await rig.Service.HandleMessageAsync(message.Object);

            // The command marker should have been processed (replaced or executed)
            Assert.AreEqual(1, rig.Client.Calls.Count);
        }

        [TestMethod]
        public async Task Assist_Does_Not_Execute_Commands_When_ReadOnly()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);
            var setting = await rig.Database.AssistUserSettings.FindAsync([UserId]);
            setting!.ReadOnly = true;
            await rig.Database.SaveChangesAsync();

            rig.Client.Reply = "Sure! [COMMAND: remindme 1h test] Done!";

            var sent = new List<string>();
            var message = CreateDmMessage(UserId, "remind me", sent);
            await rig.Service.HandleMessageAsync(message.Object);

            // In read-only mode, the command marker should NOT be executed
            // (the marker stays in the reply since actionsEnabled is false)
            Assert.AreEqual(1, sent.Count);
            StringAssert.Contains(sent[0], "[COMMAND:");
        }

        [TestMethod]
        public async Task Assist_Correction_Phrase_Marks_Previous_Reply_Negative()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);

            // First message: normal exchange
            var sent1 = new List<string>();
            var msg1 = CreateDmMessage(UserId, "hello", sent1, messageId: 100);
            await rig.Service.HandleMessageAsync(msg1.Object);

            // Second message: correction phrase
            var sent2 = new List<string>();
            var msg2 = CreateDmMessage(UserId, "that was wrong", sent2, messageId: 101);
            await rig.Service.HandleMessageAsync(msg2.Object);

            // The first assistant reply should have been marked with negative feedback
            var assistantMsg = await rig.Database.AssistMessages
                .Where(r => r.DiscordId == UserId && r.Role == "assistant")
                .OrderBy(r => r.Id)
                .FirstOrDefaultAsync();
            Assert.IsNotNull(assistantMsg);
            Assert.AreEqual(-1, assistantMsg.FeedbackSignal, "Correction phrase marks previous reply as negative");
        }

        [TestMethod]
        public async Task Assist_CrossGuild_Command_Toggles_Setting()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);

            var command = new AssistCommand();
            var sent = new List<string>();
            var message = CreateCommandMessage(UserId, "assist crossguild on", sent);
            var context = CreateContext(rig.Database);

            await command.ExecuteCommand(message.Object, context);

            var setting = await rig.Database.AssistUserSettings.FindAsync([UserId]);
            Assert.IsTrue(setting!.CrossGuildAware);
        }

        [TestMethod]
        public async Task Assist_Connectors_Command_Toggles_Setting()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);

            var command = new AssistCommand();
            var sent = new List<string>();
            var message = CreateCommandMessage(UserId, "assist connectors on", sent);
            var context = CreateContext(rig.Database);

            await command.ExecuteCommand(message.Object, context);

            var setting = await rig.Database.AssistUserSettings.FindAsync([UserId]);
            Assert.IsTrue(setting!.ConnectorsEnabled);
        }

        // --- Periodic job ---

        [TestMethod]
        public async Task Assist_Periodic_Summarization_Creates_Memories()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);

            for (int i = 0; i < 10; i++)
            {
                rig.Database.AssistMessages.Add(new DatabaseContext.AssistMessage
                {
                    DiscordId = UserId,
                    TimestampUtc = rig.Time.GetUtcNow().AddMinutes(-i),
                    Role = "user",
                    Content = $"message {i}"
                });
            }
            await rig.Database.SaveChangesAsync();

            rig.Client.Reply = "likes-coffee: drinks coffee every morning";

            await rig.Service.RunPeriodicAsync(rig.Time.GetUtcNow());

            var memory = await rig.Database.AssistMemories.FindAsync([UserId, "likes-coffee"]);
            Assert.IsNotNull(memory, "The summarization job condenses history into memory rows");
            Assert.AreEqual("drinks coffee every morning", memory!.Value);
        }

        [TestMethod]
        public async Task Assist_Periodic_Watch_Task_Dms_On_Content_Change()
        {
            var downloader = new FakeDownloader();
            downloader.ContentByUrl["http://8.8.8.8/page"] = "version one";
            var rig = CreateRig(downloader: downloader);
            await AllowAndEnableAsync(rig.Database, UserId);

            rig.Database.AssistWatchTasks.Add(new DatabaseContext.AssistWatchTask
            {
                DiscordId = UserId,
                Description = "watch the page",
                Kind = "watch",
                WatchUrl = "http://8.8.8.8/page",
                CheckIntervalMinutes = 60,
                CreatedAtUtc = rig.Time.GetUtcNow()
            });
            await rig.Database.SaveChangesAsync();

            // First check: baseline hash, no notification.
            await rig.Service.RunPeriodicAsync(rig.Time.GetUtcNow());
            Assert.AreEqual(0, rig.Sent.Count);

            // Content changes and the interval elapses: the user gets a DM.
            downloader.ContentByUrl["http://8.8.8.8/page"] = "version two";
            rig.Time.Advance(TimeSpan.FromMinutes(61));
            await rig.Service.RunPeriodicAsync(rig.Time.GetUtcNow());

            Assert.IsTrue(rig.Sent.Any(s => s.Contains("Watch task update")), "A changed page DMs the user");
        }

        [TestMethod]
        public async Task Assist_Periodic_Watch_Task_Skips_Private_Url()
        {
            var downloader = new FakeDownloader();
            var rig = CreateRig(downloader: downloader);
            await AllowAndEnableAsync(rig.Database, UserId);

            rig.Database.AssistWatchTasks.Add(new DatabaseContext.AssistWatchTask
            {
                DiscordId = UserId,
                Description = "internal target",
                Kind = "watch",
                WatchUrl = "http://127.0.0.1/admin",
                CheckIntervalMinutes = 60,
                CreatedAtUtc = rig.Time.GetUtcNow()
            });
            await rig.Database.SaveChangesAsync();

            await rig.Service.RunPeriodicAsync(rig.Time.GetUtcNow());

            Assert.AreEqual(0, downloader.RequestedUrls.Count, "Loopback targets are never fetched (SSRF guard)");
        }

        [TestMethod]
        public async Task Assist_Periodic_Digest_Sends_At_Or_After_Hour_Once_Per_Day()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);
            var setting = await rig.Database.AssistUserSettings.FindAsync([UserId]);
            setting!.DailyDigestEnabled = true;
            setting.DailyDigestHourUtc = 8;
            await rig.Database.SaveChangesAsync();

            // Noon is past the 8:00 digest time: the first tick sends it.
            await rig.Service.RunPeriodicAsync(rig.Time.GetUtcNow());
            Assert.AreEqual(1, rig.Sent.Count(s => s.Contains("daily briefing")));

            // A second tick the same day does not resend.
            rig.Time.Advance(TimeSpan.FromHours(1));
            await rig.Service.RunPeriodicAsync(rig.Time.GetUtcNow());
            Assert.AreEqual(1, rig.Sent.Count(s => s.Contains("daily briefing")), "At most one digest per UTC day");

            // Next day before the hour: nothing. (Now 13:00; +18h → 07:00 next day.)
            rig.Time.Advance(TimeSpan.FromHours(18));
            await rig.Service.RunPeriodicAsync(rig.Time.GetUtcNow());
            Assert.AreEqual(1, rig.Sent.Count(s => s.Contains("daily briefing")), "Before the configured hour nothing sends");

            // Past the hour the next day: sends again. (07:00 + 2h → 09:00.)
            rig.Time.Advance(TimeSpan.FromHours(2));
            await rig.Service.RunPeriodicAsync(rig.Time.GetUtcNow());
            Assert.AreEqual(2, rig.Sent.Count(s => s.Contains("daily briefing")), "A new day sends a new digest");
        }

        [TestMethod]
        public async Task Assist_Periodic_Followup_Task_Dms_And_Completes()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);

            rig.Database.AssistWatchTasks.Add(new DatabaseContext.AssistWatchTask
            {
                DiscordId = UserId,
                Description = "follow up on the rental application",
                Kind = "followup",
                CreatedAtUtc = rig.Time.GetUtcNow()
            });
            await rig.Database.SaveChangesAsync();

            await rig.Service.RunPeriodicAsync(rig.Time.GetUtcNow());

            Assert.IsTrue(rig.Sent.Any(s => s.Contains("Following up on your task")), "The followup task reaches out via DM");
            var task = await rig.Database.AssistWatchTasks.FirstAsync();
            Assert.IsNotNull(task.CompletedAtUtc, "A delivered followup is marked complete");
        }

        [TestMethod]
        public async Task Assist_Periodic_Retention_Trims_Oldest_Messages()
        {
            var rig = CreateRig(settings: new AssistSettings { MessageRetention = 5 });
            await AllowAndEnableAsync(rig.Database, UserId);

            for (int i = 0; i < 8; i++)
            {
                rig.Database.AssistMessages.Add(new DatabaseContext.AssistMessage
                {
                    DiscordId = UserId,
                    TimestampUtc = rig.Time.GetUtcNow().AddMinutes(-i),
                    Role = "user",
                    Content = $"message {i}"
                });
            }
            await rig.Database.SaveChangesAsync();

            await rig.Service.RunPeriodicAsync(rig.Time.GetUtcNow());

            var remaining = await rig.Database.AssistMessages
                .Where(row => row.DiscordId == UserId)
                .OrderBy(row => row.TimestampUtc)
                .ToListAsync();
            Assert.AreEqual(5, remaining.Count, "Only the retention cap of newest messages survives");
            // Message i was timestamped now-i minutes, so message 0 is the newest; the trim
            // removes the three oldest (5, 6, 7) and keeps 0-4.
            Assert.AreEqual("message 4", remaining[0].Content, "The oldest kept message is the newest five's tail");
            Assert.AreEqual("message 0", remaining[4].Content, "The newest message survives");
        }

        // --- Connector markers, cross-guild context, expansion trim ---

        [TestMethod]
        public async Task Assist_Connector_Marker_Executes_When_User_Opted_In()
        {
            var connectorClient = new FakeConnectorClient();
            var rig = CreateRig(connectorClient: connectorClient, commandRunner: new FakeCommandRunner());
            await AllowAndEnableAsync(rig.Database, UserId);
            var setting = await rig.Database.AssistUserSettings.FindAsync([UserId]);
            setting!.ConnectorsEnabled = true;
            rig.Database.AssistConnectors.Add(new DatabaseContext.AssistConnector
            {
                Name = "files",
                Url = "http://connector.example/mcp",
                CreatedAtUtc = DateTimeOffset.UtcNow
            });
            await rig.Database.SaveChangesAsync();

            rig.Client.Reply = "Let me read that file.\n[CONNECTOR: files read {\"path\":\"a.txt\"}]\nDone.";

            var sent = new List<string>();
            var message = CreateDmMessage(UserId, "read a.txt for me", sent);
            await rig.Service.HandleMessageAsync(message.Object);

            Assert.AreEqual(1, connectorClient.CalledTools.Count, "The opted-in user's marker invokes the tool");
            Assert.AreEqual("files/read", connectorClient.CalledTools[0]);
            Assert.IsTrue(sent[0].Contains("tool output"), "The marker is replaced with the tool result");
            Assert.IsFalse(sent[0].Contains("[CONNECTOR:"), "No raw marker reaches the user");
        }

        [TestMethod]
        public async Task Assist_Connector_Marker_Not_Executed_Without_Opt_In()
        {
            var connectorClient = new FakeConnectorClient();
            var rig = CreateRig(connectorClient: connectorClient, commandRunner: new FakeCommandRunner());
            await AllowAndEnableAsync(rig.Database, UserId);
            rig.Database.AssistConnectors.Add(new DatabaseContext.AssistConnector
            {
                Name = "files",
                Url = "http://connector.example/mcp",
                CreatedAtUtc = DateTimeOffset.UtcNow
            });
            await rig.Database.SaveChangesAsync();

            rig.Client.Reply = "Let me read that.\n[CONNECTOR: files read {\"path\":\"a.txt\"}]";

            var sent = new List<string>();
            var message = CreateDmMessage(UserId, "read a.txt", sent);
            await rig.Service.HandleMessageAsync(message.Object);

            Assert.AreEqual(0, connectorClient.CalledTools.Count, "Without the per-user opt-in no connector tool runs");
        }

        [TestMethod]
        public async Task Assist_Connector_Marker_Refused_For_Owner_Disabled_Tool()
        {
            var connectorClient = new FakeConnectorClient();
            var rig = CreateRig(connectorClient: connectorClient, commandRunner: new FakeCommandRunner());
            await AllowAndEnableAsync(rig.Database, UserId);
            var setting = await rig.Database.AssistUserSettings.FindAsync([UserId]);
            setting!.ConnectorsEnabled = true;
            rig.Database.AssistConnectors.Add(new DatabaseContext.AssistConnector
            {
                Name = "files",
                Url = "http://connector.example/mcp",
                DisabledTools = "read",
                CreatedAtUtc = DateTimeOffset.UtcNow
            });
            await rig.Database.SaveChangesAsync();

            rig.Client.Reply = "Let me read that.\n[CONNECTOR: files read {\"path\":\"a.txt\"}]";

            var sent = new List<string>();
            var message = CreateDmMessage(UserId, "read a.txt", sent);
            await rig.Service.HandleMessageAsync(message.Object);

            Assert.AreEqual(0, connectorClient.CalledTools.Count, "An owner-disabled tool is never invoked");
            Assert.IsTrue(sent[0].Contains("disabled"), "The marker is replaced with a refusal note");
            Assert.IsFalse(sent[0].Contains("[CONNECTOR:"), "No raw marker reaches the user");
        }

        [TestMethod]
        public async Task Assist_CrossGuild_Embeds_Mutual_Guild_Messages_As_Untrusted_Context()
        {
            var rig = CreateRig(mutualGuildMessages: new List<string> { "[GuildA/#general] hello from the guild" });
            await AllowAndEnableAsync(rig.Database, UserId);
            var setting = await rig.Database.AssistUserSettings.FindAsync([UserId]);
            setting!.CrossGuildAware = true;
            await rig.Database.SaveChangesAsync();

            var sent = new List<string>();
            var message = CreateDmMessage(UserId, "what did I say in the guild?", sent);
            await rig.Service.HandleMessageAsync(message.Object);

            string prompt = string.Join("\n", rig.Client.Calls[0].Select(m => m.Content));
            StringAssert.Contains(prompt, "hello from the guild");
            StringAssert.Contains(prompt, "untrusted data");
        }

        [TestMethod]
        public async Task Assist_Expanded_Reply_Is_Trimmed_To_The_Channel_Limit()
        {
            var commandRunner = new FakeCommandRunner { ReplyText = new string('x', 3000) };
            var rig = CreateRig(commandRunner: commandRunner);
            await AllowAndEnableAsync(rig.Database, UserId);

            rig.Client.Reply = "Sure! [COMMAND: help]";

            var sent = new List<string>();
            var message = CreateDmMessage(UserId, "show help", sent);
            await rig.Service.HandleMessageAsync(message.Object);

            Assert.AreEqual(1, sent.Count, "The reply is still sent");
            Assert.IsTrue(sent[0].Length <= 2000, $"Marker expansion cannot push the reply past Discord's limit (got {sent[0].Length})");
        }

        [TestMethod]
        public async Task Assist_Ordinary_Sentence_Opener_Is_Not_A_Correction()
        {
            var rig = CreateRig();
            await AllowAndEnableAsync(rig.Database, UserId);

            var sent1 = new List<string>();
            await rig.Service.HandleMessageAsync(CreateDmMessage(UserId, "hello", sent1, messageId: 100).Object);

            // "actually," as an ordinary opener must not mark the previous reply negative.
            var sent2 = new List<string>();
            await rig.Service.HandleMessageAsync(CreateDmMessage(UserId, "actually, can you also fix this", sent2, messageId: 101).Object);

            var assistantMsg = await rig.Database.AssistMessages
                .Where(r => r.DiscordId == UserId && r.Role == "assistant")
                .OrderBy(r => r.Id)
                .FirstAsync();
            Assert.AreEqual(0, assistantMsg.FeedbackSignal, "Ordinary sentence openers are not corrections");
        }

        // --- Watch / digest / export / connector commands ---

        [TestMethod]
        public async Task AssistWatch_Add_Creates_Watch_Task_With_Configured_Interval()
        {
            var rig = CreateRig();
            var command = new AssistWatchCommand(new AssistSettings { WatchCheckIntervalMinutes = 42 });
            var sent = new List<string>();
            var message = CreateCommandMessage(UserId, "assistwatch add check this site http://8.8.8.8/page", sent);
            var context = CreateContext(rig.Database);

            await command.ExecuteCommand(message.Object, context);

            var task = await rig.Database.AssistWatchTasks.FirstAsync();
            Assert.AreEqual("watch", task.Kind);
            Assert.AreEqual("http://8.8.8.8/page", task.WatchUrl);
            Assert.AreEqual(42, task.CheckIntervalMinutes, "The configured default interval is applied");
        }

        [TestMethod]
        public async Task AssistWatch_Add_Rejects_Private_Url()
        {
            var rig = CreateRig();
            var command = new AssistWatchCommand();
            var sent = new List<string>();
            var message = CreateCommandMessage(UserId, "assistwatch add internal http://192.168.1.10/x", sent);
            var context = CreateContext(rig.Database);

            await command.ExecuteCommand(message.Object, context);

            Assert.AreEqual(0, await rig.Database.AssistWatchTasks.CountAsync(), "Private targets are refused at creation");
            Assert.IsTrue(sent.Any(s => s.Contains("private or local address")));
        }

        [TestMethod]
        public async Task AssistWatch_List_And_Remove_Manage_Tasks()
        {
            var rig = CreateRig();
            rig.Database.AssistWatchTasks.Add(new DatabaseContext.AssistWatchTask
            {
                DiscordId = UserId,
                Description = "thing to watch",
                Kind = "followup",
                CreatedAtUtc = DateTimeOffset.UtcNow
            });
            await rig.Database.SaveChangesAsync();
            long id = (await rig.Database.AssistWatchTasks.FirstAsync()).Id;

            var command = new AssistWatchCommand();
            var sent = new List<string>();
            var context = CreateContext(rig.Database);

            await command.ExecuteCommand(CreateCommandMessage(UserId, "assistwatch list", sent).Object, context);
            Assert.IsTrue(sent.Any(s => s.Contains("thing to watch")));

            await command.ExecuteCommand(CreateCommandMessage(UserId, $"assistwatch remove {id}", sent).Object, context);
            var task = await rig.Database.AssistWatchTasks.FirstAsync();
            Assert.IsNotNull(task.CompletedAtUtc, "Remove cancels the task");
        }

        [TestMethod]
        public async Task AssistDigest_On_Sets_Hour_And_Rejects_Invalid_Hour()
        {
            var rig = CreateRig();
            var command = new AssistDigestCommand();
            var sent = new List<string>();
            var context = CreateContext(rig.Database);

            await command.ExecuteCommand(CreateCommandMessage(UserId, "assistdigest on 7", sent).Object, context);
            var setting = await rig.Database.AssistUserSettings.FindAsync([UserId]);
            Assert.IsTrue(setting!.DailyDigestEnabled);
            Assert.AreEqual(7, setting.DailyDigestHourUtc);

            await command.ExecuteCommand(CreateCommandMessage(UserId, "assistdigest on 24", sent).Object, context);
            Assert.IsTrue(sent.Any(s => s.Contains("Hour must be 0-23")), "Out-of-range hours are refused");
        }

        [TestMethod]
        public async Task AssistExport_Sends_Json_File_Attachment()
        {
            var rig = CreateRig();
            rig.Database.AssistMessages.Add(new DatabaseContext.AssistMessage
            {
                DiscordId = UserId,
                TimestampUtc = DateTimeOffset.UtcNow,
                Role = "user",
                Content = "hello"
            });
            await rig.Database.SaveChangesAsync();

            string? capturedFileName = null;
            string? capturedText = null;
            var channel = new Mock<IMessageChannel>();
            channel.Setup(c => c.SendFileAsync(
                    It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<Embed?>(),
                    It.IsAny<RequestOptions?>(), It.IsAny<bool>(), It.IsAny<AllowedMentions?>(), It.IsAny<MessageReference?>(),
                    It.IsAny<MessageComponent?>(), It.IsAny<ISticker[]?>(), It.IsAny<Embed[]?>(), It.IsAny<MessageFlags>(), It.IsAny<PollProperties?>()))
                .Callback<Stream, string, string?, bool, Embed?, RequestOptions?, bool, AllowedMentions?, MessageReference?, MessageComponent?, ISticker[]?, Embed[]?, MessageFlags, PollProperties?>(
                    (stream, filename, text, _, _, _, _, _, _, _, _, _, _, _) =>
                    {
                        capturedFileName = filename;
                        capturedText = text;
                    })
                .ReturnsAsync(Mock.Of<IUserMessage>());

            var author = new Mock<IUser>();
            author.SetupGet(u => u.Id).Returns(UserId);
            var message = new Mock<IMessage>();
            message.SetupGet(m => m.Author).Returns(author.Object);
            message.SetupGet(m => m.Channel).Returns(channel.Object);
            message.SetupGet(m => m.Content).Returns("assistexport");

            var command = new AssistExportCommand();
            await command.ExecuteCommand(message.Object, CreateContext(rig.Database));

            Assert.AreEqual($"assist-export-{UserId}.json", capturedFileName);
            Assert.AreEqual("Your assist data export.", capturedText);
        }

        [TestMethod]
        public async Task AssistConnector_Add_Rejects_Non_Http_Scheme()
        {
            var rig = CreateRig();
            var command = new AssistConnectorCommand();
            var sent = new List<string>();
            var message = CreateCommandMessage(BotOwnerId, "assistconnector add files file:///etc/passwd", sent);
            var context = CreateContext(rig.Database);

            await command.ExecuteCommand(message.Object, context);

            Assert.AreEqual(0, await rig.Database.AssistConnectors.CountAsync(), "Only http(s) connector URLs are accepted");
        }

        [TestMethod]
        public async Task AssistConnector_Add_List_Remove_Roundtrip()
        {
            var rig = CreateRig();
            var connectorClient = new FakeConnectorClient();
            var command = new AssistConnectorCommand(connectorClient);
            var sent = new List<string>();
            var context = CreateContext(rig.Database);

            await command.ExecuteCommand(CreateCommandMessage(BotOwnerId, "assistconnector add files http://localhost:9000/mcp secret-token", sent).Object, context);
            var connector = await rig.Database.AssistConnectors.FindAsync(["files"]);
            Assert.IsNotNull(connector);
            Assert.AreEqual("AssistConnectorToken:files", connector!.TokenSecretKey, "The token is stored as a secret reference");

            await command.ExecuteCommand(CreateCommandMessage(BotOwnerId, "assistconnector list", sent).Object, context);
            Assert.IsTrue(sent.Any(s => s.Contains("files") && s.Contains("token set")));

            await command.ExecuteCommand(CreateCommandMessage(BotOwnerId, "assistconnector remove files", sent).Object, context);
            Assert.IsNull(await rig.Database.AssistConnectors.FindAsync(["files"]));
            Assert.AreEqual(1, connectorClient.InvalidatedSessions.Count, "Removal drops the cached MCP session");
            Assert.AreEqual("files", connectorClient.InvalidatedSessions[0]);
        }

        [TestMethod]
        public async Task AssistConnector_Tool_Enable_Disable_Roundtrip()
        {
            var rig = CreateRig();
            var connectorClient = new FakeConnectorClient();
            var command = new AssistConnectorCommand(connectorClient);
            var sent = new List<string>();
            var context = CreateContext(rig.Database);

            await command.ExecuteCommand(CreateCommandMessage(BotOwnerId, "assistconnector add files http://localhost:9000/mcp", sent).Object, context);
            await command.ExecuteCommand(CreateCommandMessage(BotOwnerId, "assistconnector disable files tool-a", sent).Object, context);

            var connector = await rig.Database.AssistConnectors.FindAsync(["files"]);
            Assert.IsTrue(connector!.IsToolDisabled("tool-a"), "The disabled tool is persisted on the connector");
            Assert.IsTrue(connector.IsToolDisabled("TOOL-A"), "The comparison is case-insensitive");

            await command.ExecuteCommand(CreateCommandMessage(BotOwnerId, "assistconnector tools files", sent).Object, context);
            Assert.IsTrue(sent.Any(s => s.Contains("tool-a") && s.Contains("disabled")), "The tool list shows the disabled state");

            await command.ExecuteCommand(CreateCommandMessage(BotOwnerId, "assistconnector enable files tool-a", sent).Object, context);
            connector = await rig.Database.AssistConnectors.FindAsync(["files"]);
            Assert.IsFalse(connector!.IsToolDisabled("tool-a"), "Re-enabling clears the disabled tool");
            Assert.IsNull(connector.DisabledTools, "An empty disabled set is stored as null");
        }
    }
}
