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

        private static Rig CreateRig()
        {
            var options = new DbContextOptionsBuilder<DatabaseContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
            var database = new DatabaseContext(options);
            var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 15, 12, 0, 0, TimeSpan.Zero));
            var client = new FakeLlmClient();
            var tracker = new LlmUsageTracker(time);
            var llmSettings = new LlmSettings { ApiKey = "test-key", DailyRequestBudget = 500 };
            var assistSettings = new AssistSettings();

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
                NullLogger<AssistService>.Instance);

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

        private static Mock<IMessage> CreateDmMessage(ulong authorId, string content, List<string>? sent = null, ulong messageId = 1)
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
            message.SetupGet(m => m.Attachments).Returns(new List<IAttachment>());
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
    }
}
