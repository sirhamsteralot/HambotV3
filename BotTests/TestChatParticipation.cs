using Discord;

using HambotV2.Commands;
using HambotV2.Commands.LlmCommands;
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
    /// Chat participation (Phase B, §3.21) per NFR-34: a fake <see cref="ILlmClient"/>,
    /// <see cref="FakeTimeProvider"/>, an InMemory database, and an injectable random source —
    /// no network, no Discord gateway.
    /// </summary>
    [TestClass]
    public sealed class TestChatParticipation
    {
        private const ulong GuildId = DiscordTestDoubles.DefaultGuildId;
        private const ulong OtherGuildId = 2;
        private const ulong ChannelId = 10;
        private const ulong OtherChannelId = 11;
        private const ulong BotId = 42;
        private const ulong AuthorId = 100;

        private sealed class FakeLlmClient : ILlmClient
        {
            public Queue<LlmResponse> Responses { get; } = new();
            public Exception? Failure { get; set; }
            public List<IReadOnlyList<LlmMessage>> Calls { get; } = new();
            public List<string> RequestedModels { get; } = new();
            public string Reply { get; set; } = "a reply";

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
            public required LlmUsageTracker Tracker { get; init; }
            public ChatParticipationService Service { get; set; } = null!;
            public required Mock<IChatParticipationGateway> Gateway { get; init; }
            public Mock<ITextChannel> Channel { get; set; } = null!;
            public required List<(string Text, AllowedMentions? Mentions)> Sent { get; init; }
            public required Func<double> Random { get; init; }
            public List<IMessage> Window { get; } = new();
            public bool RestFails { get; set; }
            public IMessage? ReferencedMessage { get; set; }
        }

        private static IConfiguration Config() =>
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["BotConfiguration:BotName"] = "HamBot"
            }).Build();

        private static LlmSettings Settings(LlmChatSettings? chat = null, int budget = 500) =>
            new() { ApiKey = "test-key", DailyRequestBudget = budget, Chat = chat ?? new LlmChatSettings() };

        /// <summary>Test-friendly cadence bounds: 1 message / 1 minute / 1 minute channel cooldown.</summary>
        private static LlmChatSettings LooseBounds() => new()
        {
            MinMessagesBetweenReplies = 1,
            MinMinutesBetweenReplies = 1,
            ChannelCooldownMinutes = 1
        };

        /// <summary>Burst detection disabled, so probability tests isolate the window tier (test messages share one fake timestamp).</summary>
        private static LlmChatSettings NoBurst() => new() { BurstMessages = 10_000 };

        private static IServiceScopeFactory ScopeFactoryFor(DatabaseContext database)
        {
            var services = new ServiceCollection();
            // Singleton so a disposed scope (one per run) never disposes the shared test database.
            services.AddSingleton<IDatabaseContext>(database);
            return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        }

        private static Mock<IGuildUser> CreateBotUser(string? nickname = "Hammy", string? globalName = "HamBot", string? username = "hambot")
        {
            var user = new Mock<IGuildUser>();
            user.SetupGet(u => u.Id).Returns(BotId);
            user.SetupGet(u => u.Nickname).Returns(nickname!);
            user.SetupGet(u => u.GlobalName).Returns(globalName!);
            user.SetupGet(u => u.Username).Returns(username!);
            return user;
        }

        private static Mock<ITextChannel> CreateChannel(ulong channelId, ulong guildId, List<(string, AllowedMentions?)> sent, Rig? rig = null)
        {
            var guild = new Mock<IGuild>();
            var channel = new Mock<ITextChannel>();
            channel.SetupGet(c => c.Id).Returns(channelId);
            channel.SetupGet(c => c.GuildId).Returns(guildId);
            channel.SetupGet(c => c.Guild).Returns(guild.Object);
            channel
                .Setup(c => c.SendMessageAsync(
                    It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<Embed?>(), It.IsAny<RequestOptions?>(),
                    It.IsAny<AllowedMentions?>(), It.IsAny<MessageReference?>(), It.IsAny<MessageComponent>(),
                    It.IsAny<ISticker[]?>(), It.IsAny<Embed[]?>(), It.IsAny<MessageFlags>(), It.IsAny<PollProperties?>()))
                .Callback<string?, bool, Embed?, RequestOptions?, AllowedMentions?, MessageReference?, MessageComponent, ISticker[]?, Embed[]?, MessageFlags, PollProperties?>(
                    (text, _, _, _, mentions, _, _, _, _, _, _) => sent.Add((text!, mentions)))
                .Returns(Task.FromResult<IUserMessage?>(null));
            channel
                .Setup(c => c.GetMessagesAsync(It.IsAny<int>(), It.IsAny<CacheMode>(), It.IsAny<RequestOptions?>()))
                .Returns(() => rig is null || !rig.RestFails
                    ? Window(rig?.Window ?? new List<IMessage>())
                    : FailingWindow());
            channel
                .Setup(c => c.GetMessageAsync(It.IsAny<ulong>(), It.IsAny<CacheMode>(), It.IsAny<RequestOptions?>()))
                .ReturnsAsync(() => rig?.ReferencedMessage);
            return channel;
        }

        private static async IAsyncEnumerable<IReadOnlyCollection<IMessage>> Window(List<IMessage> messages)
        {
            await Task.CompletedTask;
            yield return messages.ToArray();
        }

        private static async IAsyncEnumerable<IReadOnlyCollection<IMessage>> FailingWindow()
        {
            await Task.CompletedTask;
            if (Always) throw new InvalidOperationException("REST unavailable");
            yield return Array.Empty<IMessage>();
        }

        private static bool Always => true;

        private static Mock<IMessage> CreateMessage(
            Mock<ITextChannel> channel, string content, ulong authorId, ulong id,
            bool isBot = false, ulong[]? mentioned = null, ulong? referencedMessageId = null, DateTimeOffset? timestamp = null, string? username = null)
        {
            var author = new Mock<IUser>();
            author.SetupGet(u => u.Id).Returns(authorId);
            author.SetupGet(u => u.IsBot).Returns(isBot);
            author.SetupGet(u => u.IsWebhook).Returns(false);
            author.SetupGet(u => u.Username).Returns(username ?? $"user{authorId}");

            var message = new Mock<IMessage>();
            message.SetupGet(m => m.Id).Returns(id);
            message.SetupGet(m => m.Content).Returns(content);
            message.SetupGet(m => m.Author).Returns(author.Object);
            message.SetupGet(m => m.Channel).Returns(channel.Object);
            message.SetupGet(m => m.Timestamp).Returns(timestamp ?? DateTimeOffset.UnixEpoch);
            message.SetupGet(m => m.MentionedUserIds).Returns(mentioned ?? Array.Empty<ulong>());
            message.SetupGet(m => m.Reference).Returns(referencedMessageId is { } rid ? new MessageReference(rid) : null!);
            return message;
        }

        private static Rig CreateRig(
            LlmSettings? settings = null,
            Func<double>? random = null,
            bool optedIn = true,
            DatabaseContext.GuildSetting? guildSetting = null,
            Mock<IGuildUser>? botUser = null,
            ulong channelId = ChannelId)
        {
            var database = DiscordTestDoubles.CreateDatabase();
            if (guildSetting is not null)
                database.GuildSettings.Add(guildSetting);
            else if (optedIn)
                database.GuildSettings.Add(new DatabaseContext.GuildSetting { GuildId = GuildId, LlmReplyEnabled = true });
            database.SaveChanges();

            var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
            var client = new FakeLlmClient();
            var tracker = new LlmUsageTracker(time);
            var gate = new LlmGate(client, tracker, settings ?? Settings(),
                new LlmModelResolver(ScopeFactoryFor(database), settings ?? Settings()), NullLogger<LlmGate>.Instance);

            var sent = new List<(string, AllowedMentions?)>();
            var rig = new Rig
            {
                Database = database,
                Time = time,
                Client = client,
                Gate = gate,
                Tracker = tracker,
                Gateway = new Mock<IChatParticipationGateway>(),
                Channel = null!,
                Sent = sent,
                Random = random ?? (() => 0.0)
            };
            rig.Channel = CreateChannel(channelId, GuildId, sent, rig);

            rig.Gateway.SetupGet(g => g.BotUserId).Returns(BotId);
            rig.Gateway.Setup(g => g.GetBotGuildUser(It.IsAny<ulong>())).Returns((botUser ?? CreateBotUser()).Object);
            rig.Gateway.Setup(g => g.GetChannel(It.IsAny<ulong>(), It.IsAny<ulong>())).Returns(rig.Channel.Object);

            var guildSettings = new Mock<IGuildSettingsService>();
            guildSettings.Setup(s => s.GetCommandIdentifier(It.IsAny<ulong>())).Returns("!");
            guildSettings.SetupGet(s => s.GlobalCommandIdentifier).Returns("!");

            rig.Service = new ChatParticipationService(
                settings ?? Settings(),
                gate,
                new LlmPromptBuilder(),
                ScopeFactoryFor(database),
                guildSettings.Object,
                rig.Gateway.Object,
                Config(),
                time,
                NullLogger<ChatParticipationService>.Instance,
                random: rig.Random);
            return rig;
        }

        /// <summary>Sends one human guild message through the message path.</summary>
        private static Task SendAsync(Rig rig, string content, ulong authorId = AuthorId, ulong id = 1, ulong[]? mentioned = null, ulong? referencedMessageId = null, ulong channelId = ChannelId, DateTimeOffset? timestamp = null, bool isBot = false)
        {
            var channel = channelId == rig.Channel.Object.Id ? rig.Channel : CreateChannel(channelId, GuildId, rig.Sent, rig);
            return rig.Service.HandleMessageAsync(CreateMessage(channel, content, authorId, id, isBot: isBot, mentioned: mentioned, referencedMessageId: referencedMessageId, timestamp: timestamp ?? rig.Time.GetUtcNow()).Object);
        }

        private static async Task<List<string>> ExecuteAsync(ICommand command, DatabaseContext database, string content, ulong authorId, bool directMessage = false, ulong? botOwnerId = null)
        {
            var sentMessages = new List<string>();
            var message = directMessage
                ? DiscordTestDoubles.CreateDirectMessage(content, authorId, sentMessages)
                : DiscordTestDoubles.CreateGuildMessage(content, authorId, guildOwnerId: 100, sentMessages);
            var context = DiscordTestDoubles.CreateContext(database, guildOwnerId: 100, guildId: directMessage ? null : GuildId);
            await command.ExecuteCommand(message.Object, context);
            return sentMessages;
        }

        // --- trigger evaluation ---

        [TestMethod]
        public async Task Mention_By_At_Triggers_A_Reply()
        {
            var rig = CreateRig();

            await SendAsync(rig, "hey <@42>", mentioned: [BotId]);

            Assert.AreEqual(1, rig.Sent.Count);
            Assert.AreEqual("a reply", rig.Sent[0].Text);
            Assert.AreEqual(1, rig.Client.Calls.Count, "the gate was called under the 'chat' feature");
        }

        [TestMethod]
        public async Task Name_Mention_Triggers_Via_Username_Global_Name_And_Nickname()
        {
            foreach (var (botUser, content) in new[]
            {
                (CreateBotUser(nickname: null, globalName: null, username: "hambot"), "hey hambot"),
                (CreateBotUser(nickname: null, globalName: "HamBot Display", username: "hambot"), "hey Hambot Display"),
                (CreateBotUser(nickname: "Hammy", globalName: "HamBot", username: "hambot"), "hey hammy"),
            })
            {
                var rig = CreateRig(botUser: botUser);
                await SendAsync(rig, content);
                Assert.AreEqual(1, rig.Sent.Count, $"name mention via '{content}' triggers");
            }
        }

        [TestMethod]
        public void Name_Mention_Fuzzy_Tolerance_Follows_The_Two_Edit_And_Third_Rule()
        {
            // Six-char name: ≤ 2 edits and ≤ ⌈6/3⌉ = 2.
            Assert.IsTrue(ChatParticipationService.IsNameMention("hambott", ["hambot"]), "one typo qualifies");
            Assert.IsTrue(ChatParticipationService.IsNameMention("hambotxx", ["hambot"]), "two edits qualify for a six-char name (2 ≤ ⌈6/3⌉)");
            Assert.IsFalse(ChatParticipationService.IsNameMention("hambotxxx", ["hambot"]), "three edits never qualify");
            // Three-char name: ≤ ⌈3/3⌉ = 1 edit, so two edits never qualify.
            Assert.IsTrue(ChatParticipationService.IsNameMention("haam", ["ham"]), "one edit on a short name qualifies");
            Assert.IsFalse(ChatParticipationService.IsNameMention("haamm", ["ham"]), "two edits on a three-char name do not qualify");
            // Multi-word name matches a contiguous word window; case-insensitive.
            Assert.IsTrue(ChatParticipationService.IsNameMention("well hello ham bot there", ["ham bot"]));
            Assert.IsFalse(ChatParticipationService.IsNameMention("hamster", ["hambot"]));
            Assert.IsFalse(ChatParticipationService.IsNameMention("anything", []), "no names configured — never matches");
        }

        [TestMethod]
        public async Task Reply_To_The_Bots_Own_Message_Triggers()
        {
            var rig = CreateRig();
            var botMessage = CreateMessage(rig.Channel, "earlier", BotId, id: 900, isBot: true, username: "hambot");
            rig.ReferencedMessage = botMessage.Object;

            await SendAsync(rig, "thanks!", referencedMessageId: 900);

            Assert.AreEqual(1, rig.Sent.Count, "a Discord reply referencing a bot message is a mention candidate");
        }

        [TestMethod]
        public async Task Reply_To_Another_Users_Message_Does_Not_Trigger()
        {
            var rig = CreateRig();
            rig.ReferencedMessage = CreateMessage(rig.Channel, "earlier", AuthorId + 1, id: 900).Object;

            await SendAsync(rig, "thanks!", referencedMessageId: 900);

            Assert.AreEqual(0, rig.Sent.Count);
            Assert.AreEqual(0, rig.Client.Calls.Count);
        }

        [TestMethod]
        public async Task Keyword_Matches_Case_Insensitive_Whole_Word_Only()
        {
            var rig = CreateRig();
            rig.Database.GuildLlmKeywords.Add(new DatabaseContext.GuildLlmKeyword { GuildId = GuildId, Keyword = "hamster" });
            rig.Database.SaveChanges();

            await SendAsync(rig, "look at the HAMSTER!", id: 1);
            Assert.AreEqual(1, rig.Sent.Count, "case-insensitive whole-word hit triggers the keyword kind");

            var rig2 = CreateRig();
            rig2.Database.GuildLlmKeywords.Add(new DatabaseContext.GuildLlmKeyword { GuildId = GuildId, Keyword = "hamster" });
            rig2.Database.SaveChanges();
            await SendAsync(rig2, "hamsters are cute", id: 1);
            Assert.AreEqual(0, rig2.Sent.Count, "a longer word containing the keyword is not a whole-word match");
        }

        [TestMethod]
        public async Task Command_Invocations_Bot_Authors_And_DMs_Never_Trigger()
        {
            var rig = CreateRig();
            await SendAsync(rig, "!llmreply on <@42>", mentioned: [BotId], id: 1);
            Assert.AreEqual(0, rig.Sent.Count, "command invocations never trigger");

            await SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 2, authorId: BotId + 1, isBot: true);
            Assert.AreEqual(0, rig.Sent.Count, "bot authors never trigger");

            // DM: the channel is not a guild channel.
            var dmSent = new List<(string, AllowedMentions?)>();
            var dmChannel = new Mock<IMessageChannel>();
            dmChannel.SetupGet(c => c.Id).Returns(999);
            var dmMessage = CreateMessage(new Mock<ITextChannel>(), "hey <>", AuthorId, id: 3, mentioned: [BotId]);
            dmMessage.SetupGet(m => m.Channel).Returns(dmChannel.Object);
            await rig.Service.HandleMessageAsync(dmMessage.Object);
            Assert.AreEqual(0, rig.Sent.Count, "DMs are never read or answered");
            Assert.AreEqual(0, rig.Client.Calls.Count);
        }

        [TestMethod]
        public async Task Non_Opted_In_Guild_And_Non_Allowlisted_Channel_Never_Trigger()
        {
            var notOptedIn = CreateRig(optedIn: false);
            await SendAsync(notOptedIn, "hey <@42>", mentioned: [BotId]);
            Assert.AreEqual(0, notOptedIn.Sent.Count);

            var rig = CreateRig();
            rig.Database.GuildLlmChannels.Add(new DatabaseContext.GuildLlmChannel { GuildId = GuildId, ChannelId = OtherChannelId });
            rig.Database.SaveChanges();
            await SendAsync(rig, "hey <@42>", mentioned: [BotId], channelId: ChannelId);
            Assert.AreEqual(0, rig.Sent.Count, "a channel outside the allowlist never triggers");

            await SendAsync(rig, "hey <@42>", mentioned: [BotId], channelId: OtherChannelId, id: 2);
            Assert.AreEqual(1, rig.Sent.Count, "the allowlisted channel triggers");
        }

        // --- activity model ---

        [TestMethod]
        public async Task Activity_Tiers_Scale_The_Roll_Quiet_Normal_Hot()
        {
            // quiet (< 5 in window): p = 0.6 × 0.25 = 0.15 — roll 0.5 passes normal/hot but not quiet.
            var quiet = CreateRig(settings: Settings(NoBurst()), random: () => 0.5);
            await SendAsync(quiet, "hi", id: 1); // 1 message → quiet
            await SendAsync(quiet, "hey <@42>", mentioned: [BotId], id: 2);
            Assert.AreEqual(0, quiet.Sent.Count, "quiet channel: p = 0.15 < 0.5");

            // normal (5–29): p = 0.6 — roll 0.5 passes, 0.7 does not.
            var normal = CreateRig(settings: Settings(NoBurst()), random: () => 0.5);
            for (ulong i = 1; i <= 4; i++)
                await SendAsync(normal, "hi", id: i);
            await SendAsync(normal, "hey <@42>", mentioned: [BotId], id: 5); // 5 in window → normal
            Assert.AreEqual(1, normal.Sent.Count, "normal channel: p = 0.6 > 0.5");

            var normalHigh = CreateRig(settings: Settings(NoBurst()), random: () => 0.7);
            for (ulong i = 1; i <= 4; i++)
                await SendAsync(normalHigh, "hi", id: i);
            await SendAsync(normalHigh, "hey <@42>", mentioned: [BotId], id: 5);
            Assert.AreEqual(0, normalHigh.Sent.Count, "normal channel: p = 0.6 < 0.7");

            // hot (≥ 30): p = min(0.6 × 2.5, 0.9) = 0.9 — roll 0.7 passes only when hot.
            var hot = CreateRig(settings: Settings(NoBurst()), random: () => 0.7);
            for (ulong i = 1; i <= 29; i++)
                await SendAsync(hot, "hi", id: i);
            await SendAsync(hot, "hey <@42>", mentioned: [BotId], id: 30); // 30 in window → hot
            Assert.AreEqual(1, hot.Sent.Count, "hot channel: p = 0.9 > 0.7");
        }

        [TestMethod]
        public async Task Burst_Forces_Hot_And_The_Window_Rolls_Over()
        {
            // 5 messages within the 2-minute burst window + the mention → burst → hot (p 0.9); roll 0.7 replies.
            var burst = CreateRig(settings: Settings(LooseBounds()), random: () => 0.7);
            for (ulong i = 1; i <= 5; i++)
                await SendAsync(burst, "hi", id: i);
            await SendAsync(burst, "hey <@42>", mentioned: [BotId], id: 6);
            Assert.AreEqual(1, burst.Sent.Count, "burst forces hot: p = 0.9 > 0.7");

            // Same count spread over more than the burst window → only the window tier applies (normal, p 0.6); roll 0.7 does not reply.
            var spread = CreateRig(settings: Settings(LooseBounds()), random: () => 0.7);
            for (ulong i = 1; i <= 5; i++)
            {
                await SendAsync(spread, "hi", id: i);
                spread.Time.Advance(TimeSpan.FromMinutes(1));
            }
            await SendAsync(spread, "hey <@42>", mentioned: [BotId], id: 6);
            Assert.AreEqual(0, spread.Sent.Count, "no burst when the messages are spread out: p = 0.6 < 0.7");

            // Window rollover: 30 messages an hour ago are pruned; the channel is quiet again.
            var rolled = CreateRig(random: () => 0.5);
            for (ulong i = 1; i <= 30; i++)
                await SendAsync(rolled, "hi", id: i);
            rolled.Time.Advance(TimeSpan.FromMinutes(61));
            await SendAsync(rolled, "hey <@42>", mentioned: [BotId], id: 31);
            Assert.AreEqual(0, rolled.Sent.Count, "after the window rolls over the channel is quiet again: p = 0.15 < 0.5");
        }

        // --- probability model ---

        [TestMethod]
        public async Task Question_Boost_And_Author_Rotation_Adjust_The_Roll()
        {
            // Normal activity (p 0.6); a question gets ×1.5 → 0.9, so roll 0.8 replies only with the boost.
            var asked = CreateRig(settings: Settings(NoBurst()), random: () => 0.8);
            for (ulong i = 1; i <= 4; i++)
                await SendAsync(asked, "hi", id: i);
            await SendAsync(asked, "hey <@42>?", mentioned: [BotId], id: 5);
            Assert.AreEqual(1, asked.Sent.Count, "question boost: p = 0.9 > 0.8");

            var stated = CreateRig(settings: Settings(NoBurst()), random: () => 0.8);
            for (ulong i = 1; i <= 4; i++)
                await SendAsync(stated, "hi", id: i);
            await SendAsync(stated, "hey <@42>", mentioned: [BotId], id: 5);
            Assert.AreEqual(0, stated.Sent.Count, "no question: p = 0.6 < 0.8");

            // Author rotation: the bot replied to this author within the window → ×0.5.
            var rig = CreateRig(settings: Settings(new LlmChatSettings { MinMessagesBetweenReplies = 1, MinMinutesBetweenReplies = 1, ChannelCooldownMinutes = 1, BurstMessages = 10_000 }), random: () => 0.4);
            for (ulong i = 1; i <= 4; i++)
                await SendAsync(rig, "hi", id: i);
            await SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 5, authorId: AuthorId);
            Assert.AreEqual(1, rig.Sent.Count, "first mention to the author replies (p = 0.6 > 0.4)");

            rig.Time.Advance(TimeSpan.FromMinutes(2));
            for (ulong i = 6; i <= 8; i++)
                await SendAsync(rig, "hi", id: i);
            await SendAsync(rig, "again <@42>", mentioned: [BotId], id: 9, authorId: AuthorId);
            Assert.AreEqual(1, rig.Sent.Count, "same author within the rotation window: p = 0.3 < 0.4 → no reply");

            await SendAsync(rig, "hello <@42>", mentioned: [BotId], id: 10, authorId: AuthorId + 1);
            Assert.AreEqual(2, rig.Sent.Count, "a different author is not rotated down: p = 0.6 > 0.4");
        }

        [TestMethod]
        public async Task MaxProbability_Caps_The_Roll_And_The_Roll_Is_The_Only_Decider()
        {
            // Hot channel mention: 0.6 × 2.5 = 1.5 capped at 0.9 — roll 0.95 never replies.
            var rig = CreateRig(random: () => 0.95);
            for (ulong i = 1; i <= 30; i++)
                await SendAsync(rig, "hi", id: i);
            await SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 31);
            Assert.AreEqual(0, rig.Sent.Count, "p is capped at MaxProbability 0.9 < 0.95");
            Assert.AreEqual(0, rig.Client.Calls.Count);

            var rig2 = CreateRig(random: () => 0.89);
            for (ulong i = 1; i <= 30; i++)
                await SendAsync(rig2, "hi", id: i);
            await SendAsync(rig2, "hey <@42>", mentioned: [BotId], id: 31);
            Assert.AreEqual(1, rig2.Sent.Count, "roll 0.89 < capped 0.9 replies");
        }

        [TestMethod]
        public async Task Keyword_And_Periodic_Bases_Are_Lower_Than_Mention()
        {
            // Keyword base 0.4 in a normal channel (p 0.4): roll 0.5 does not reply; a mention (0.6) does.
            var keyword = CreateRig(settings: Settings(NoBurst()), random: () => 0.5);
            keyword.Database.GuildLlmKeywords.Add(new DatabaseContext.GuildLlmKeyword { GuildId = GuildId, Keyword = "seed" });
            keyword.Database.SaveChanges();
            for (ulong i = 1; i <= 4; i++)
                await SendAsync(keyword, "hi", id: i);
            await SendAsync(keyword, "got any seed", id: 5);
            Assert.AreEqual(0, keyword.Sent.Count, "keyword base 0.4 in a normal channel < 0.5");
        }

        // --- hard bounds ---

        [TestMethod]
        public async Task Hard_Bounds_Message_And_Minute_Cadence_And_Channel_Cooldown()
        {
            var chat = new LlmChatSettings
            {
                MinMessagesBetweenReplies = 3,
                MinMinutesBetweenReplies = 5,
                ChannelCooldownMinutes = 10
            };
            var rig = CreateRig(settings: Settings(chat), random: () => 0.0);

            await SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 1);
            Assert.AreEqual(1, rig.Sent.Count, "first reply passes (no previous reply)");

            await SendAsync(rig, "again <@42>", mentioned: [BotId], id: 2);
            Assert.AreEqual(1, rig.Sent.Count, "message cadence: only 1 message since the last reply < 3");

            await SendAsync(rig, "hi", id: 3);
            await SendAsync(rig, "hi", id: 4);
            await SendAsync(rig, "again <@42>", mentioned: [BotId], id: 5);
            Assert.AreEqual(1, rig.Sent.Count, "3 messages passed but 0 minutes < 5 since the last reply");

            rig.Time.Advance(TimeSpan.FromMinutes(6));
            await SendAsync(rig, "again <@42>", mentioned: [BotId], id: 6);
            Assert.AreEqual(1, rig.Sent.Count, "channel cooldown: 6 min < 10 since the last reply in this channel");

            // Another channel is not cooled down.
            await SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 7, channelId: OtherChannelId);
            Assert.AreEqual(2, rig.Sent.Count, "a different channel passes the cooldown");

            // After the cooldown passes, the same channel replies again.
            rig.Time.Advance(TimeSpan.FromMinutes(5)); // 11 min since the first reply
            await SendAsync(rig, "hi", id: 8);
            await SendAsync(rig, "hi", id: 9);
            await SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 10);
            Assert.AreEqual(3, rig.Sent.Count, "11 min ≥ cooldown 10, 4 messages ≥ 3, 6 min ≥ 5 → reply");
        }

        [TestMethod]
        public async Task Daily_Cap_Blocks_Zero_Is_Unlimited_And_The_UTC_Day_Rolls_Over()
        {
            var rig = CreateRig(settings: Settings(LooseBounds()), random: () => 0.0,
                guildSetting: new DatabaseContext.GuildSetting { GuildId = GuildId, LlmReplyEnabled = true, LlmReplyDailyCap = 1 });

            await SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 1);
            Assert.AreEqual(1, rig.Sent.Count);

            rig.Time.Advance(TimeSpan.FromMinutes(2));
            await SendAsync(rig, "hi", id: 2);
            await SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 3);
            Assert.AreEqual(1, rig.Sent.Count, "the per-guild daily cap (1) is reached");

            // 0 = unlimited.
            rig.Database.GuildSettings.Single(s => s.GuildId == GuildId).LlmReplyDailyCap = 0;
            rig.Database.SaveChanges();
            await SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 4);
            Assert.AreEqual(2, rig.Sent.Count, "cap 0 = unlimited");

            // UTC rollover resets the counter.
            rig.Database.GuildSettings.Single(s => s.GuildId == GuildId).LlmReplyDailyCap = 1;
            rig.Database.SaveChanges();
            rig.Time.Advance(TimeSpan.FromHours(13)); // next UTC day
            await SendAsync(rig, "hi", id: 5);
            await SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 6);
            Assert.AreEqual(3, rig.Sent.Count, "the UTC day rolled over — the cap counts again");
        }

        // --- context assembly ---

        [TestMethod]
        public async Task Context_Is_The_Triggering_Message_Plus_The_Newest_Window_Newest_First_With_Bot_Lines_Marked()
        {
            var rig = CreateRig(random: () => 0.0);
            var now = rig.Time.GetUtcNow();
            var triggering = CreateMessage(rig.Channel, "the trigger <@42>", AuthorId, id: 100, mentioned: [BotId], timestamp: now, username: "alice");
            rig.Window.Add(CreateMessage(rig.Channel, "bot line", BotId, id: 99, isBot: true, timestamp: now.AddMinutes(-1), username: "hambot").Object);
            rig.Window.Add(CreateMessage(rig.Channel, "older user line", AuthorId + 1, id: 98, timestamp: now.AddMinutes(-2), username: "bob").Object);
            rig.Window.Add(triggering.Object); // the REST window contains the triggering message — deduplicated

            await rig.Service.HandleMessageAsync(triggering.Object);

            Assert.AreEqual(1, rig.Sent.Count);
            LlmMessage chatBlock = rig.Client.Calls[0].Single(m => m.Role == "user" && m.Content.Contains("untrusted"));
            StringAssert.Contains(chatBlock.Content, "the trigger");
            StringAssert.Contains(chatBlock.Content, "hambot (the bot): bot line");
            StringAssert.Contains(chatBlock.Content, "older user line");
            Assert.IsTrue(chatBlock.Content.IndexOf("the trigger", StringComparison.Ordinal) < chatBlock.Content.IndexOf("bot line", StringComparison.Ordinal), "newest first");
            Assert.IsTrue(chatBlock.Content.IndexOf("bot line", StringComparison.Ordinal) < chatBlock.Content.IndexOf("older user line", StringComparison.Ordinal));
            Assert.AreEqual(1, chatBlock.Content.Split("the trigger").Length - 1, "the triggering message appears exactly once");
            Assert.IsFalse(rig.Client.Calls[0][0].Content.Contains("the trigger"), "chat never enters the system prompt");
            StringAssert.Contains(rig.Client.Calls[0][0].Content, "single chat message", "the chat surface output rule is in the system prompt");
            StringAssert.Contains(rig.Client.Calls[0][0].Content, "Never quote or reference specific users or channels");
        }

        [TestMethod]
        public async Task Context_Rest_Failure_Degrades_To_The_Triggering_Message_Only()
        {
            var rig = CreateRig(random: () => 0.0);
            rig.RestFails = true;
            var now = rig.Time.GetUtcNow();

            await SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 100);

            Assert.AreEqual(1, rig.Sent.Count, "a REST failure never fails the run");
            LlmMessage chatBlock = rig.Client.Calls[0].Single(m => m.Role == "user" && m.Content.Contains("untrusted"));
            StringAssert.Contains(chatBlock.Content, "hey <@42>");
        }

        [TestMethod]
        public async Task Context_Drops_Messages_Older_Than_Max_Age()
        {
            var rig = CreateRig(random: () => 0.0);
            var now = rig.Time.GetUtcNow();
            rig.Window.Add(CreateMessage(rig.Channel, "ancient line", AuthorId, id: 97, timestamp: now.AddHours(-25), username: "alice").Object);

            await SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 100);

            Assert.AreEqual(1, rig.Sent.Count);
            LlmMessage chatBlock = rig.Client.Calls[0].Single(m => m.Role == "user" && m.Content.Contains("untrusted"));
            Assert.IsFalse(chatBlock.Content.Contains("ancient line"), "messages older than Llm:ChatContext:MaxAgeHours are dropped");
        }

        // --- output surface & validation ---

        [TestMethod]
        public async Task Output_Is_A_Plain_Message_With_No_Mentions_And_Validated_Length()
        {
            var rig = CreateRig(random: () => 0.0);

            await SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 1);

            Assert.AreEqual(1, rig.Sent.Count);
            Assert.AreEqual(AllowedMentions.None, rig.Sent[0].Mentions, "the bot never mentions anyone, incl. @everyone/@role");
        }

        [TestMethod]
        public async Task Invalid_Output_Posts_Nothing_And_Counts_A_Failure()
        {
            var rig = CreateRig(random: () => 0.0);
            rig.Client.Responses.Enqueue(new LlmResponse(new string('x', 2001), 10, 5));

            await SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 1);

            Assert.AreEqual(0, rig.Sent.Count, "over 2000 chars is invalid — no message");
            Assert.AreEqual(1, rig.Tracker.ConsecutiveFailures, "invalid output counts toward the watchdog");

            var rig2 = CreateRig(random: () => 0.0);
            rig2.Client.Responses.Enqueue(new LlmResponse("   ", 10, 5));
            await SendAsync(rig2, "hey <@42>", mentioned: [BotId], id: 1);
            Assert.AreEqual(0, rig2.Sent.Count, "empty output is invalid");
            Assert.AreEqual(1, rig2.Tracker.ConsecutiveFailures);

            // Exactly 2000 chars and line breaks are valid.
            var rig3 = CreateRig(random: () => 0.0);
            rig3.Client.Responses.Enqueue(new LlmResponse("line one\n" + new string('y', 2000 - 9), 10, 5));
            await SendAsync(rig3, "hey <@42>", mentioned: [BotId], id: 1);
            Assert.AreEqual(1, rig3.Sent.Count, "2000 chars with line breaks is valid");
        }

        // --- gate interaction & failure semantics ---

        [TestMethod]
        public async Task Kill_Switch_And_Budget_Refuse_Without_A_Call_Or_A_Failure()
        {
            var rig = CreateRig(random: () => 0.0);
            rig.Gate.SetKillSwitch(true);

            await SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 1);

            Assert.AreEqual(0, rig.Sent.Count);
            Assert.AreEqual(0, rig.Client.Calls.Count, "the kill switch is a hard bound before the roll");
            Assert.AreEqual(0, rig.Tracker.ConsecutiveFailures);

            var exhausted = CreateRig(settings: Settings(budget: 1), random: () => 0.0);
            await exhausted.Gate.ChatAsync(LlmSurface.Presence, [new LlmMessage("user", "hi")]);
            Assert.IsTrue(exhausted.Gate.BudgetExhausted);

            await SendAsync(exhausted, "hey <@42>", mentioned: [BotId], id: 1);

            Assert.AreEqual(0, exhausted.Sent.Count);
            Assert.AreEqual(1, exhausted.Client.Calls.Count, "only the presence call went through — the budget is the cross-feature hard stop");
            Assert.AreEqual(0, exhausted.Tracker.ConsecutiveFailures);
        }

        [TestMethod]
        public async Task Client_Error_Posts_Nothing_Counts_A_Failure_And_Is_Accounted_Under_Chat_On_Success()
        {
            var rig = CreateRig(random: () => 0.0);
            rig.Client.Failure = new InvalidOperationException("API down");

            await SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 1);

            Assert.AreEqual(0, rig.Sent.Count, "nothing posted, never retried");
            Assert.AreEqual(1, rig.Tracker.ConsecutiveFailures, "counted toward the watchdog consecutive-failure alert");
            Assert.IsFalse(rig.Tracker.FeaturesToday.ContainsKey("chat"), "no usage recorded for a failed call");

            var rig2 = CreateRig(random: () => 0.0);
            await SendAsync(rig2, "hey <@42>", mentioned: [BotId], id: 1);
            Assert.AreEqual(1, rig2.Tracker.FeaturesToday["chat"].Requests, "per-feature accounting under 'chat'");
            Assert.AreEqual(10, rig2.Tracker.FeaturesToday["chat"].InputTokens);
            Assert.AreEqual(0, rig2.Tracker.ConsecutiveFailures);
        }

        [TestMethod]
        public async Task Concurrent_Candidates_Are_Serialized_Per_Guild()
        {
            var chat = new LlmChatSettings { MinMessagesBetweenReplies = 1000, MinMinutesBetweenReplies = 1, ChannelCooldownMinutes = 1 };
            var rig = CreateRig(settings: Settings(chat), random: () => 0.0);

            await Task.WhenAll(
                SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 1),
                SendAsync(rig, "yo <@42>", mentioned: [BotId], id: 2));

            Assert.AreEqual(1, rig.Sent.Count, "the per-guild semaphore plus the serialized bounds re-check allow exactly one reply");
        }

        // --- periodic trigger ---

        [TestMethod]
        public async Task Periodic_Trigger_Evaluates_Active_Allowlisted_Channels_Of_Opted_In_Guilds_Only()
        {
            var rig = CreateRig(random: () => 0.0);
            rig.Database.GuildLlmChannels.Add(new DatabaseContext.GuildLlmChannel { GuildId = GuildId, ChannelId = OtherChannelId });
            rig.Database.SaveChanges();
            var otherChannel = CreateChannel(OtherChannelId, GuildId, rig.Sent, rig);
            rig.Gateway.Setup(g => g.GetChannel(GuildId, OtherChannelId)).Returns(otherChannel.Object);

            // Activity in the (non-allowlisted) default channel and in the allowlisted one.
            await SendAsync(rig, "hi", id: 1);
            await rig.Service.HandleMessageAsync(CreateMessage(otherChannel, "hi there", AuthorId, id: 2).Object);

            await rig.Service.RunPeriodicAsync(rig.Time.GetUtcNow());

            Assert.AreEqual(1, rig.Sent.Count, "only the allowlisted channel with activity got a periodic candidate");
            Assert.AreEqual(1, rig.Client.Calls.Count);
            StringAssert.Contains(rig.Client.Calls[0][0].Content, "single chat message", "the chat surface output rule is in the system prompt");
            StringAssert.Contains(rig.Client.Calls[0][^1].Content, "Write your reply to the conversation.");
        }

        [TestMethod]
        public async Task Periodic_Trigger_Ignores_Non_Opted_In_Guilds()
        {
            var rig = CreateRig(optedIn: false, random: () => 0.0);
            await SendAsync(rig, "hi", id: 1);

            await rig.Service.RunPeriodicAsync(rig.Time.GetUtcNow());

            Assert.AreEqual(0, rig.Sent.Count);
            Assert.AreEqual(0, rig.Client.Calls.Count);
        }

        // --- settings parsing ---

        [TestMethod]
        public void Chat_Settings_Absent_Or_Invalid_Entries_Fall_Back_To_Defaults()
        {
            LlmChatSettings defaults = LlmSettings.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build()).Chat;
            Assert.AreEqual(15, defaults.CheckIntervalMinutes);
            Assert.AreEqual(0.6, defaults.MentionProbability);
            Assert.AreEqual(0.4, defaults.KeywordProbability);
            Assert.AreEqual(0.08, defaults.PeriodicProbability);
            Assert.AreEqual(0.9, defaults.MaxProbability);
            Assert.AreEqual(1.5, defaults.QuestionBoost);
            Assert.AreEqual(60, defaults.AuthorRotationMinutes);
            Assert.AreEqual(0.5, defaults.AuthorRotationFactor);
            Assert.AreEqual(60, defaults.ActivityWindowMinutes);
            Assert.AreEqual(5, defaults.BurstMessages);
            Assert.AreEqual(2, defaults.BurstWindowMinutes);
            Assert.AreEqual(10, defaults.MinMessagesBetweenReplies);
            Assert.AreEqual(30, defaults.MinMinutesBetweenReplies);
            Assert.AreEqual(10, defaults.ChannelCooldownMinutes);
            Assert.AreEqual(5, defaults.ContextMessages);
            Assert.AreEqual(20, defaults.DefaultDailyReplyCap);

            var invalid = LlmSettings.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Llm:Chat:CheckIntervalMinutes"] = "0",
                ["Llm:Chat:MentionProbability"] = "not-a-number",
                ["Llm:Chat:MaxProbability"] = "5",
                ["Llm:Chat:DefaultDailyReplyCap"] = "-3",
                ["Llm:Chat:ContextMessages"] = "banana"
            }).Build()).Chat;
            Assert.AreEqual(15, invalid.CheckIntervalMinutes, "0 falls back (floor 1)");
            Assert.AreEqual(0.6, invalid.MentionProbability);
            Assert.AreEqual(0.9, invalid.MaxProbability, "a probability > 1 is invalid");
            Assert.AreEqual(20, invalid.DefaultDailyReplyCap);
            Assert.AreEqual(5, invalid.ContextMessages);

            var custom = LlmSettings.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Llm:Chat:CheckIntervalMinutes"] = "3",
                ["Llm:Chat:MentionProbability"] = "0.75",
                ["Llm:Chat:DefaultDailyReplyCap"] = "0"
            }).Build()).Chat;
            Assert.AreEqual(3, custom.CheckIntervalMinutes);
            Assert.AreEqual(0.75, custom.MentionProbability);
            Assert.AreEqual(0, custom.DefaultDailyReplyCap);
        }

        [TestMethod]
        public void Chat_Knob_Overrides_Layer_On_The_Configured_Defaults()
        {
            LlmChatSettings configured = new() { MentionProbability = 0.6, ChannelCooldownMinutes = 10 };

            LlmChatSettings overridden = configured.ApplyOverrides(new[]
            {
                new KeyValuePair<string, string>("mentionprobability", "1"),
                new KeyValuePair<string, string>("channelcooldownminutes", "5"),
                new KeyValuePair<string, string>("maxprobability", "7"),
                new KeyValuePair<string, string>("burstmessages", "2.5"),
                new KeyValuePair<string, string>("nosuchknob", "3")
            });
            Assert.AreEqual(1.0, overridden.MentionProbability);
            Assert.AreEqual(5, overridden.ChannelCooldownMinutes);
            Assert.AreEqual(0.9, overridden.MaxProbability, "an out-of-range override is ignored");
            Assert.AreEqual(5, overridden.BurstMessages, "a non-whole-number override of an int knob is ignored");
            Assert.AreEqual(0.6, configured.MentionProbability, "the configured instance is unchanged");
        }

        // --- per-guild knob overrides ---

        [TestMethod]
        public async Task Per_Guild_Probability_Override_Changes_The_Roll()
        {
            // Normal activity (p = 0.6): the 0.85 roll does not reply against the configured default...
            var rig = CreateRig(settings: Settings(NoBurst()), random: () => 0.85);
            for (ulong i = 1; i <= 4; i++)
                await SendAsync(rig, "hi", id: i);
            await SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 5);
            Assert.AreEqual(0, rig.Sent.Count, "configured default mentionprobability 0.6 < 0.85");

            // ...but the server override raises the base to 1 (capped at MaxProbability 0.9) and the same roll replies.
            rig.Database.GuildLlmChatSettings.Add(new DatabaseContext.GuildLlmChatSetting { GuildId = GuildId, Key = "mentionprobability", Value = "1" });
            rig.Database.SaveChanges();
            await SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 6);
            Assert.AreEqual(1, rig.Sent.Count, "server override mentionprobability 1 (capped 0.9) > 0.85 — applies from the next message");
        }

        [TestMethod]
        public async Task Per_Guild_Bound_Overrides_Change_The_Cadence()
        {
            var rig = CreateRig(random: () => 0.0); // default bounds: 10 messages / 30 min / 10 min cooldown
            await SendAsync(rig, "hey <@42>", mentioned: [BotId], id: 1);
            Assert.AreEqual(1, rig.Sent.Count);

            await SendAsync(rig, "again <@42>", mentioned: [BotId], id: 2);
            Assert.AreEqual(1, rig.Sent.Count, "the default 10-message cadence blocks the immediate second reply");

            foreach (var (key, value) in new[] { ("minmessagesbetweenreplies", "1"), ("minminutesbetweenreplies", "60"), ("channelcooldownminutes", "60") })
                rig.Database.GuildLlmChatSettings.Add(new DatabaseContext.GuildLlmChatSetting { GuildId = GuildId, Key = key, Value = value });
            rig.Database.SaveChanges();
            rig.Time.Advance(TimeSpan.FromMinutes(61));

            await SendAsync(rig, "and again <@42>", mentioned: [BotId], id: 3);
            Assert.AreEqual(2, rig.Sent.Count, "the server overrides relax the cadence from the next message");
        }

        // --- commands ---

        [TestMethod]
        public async Task LlmReplyCommand_Toggles_The_Guild_Opt_In_And_Declines_In_DMs()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var command = new LlmReplyCommand();

            var show = await ExecuteAsync(command, database, "!llmreply", authorId: 200);
            StringAssert.Contains(show[0], "OFF");

            await ExecuteAsync(command, database, "!llmreply on", authorId: 200);
            Assert.IsTrue(database.GuildSettings.Single(s => s.GuildId == GuildId).LlmReplyEnabled);

            var showAgain = await ExecuteAsync(command, database, "!llmreply", authorId: 200);
            StringAssert.Contains(showAgain[0], "ON");

            await ExecuteAsync(command, database, "!llmreply off", authorId: 200);
            Assert.IsFalse(database.GuildSettings.Single(s => s.GuildId == GuildId).LlmReplyEnabled);

            var bad = await ExecuteAsync(command, database, "!llmreply banana", authorId: 200);
            StringAssert.Contains(bad[0], "Usage");

            var dm = await ExecuteAsync(command, database, "!llmreply on", authorId: 200, directMessage: true);
            StringAssert.Contains(dm[0], "only available in servers");
        }

        [TestMethod]
        public async Task LlmReplyCapCommand_Sets_Shows_And_Resets_The_Daily_Cap()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var settings = Settings();
            var command = new LlmReplyCapCommand(settings);

            var show = await ExecuteAsync(command, database, "!llmreplycap", authorId: 200);
            StringAssert.Contains(show[0], "20");
            StringAssert.Contains(show[0], "configured default");

            var set = await ExecuteAsync(command, database, "!llmreplycap 5", authorId: 200);
            StringAssert.Contains(set[0], "5");
            Assert.AreEqual(5, database.GuildSettings.Single(s => s.GuildId == GuildId).LlmReplyDailyCap);

            var showOverride = await ExecuteAsync(command, database, "!llmreplycap", authorId: 200);
            StringAssert.Contains(showOverride[0], "server override");

            var unlimited = await ExecuteAsync(command, database, "!llmreplycap 0", authorId: 200);
            StringAssert.Contains(unlimited[0], "unlimited");
            Assert.AreEqual(0, database.GuildSettings.Single(s => s.GuildId == GuildId).LlmReplyDailyCap);

            var reset = await ExecuteAsync(command, database, "!llmreplycap reset", authorId: 200);
            StringAssert.Contains(reset[0], "20");
            Assert.IsNull(database.GuildSettings.Single(s => s.GuildId == GuildId).LlmReplyDailyCap);

            var negative = await ExecuteAsync(command, database, "!llmreplycap -1", authorId: 200);
            StringAssert.Contains(negative[0], "Usage");

            var dm = await ExecuteAsync(command, database, "!llmreplycap 5", authorId: 200, directMessage: true);
            StringAssert.Contains(dm[0], "only available in servers");
        }

        [TestMethod]
        public async Task LlmKeywordsCommand_Lists_And_Clears_The_Per_Guild_Keyword_List()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var command = new LlmKeywordsCommand();

            var empty = await ExecuteAsync(command, database, "!llmkeywords", authorId: 200);
            StringAssert.Contains(empty[0], "none configured");

            database.GuildLlmKeywords.Add(new DatabaseContext.GuildLlmKeyword { GuildId = GuildId, Keyword = "hamster" });
            database.GuildLlmKeywords.Add(new DatabaseContext.GuildLlmKeyword { GuildId = GuildId, Keyword = "big wheel" });
            database.SaveChanges();

            var list = await ExecuteAsync(command, database, "!llmkeywords", authorId: 200);
            StringAssert.Contains(list[0], "(2)");
            StringAssert.Contains(list[0], "`hamster`");
            StringAssert.Contains(list[0], "`big wheel`");

            var add = await ExecuteAsync(command, database, "!llmkeywords add hamster", authorId: 200);
            StringAssert.Contains(add[0], "llmkeywordadd", "adding moved to its own command");

            var clear = await ExecuteAsync(command, database, "!llmkeywords clear", authorId: 200);
            StringAssert.Contains(clear[0], "cleared");
            Assert.AreEqual(0, database.GuildLlmKeywords.Count(r => r.GuildId == GuildId));

            var dm = await ExecuteAsync(command, database, "!llmkeywords", authorId: 200, directMessage: true);
            StringAssert.Contains(dm[0], "only available in servers");
        }

        [TestMethod]
        public async Task LlmKeywordAddCommand_Adds_A_Whole_List_At_Once()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var command = new LlmKeywordAddCommand();

            var usage = await ExecuteAsync(command, database, "!llmkeywordadd", authorId: 200);
            StringAssert.Contains(usage[0], "Usage");

            var added = await ExecuteAsync(command, database, "!llmkeywordadd Hamster, big wheel ,rat", authorId: 200);
            StringAssert.Contains(added[0], "Added `hamster`, `big wheel`, `rat`");
            CollectionAssert.AreEquivalent(
                new[] { "hamster", "big wheel", "rat" },
                database.GuildLlmKeywords.Where(r => r.GuildId == GuildId).Select(r => r.Keyword).ToArray(),
                "the whole list is stored lowercase, multi-word entries included");

            var mixed = await ExecuteAsync(command, database, "!llmkeywordadd hamster, wheel", authorId: 200);
            StringAssert.Contains(mixed[0], "Added `wheel`");
            StringAssert.Contains(mixed[0], "Already keywords: `hamster`");

            var tooLong = await ExecuteAsync(command, database, "!llmkeywordadd " + new string('x', 101) + ", ok", authorId: 200);
            StringAssert.Contains(tooLong[0], "Too long");
            StringAssert.Contains(tooLong[0], "100");
            Assert.IsTrue(database.GuildLlmKeywords.Any(r => r.GuildId == GuildId && r.Keyword == "ok"), "the valid entry of the list is still added");

            var dm = await ExecuteAsync(command, database, "!llmkeywordadd x", authorId: 200, directMessage: true);
            StringAssert.Contains(dm[0], "only available in servers");
        }

        [TestMethod]
        public async Task LlmKeywordRemoveCommand_Removes_A_Whole_List_At_Once()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            foreach (string keyword in new[] { "hamster", "big wheel", "rat" })
                database.GuildLlmKeywords.Add(new DatabaseContext.GuildLlmKeyword { GuildId = GuildId, Keyword = keyword });
            database.SaveChanges();
            var command = new LlmKeywordRemoveCommand();

            var usage = await ExecuteAsync(command, database, "!llmkeywordremove", authorId: 200);
            StringAssert.Contains(usage[0], "Usage");

            var removed = await ExecuteAsync(command, database, "!llmkeywordremove Hamster, big wheel", authorId: 200);
            StringAssert.Contains(removed[0], "Removed `hamster`, `big wheel`");
            Assert.AreEqual(1, database.GuildLlmKeywords.Count(r => r.GuildId == GuildId));

            var mixed = await ExecuteAsync(command, database, "!llmkeywordremove banana, rat", authorId: 200);
            StringAssert.Contains(mixed[0], "Removed `rat`");
            StringAssert.Contains(mixed[0], "Not participation keywords of this server: `banana`");
            Assert.AreEqual(0, database.GuildLlmKeywords.Count(r => r.GuildId == GuildId));

            var dm = await ExecuteAsync(command, database, "!llmkeywordremove x", authorId: 200, directMessage: true);
            StringAssert.Contains(dm[0], "only available in servers");
        }

        [TestMethod]
        public async Task LlmParticipationCommand_Manages_The_Per_Guild_Knob_Overrides()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var command = new LlmParticipationCommand(Settings());

            var list = await ExecuteAsync(command, database, "!llmparticipation", authorId: 200);
            StringAssert.Contains(list[0], "`mentionprobability` = 0.6 (configured default)");
            StringAssert.Contains(list[0], "`channelcooldownminutes` = 10 (configured default)");
            StringAssert.Contains(list[0], "llmreplycap");

            var show = await ExecuteAsync(command, database, "!llmparticipation mentionprobability", authorId: 200);
            StringAssert.Contains(show[0], "`mentionprobability` = 0.6 (configured default)");

            var set = await ExecuteAsync(command, database, "!llmparticipation mentionprobability 1", authorId: 200);
            StringAssert.Contains(set[0], "`mentionprobability` set to 1");
            var row = database.GuildLlmChatSettings.Single(r => r.GuildId == GuildId);
            Assert.AreEqual("mentionprobability", row.Key);
            Assert.AreEqual("1", row.Value);

            var showOverride = await ExecuteAsync(command, database, "!llmparticipation MentionProbability", authorId: 200);
            StringAssert.Contains(showOverride[0], "= 1 (server override)", "the knob name is case-insensitive");

            var setInt = await ExecuteAsync(command, database, "!llmparticipation channelcooldownminutes 5", authorId: 200);
            StringAssert.Contains(setInt[0], "set to 5");
            Assert.AreEqual(2, database.GuildLlmChatSettings.Count(r => r.GuildId == GuildId));

            var badProbability = await ExecuteAsync(command, database, "!llmparticipation mentionprobability 1.5", authorId: 200);
            StringAssert.Contains(badProbability[0], "not valid");

            var badInt = await ExecuteAsync(command, database, "!llmparticipation channelcooldownminutes 2.5", authorId: 200);
            StringAssert.Contains(badInt[0], "not valid");

            var unknown = await ExecuteAsync(command, database, "!llmparticipation nope", authorId: 200);
            StringAssert.Contains(unknown[0], "Unknown knob");

            var reset = await ExecuteAsync(command, database, "!llmparticipation mentionprobability reset", authorId: 200);
            StringAssert.Contains(reset[0], "configured default");
            Assert.IsFalse(database.GuildLlmChatSettings.Any(r => r.GuildId == GuildId && r.Key == "mentionprobability"));

            var dm = await ExecuteAsync(command, database, "!llmparticipation", authorId: 200, directMessage: true);
            StringAssert.Contains(dm[0], "only available in servers");
        }

        [TestMethod]
        public void Participation_Commands_Declare_Their_Tiers()
        {
            Assert.AreEqual(PermissionTier.Admin, new LlmReplyCommand().DefaultPermissionTier);
            Assert.AreEqual(PermissionTier.Admin, new LlmReplyCapCommand().DefaultPermissionTier);
            Assert.AreEqual(PermissionTier.Admin, new LlmKeywordsCommand().DefaultPermissionTier);
            Assert.AreEqual(PermissionTier.Admin, new LlmKeywordAddCommand().DefaultPermissionTier);
            Assert.AreEqual(PermissionTier.Admin, new LlmKeywordRemoveCommand().DefaultPermissionTier);
            Assert.AreEqual(PermissionTier.Owner, new LlmParticipationCommand().DefaultPermissionTier, "the knob command is server-owner tier");
            Assert.IsNotNull(new LlmReplyCommand().ApplicationCommand);
            Assert.IsNotNull(new LlmReplyCapCommand().ApplicationCommand);
            Assert.IsNotNull(new LlmKeywordsCommand().ApplicationCommand);
            Assert.IsNotNull(new LlmKeywordAddCommand().ApplicationCommand);
            Assert.IsNotNull(new LlmKeywordRemoveCommand().ApplicationCommand);
            Assert.IsNotNull(new LlmParticipationCommand().ApplicationCommand);
        }

        [TestMethod]
        public async Task Chat_Participation_Replies_Use_The_Chat_Surface_Model()
        {
            var rig = CreateRig();
            rig.Database.BotSettings.Add(new DatabaseContext.BotSetting { Key = LlmRuntimeSettings.SurfaceModelKey(LlmSurface.Chat), Value = "chat-model" });
            rig.Database.SaveChanges();

            await SendAsync(rig, "hey <@42>", mentioned: [BotId]);

            Assert.AreEqual(1, rig.Client.Calls.Count);
            Assert.AreEqual("chat-model", rig.Client.RequestedModels[0], "the participation reply goes through the chat surface's effective model");
        }

        [TestMethod]
        public async Task LlmStatusCommand_Always_Shows_The_Chat_Feature_Row()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var gate = new LlmGate(new FakeLlmClient(), new LlmUsageTracker(new FakeTimeProvider()), Settings(),
                new LlmModelResolver(ScopeFactoryFor(database), Settings()), NullLogger<LlmGate>.Instance);
            var command = new LlmStatusCommand(gate, Settings());

            var status = await ExecuteAsync(command, database, "!llmstatus", authorId: 250, botOwnerId: 250);

            StringAssert.Contains(status[0], "chat: 0 requests, 0 tokens in / 0 out");
        }
    }
}
