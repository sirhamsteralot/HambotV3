using Discord;

using HambotV2.Commands;
using HambotV2.Commands.LlmCommands;
using HambotV2.Connections;
using HambotV2.Llm;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace BotTests
{
    [TestClass]
    public sealed class TestLlm
    {
        private const ulong GuildId = DiscordTestDoubles.DefaultGuildId;

        private sealed class FakeLlmClient : ILlmClient
        {
            public Queue<LlmResponse> Responses { get; } = new();
            public Exception? Failure { get; set; }
            public List<string> Models { get; } = new() { "mistral-small-latest", "mistral-large-latest" };
            public List<IReadOnlyList<LlmMessage>> Calls { get; } = new();
            public List<string> RequestedModels { get; } = new();
            public int ListCalls { get; private set; }

            public Task<LlmResponse> ChatAsync(IReadOnlyList<LlmMessage> messages, string model, CancellationToken cancellationToken = default)
            {
                Calls.Add(messages);
                RequestedModels.Add(model);
                if (Failure is not null)
                    throw Failure;
                return Task.FromResult(Responses.Count > 0
                    ? Responses.Dequeue()
                    : new LlmResponse("default reply", 10, 5));
            }

            public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken cancellationToken = default)
            {
                ListCalls++;
                if (Failure is not null)
                    throw Failure;
                return Task.FromResult<IReadOnlyList<string>>(Models);
            }
        }

        private static IConfiguration Config(Dictionary<string, string?> values)
        {
            return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        }

        private static LlmSettings ActiveSettings(int budget = 500, bool presence = true, bool bio = false, string? persona = null)
        {
            return new LlmSettings
            {
                ApiKey = "test-key",
                PresenceUpdatesEnabled = presence,
                BioUpdatesEnabled = bio,
                DailyRequestBudget = budget,
                Persona = persona
            };
        }

        private static (LlmGate gate, LlmUsageTracker tracker, FakeLlmClient client) CreateGate(LlmSettings settings, FakeLlmClient? client = null, FakeTimeProvider? time = null, DatabaseContext? database = null)
        {
            client ??= new FakeLlmClient();
            time ??= new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var tracker = new LlmUsageTracker(time);
            var resolver = new LlmModelResolver(ScopeFactoryFor(database ?? DiscordTestDoubles.CreateDatabase()), settings);
            var gate = new LlmGate(client, tracker, settings, resolver, NullLogger<LlmGate>.Instance);
            return (gate, tracker, client);
        }

        private static IServiceScopeFactory ScopeFactoryFor(DatabaseContext database)
        {
            var services = new ServiceCollection();
            // Singleton so a disposed scope (one per persona resolution) never disposes the shared test database.
            services.AddSingleton<IDatabaseContext>(database);
            return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        }

        private static Mock<IPresenceService> CreatePresence(PresenceActivity? current = null)
        {
            var presence = new Mock<IPresenceService>();
            presence.SetupGet(p => p.CurrentActivity).Returns(current);
            presence.Setup(p => p.ApplyActivityAsync(It.IsAny<ActivityType>(), It.IsAny<string>()))
                .ReturnsAsync(true);
            presence.Setup(p => p.ApplyBioAsync(It.IsAny<string>())).ReturnsAsync(true);
            return presence;
        }

        // --- settings parsing ---

        [TestMethod]
        public void Settings_Absent_Section_Uses_Defaults_And_Is_Inactive_Without_Key()
        {
            LlmSettings settings = LlmSettings.FromConfiguration(Config(new Dictionary<string, string?>()));

            Assert.IsNull(settings.ApiKey);
            Assert.IsFalse(settings.Active);
            Assert.AreEqual(LlmSettings.DefaultModel, settings.Model);
            Assert.AreEqual(60, settings.PresenceUpdatesIntervalMinutes);
            Assert.AreEqual(60, settings.BioUpdatesIntervalMinutes);
            Assert.AreEqual(20, settings.ChatContextMaxMessages);
            Assert.AreEqual(4000, settings.ChatContextMaxCharacters);
            Assert.AreEqual(24, settings.ChatContextMaxAgeHours);
            Assert.AreEqual(500, settings.DailyRequestBudget);
            Assert.IsFalse(settings.PresenceUpdatesEnabled);
            Assert.IsFalse(settings.BioUpdatesEnabled);
        }

        [TestMethod]
        public void Settings_Bio_Interval_Parses_Valid_And_Rejects_Invalid_Values()
        {
            LlmSettings settings = LlmSettings.FromConfiguration(Config(new Dictionary<string, string?>
            {
                ["Llm:BioUpdates:IntervalMinutes"] = "15"
            }));
            Assert.AreEqual(15, settings.BioUpdatesIntervalMinutes);

            LlmSettings fallback = LlmSettings.FromConfiguration(Config(new Dictionary<string, string?>
            {
                ["Llm:BioUpdates:IntervalMinutes"] = "0"
            }));
            Assert.AreEqual(60, fallback.BioUpdatesIntervalMinutes, "zero/negative falls back to the default");
        }

        [TestMethod]
        public void Settings_Invalid_Entries_Fall_Back_To_Defaults_Zero_Budget_Disables()
        {
            LlmSettings settings = LlmSettings.FromConfiguration(Config(new Dictionary<string, string?>
            {
                ["Llm:ApiKey"] = "key",
                ["Llm:PresenceUpdates:IntervalMinutes"] = "-5",
                ["Llm:BioUpdates:IntervalMinutes"] = "not-a-number",
                ["Llm:ChatContext:MaxMessages"] = "not-a-number",
                ["Llm:ChatContext:MaxAgeHours"] = "not-a-number",
                ["Llm:DailyRequestBudget"] = "0",
                ["Llm:PresenceUpdates:Enabled"] = "true"
            }));

            Assert.AreEqual(60, settings.PresenceUpdatesIntervalMinutes);
            Assert.AreEqual(60, settings.BioUpdatesIntervalMinutes);
            Assert.AreEqual(20, settings.ChatContextMaxMessages);
            Assert.AreEqual(24, settings.ChatContextMaxAgeHours, "invalid max age falls back to the default");
            Assert.AreEqual(0, settings.DailyRequestBudget);
            Assert.IsFalse(settings.Active, "a zero budget disables the feature set like an absent key");
            Assert.IsTrue(settings.PresenceUpdatesEnabled);
        }

        // --- output validation ---

        [TestMethod]
        public void Presence_Validation_Accepts_Single_Line_Up_To_128_And_Rejects_The_Rest()
        {
            Assert.IsTrue(LlmOutputValidator.TryValidatePresence(new string('x', 128), out _));
            Assert.IsFalse(LlmOutputValidator.TryValidatePresence(new string('x', 129), out _));
            Assert.IsFalse(LlmOutputValidator.TryValidatePresence("two\nlines", out _));
            Assert.IsFalse(LlmOutputValidator.TryValidatePresence("   ", out _));
            Assert.IsFalse(LlmOutputValidator.TryValidatePresence(null, out _));
        }

        [TestMethod]
        public void Bio_Validation_Accepts_Up_To_190_With_Line_Breaks_And_Rejects_Empty_Or_Longer()
        {
            Assert.IsTrue(LlmOutputValidator.TryValidateBio(new string('x', 190), out _));
            Assert.IsTrue(LlmOutputValidator.TryValidateBio("line one\nline two", out _));
            Assert.IsFalse(LlmOutputValidator.TryValidateBio(new string('x', 191), out _));
            Assert.IsFalse(LlmOutputValidator.TryValidateBio("", out _));
        }

        // --- prompt building ---

        [TestMethod]
        public void Prompt_System_Carries_Persona_Identity_Time_And_Output_Rule()
        {
            var builder = new LlmPromptBuilder();
            var input = new LlmPromptInput("PERSONA-X", "HamBot", "1.2.3+abc1234",
                new DateTimeOffset(2026, 5, 4, 12, 30, 0, TimeSpan.Zero), null, LlmSurface.Presence);

            IReadOnlyList<LlmMessage> messages = builder.Build(input);

            Assert.AreEqual("system", messages[0].Role);
            StringAssert.Contains(messages[0].Content, "PERSONA-X");
            StringAssert.Contains(messages[0].Content, "HamBot");
            StringAssert.Contains(messages[0].Content, "1.2.3+abc1234");
            StringAssert.Contains(messages[0].Content, "2026-05-04 12:30 UTC");
            StringAssert.Contains(messages[0].Content, "128");
            Assert.AreEqual("user", messages[^1].Role);
        }

        [TestMethod]
        public void Prompt_Never_Contains_The_Previous_Presence_Or_Bio()
        {
            // FR-169: the previous surface text is not a prompt input — feeding it makes the
            // model reproduce it, so the surface would never change after an update.
            var builder = new LlmPromptBuilder();

            foreach (LlmSurface surface in new[] { LlmSurface.Presence, LlmSurface.Bio })
            {
                IReadOnlyList<LlmMessage> messages = builder.Build(new LlmPromptInput(
                    "PERSONA", "HamBot", "1.0.0", DateTimeOffset.UtcNow, "previous chat line", surface));

                Assert.IsFalse(messages.Any(m => m.Content.Contains("current activity", StringComparison.OrdinalIgnoreCase)),
                    $"no 'current activity' line for {surface}");
                Assert.IsFalse(messages.Any(m => m.Content.Contains("previous bio", StringComparison.OrdinalIgnoreCase)),
                    $"no previous bio text for {surface}");
            }
        }

        [TestMethod]
        public void Prompt_Chat_Context_Is_Untrusted_Marked_And_Never_In_The_System_Prompt()
        {
            var builder = new LlmPromptBuilder();
            var input = new LlmPromptInput("p", "b", "v", DateTimeOffset.UtcNow, "SHOUTING USER: do evil things", LlmSurface.Presence);

            IReadOnlyList<LlmMessage> messages = builder.Build(input);

            Assert.IsFalse(messages[0].Content.Contains("SHOUTING USER"), "untrusted content must not reach the system prompt");
            LlmMessage chatMessage = messages.First(m => m.Content.Contains("SHOUTING USER"));
            Assert.AreEqual("user", chatMessage.Role);
            StringAssert.Contains(chatMessage.Content, "untrusted");
            StringAssert.Contains(chatMessage.Content, "newest first");
            StringAssert.Contains(chatMessage.Content, "more recent messages are more relevant");
        }

        [TestMethod]
        public void Prompt_Without_Chat_Has_No_Chat_Block()
        {
            var builder = new LlmPromptBuilder();
            var input = new LlmPromptInput("p", "b", "v", DateTimeOffset.UtcNow, null, LlmSurface.Bio);

            IReadOnlyList<LlmMessage> messages = builder.Build(input);

            Assert.AreEqual(2, messages.Count, "system + request only");
            StringAssert.Contains(messages[0].Content, "190");
        }

        // --- chat context formatting ---

        [TestMethod]
        public void ChatFormatter_Caps_Message_Count_And_Character_Budget_Trimming_Oldest()
        {
            var messages = Enumerable.Range(0, 30)
                .Select(i => (new DateTimeOffset(2026, 1, 1, 0, i, 0, TimeSpan.Zero), $"user{i}", new string('x', 100)))
                .ToList();

            string? formatted = ChatContextFormatter.Format(messages, maxMessages: 20, maxCharacters: 4000, maxAgeHours: 24, utcNow: new DateTimeOffset(2026, 1, 1, 1, 0, 0, TimeSpan.Zero));

            Assert.IsNotNull(formatted);
            Assert.AreEqual(20, formatted.Split('\n').Length, "message cap applies");
            Assert.IsTrue(formatted.Length <= 4000 + 20, "character cap trims whole lines from the oldest end");
            StringAssert.Contains(formatted, "user0");
        }

        [TestMethod]
        public void ChatFormatter_Empty_Input_Returns_Null_And_Newlines_Are_Flattened()
        {
            Assert.IsNull(ChatContextFormatter.Format(Array.Empty<(DateTimeOffset At, string Author, string Text)>(), 20, 4000, 24, new DateTimeOffset(2026, 1, 1, 1, 0, 0, TimeSpan.Zero)));

            string? formatted = ChatContextFormatter.Format(
                [(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), "u", "line one\nline two")], 20, 4000, 24, new DateTimeOffset(2026, 1, 1, 1, 0, 0, TimeSpan.Zero));
            Assert.IsNotNull(formatted);
            Assert.IsFalse(formatted.Contains('\n') && formatted.Split('\n').Length > 1 && formatted.Contains("line one\n"), "message text newlines are flattened");
            StringAssert.Contains(formatted, "line one line two");
        }

        [TestMethod]
        public void ChatFormatter_Drops_Messages_Older_Than_Max_Age_Before_The_Caps()
        {
            var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
            var messages = new List<(DateTimeOffset At, string Author, string Text)>
            {
                (now - TimeSpan.FromHours(25), "old", "stale message"),      // older than 24 h: dropped
                (now - TimeSpan.FromHours(24), "edge", "exactly 24 h old"),   // boundary: kept
                (now - TimeSpan.FromHours(1), "new", "fresh message"),
            };

            string? formatted = ChatContextFormatter.Format(messages, maxMessages: 20, maxCharacters: 4000, maxAgeHours: 24, utcNow: now);

            Assert.IsNotNull(formatted);
            StringAssert.Contains(formatted, "fresh message");
            StringAssert.Contains(formatted, "exactly 24 h old");
            Assert.IsFalse(formatted.Contains("stale message"), "messages older than the max age never appear");
            Assert.AreEqual(2, formatted.Split('\n').Length);
        }

        [TestMethod]
        public void ChatFormatter_Age_Cutoff_Respects_The_Configured_Max_Age()
        {
            var now = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
            var messages = new List<(DateTimeOffset At, string Author, string Text)>
            {
                (now - TimeSpan.FromHours(3), "u", "three hours old"),
                (now - TimeSpan.FromHours(10), "u", "ten hours old"),
            };

            string? formatted = ChatContextFormatter.Format(messages, maxMessages: 20, maxCharacters: 4000, maxAgeHours: 5, utcNow: now);

            Assert.IsNotNull(formatted);
            StringAssert.Contains(formatted, "three hours old");
            Assert.IsFalse(formatted.Contains("ten hours old"), "the configured max age (5 h) applies");
        }

        // --- usage tracker ---

        [TestMethod]
        public void UsageTracker_Records_Per_Feature_And_Rolls_Over_On_Utc_Day_Change()
        {
            var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 23, 59, 0, TimeSpan.Zero));
            var tracker = new LlmUsageTracker(time);

            tracker.Record("presence", 100, 50);
            tracker.RecordFailure();
            tracker.RecordFailure();

            Assert.AreEqual(1, tracker.RequestsToday);
            Assert.AreEqual(2, tracker.ConsecutiveFailures);
            Assert.AreEqual(1, tracker.FeaturesToday["presence"].Requests);
            Assert.AreEqual(100, tracker.FeaturesToday["presence"].InputTokens);

            time.Advance(TimeSpan.FromMinutes(2));

            Assert.AreEqual(0, tracker.RequestsToday, "counters reset on UTC-day rollover");
            Assert.AreEqual(0, tracker.ConsecutiveFailures);
            Assert.AreEqual(0, tracker.FeaturesToday.Count);
        }

        [TestMethod]
        public void UsageTracker_Success_Resets_Consecutive_Failures()
        {
            var tracker = new LlmUsageTracker(new FakeTimeProvider());
            tracker.RecordFailure();
            tracker.RecordFailure();
            tracker.RecordSuccess();
            Assert.AreEqual(0, tracker.ConsecutiveFailures);
        }

        // --- gate ---

        [TestMethod]
        public async Task Gate_Without_Client_Is_Inactive_And_Blocks_Calls()
        {
            var (gate, _, _) = CreateGate(ActiveSettings(), client: null!);
            // null client simulates "no API key configured"
            var gateWithoutClient = new LlmGate(null, new LlmUsageTracker(new FakeTimeProvider()), ActiveSettings(),
                new LlmModelResolver(ScopeFactoryFor(DiscordTestDoubles.CreateDatabase()), ActiveSettings()), NullLogger<LlmGate>.Instance);

            Assert.IsFalse(gateWithoutClient.IsConfigured);
            Assert.IsNull(await gateWithoutClient.ChatAsync(LlmSurface.Presence, [new LlmMessage("user", "hi")]));
            Assert.IsFalse(gate.IsConfigured == false, "sanity: fake client present means configured");
            Assert.IsTrue(gate.IsConfigured);
        }

        [TestMethod]
        public void Gate_Resolves_From_Di_Without_A_Registered_Client()
        {
            // Mirrors Program.cs: ILlmClient is registered only when an API key is configured.
            // With no key the gate must still activate (null client => inactive) instead of
            // crashing host startup with an unresolvable ILlmClient.
            LlmSettings settings = LlmSettings.FromConfiguration(Config(new Dictionary<string, string?>()));
            var services = new ServiceCollection();
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton(settings);
            services.AddSingleton<ILlmUsageTracker, LlmUsageTracker>();
            services.AddSingleton<ILogger<LlmGate>>(NullLogger<LlmGate>.Instance);
            services.AddSingleton<IDatabaseContext>(DiscordTestDoubles.CreateDatabase());
            services.AddSingleton<ILlmModelResolver, LlmModelResolver>();
            services.AddSingleton<ILlmGate>(serviceProvider => new LlmGate(
                serviceProvider.GetService<ILlmClient>(),
                serviceProvider.GetRequiredService<ILlmUsageTracker>(),
                settings,
                serviceProvider.GetRequiredService<ILlmModelResolver>(),
                serviceProvider.GetRequiredService<ILogger<LlmGate>>()));

            using var provider = services.BuildServiceProvider();
            ILlmGate gate = provider.GetRequiredService<ILlmGate>();

            Assert.IsFalse(gate.IsConfigured);
        }

        [TestMethod]
        public async Task Gate_KillSwitch_Blocks_Calls_Until_Cleared()
        {
            var (gate, _, client) = CreateGate(ActiveSettings());

            gate.SetKillSwitch(true);
            Assert.IsNull(await gate.ChatAsync(LlmSurface.Presence, [new LlmMessage("user", "hi")]));
            Assert.AreEqual(0, client.Calls.Count);

            gate.SetKillSwitch(false);
            Assert.IsNotNull(await gate.ChatAsync(LlmSurface.Presence, [new LlmMessage("user", "hi")]));
            Assert.AreEqual(1, client.Calls.Count);
        }

        [TestMethod]
        public async Task Gate_Daily_Budget_Hard_Stops_For_The_Rest_Of_The_Utc_Day()
        {
            var time = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
            var (gate, tracker, client) = CreateGate(ActiveSettings(budget: 2), time: time);

            Assert.IsNotNull(await gate.ChatAsync(LlmSurface.Presence, [new LlmMessage("user", "hi")]));
            Assert.IsNotNull(await gate.ChatAsync(LlmSurface.Bio, [new LlmMessage("user", "hi")]));
            Assert.IsTrue(gate.BudgetExhausted);
            Assert.IsNull(await gate.ChatAsync(LlmSurface.Presence, [new LlmMessage("user", "hi")]), "third call is blocked");
            Assert.AreEqual(2, client.Calls.Count);
            Assert.AreEqual(2, tracker.RequestsToday);

            time.Advance(TimeSpan.FromHours(13)); // next UTC day
            Assert.IsFalse(gate.BudgetExhausted, "budget resets on UTC-day rollover");
            Assert.IsNotNull(await gate.ChatAsync(LlmSurface.Presence, [new LlmMessage("user", "hi")]));
        }

        [TestMethod]
        public async Task Gate_Success_Accounts_Usage_And_Clears_Failures_Failure_Returns_Null_And_Counts()
        {
            var (gate, tracker, client) = CreateGate(ActiveSettings());
            client.Responses.Enqueue(new LlmResponse("ok", 42, 7));

            LlmResponse? response = await gate.ChatAsync(LlmSurface.Presence, [new LlmMessage("user", "hi")]);

            Assert.AreEqual("ok", response?.Content);
            Assert.AreEqual(1, tracker.FeaturesToday["presence"].Requests);
            Assert.AreEqual(42, tracker.FeaturesToday["presence"].InputTokens);
            Assert.AreEqual(7, tracker.FeaturesToday["presence"].OutputTokens);
            Assert.AreEqual(0, tracker.ConsecutiveFailures);

            client.Failure = new LlmClientException("API down");
            Assert.IsNull(await gate.ChatAsync(LlmSurface.Presence, [new LlmMessage("user", "hi")]), "a failed call returns null instead of throwing");
            Assert.AreEqual(1, tracker.ConsecutiveFailures);

            gate.RecordInvalidOutput();
            Assert.AreEqual(2, tracker.ConsecutiveFailures, "invalid output counts like a failure");
        }

        // --- persona resolution ---

        [TestMethod]
        public void Persona_Resolution_Chain_Guild_Then_Global_Then_Config_Then_Seed()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var settings = ActiveSettings(persona: "CONFIG-PERSONA");

            Assert.AreEqual(LlmPersona.DefaultSeed, LlmPersona.ResolveEffective(database, null, ActiveSettings(persona: null)), "shipped seed is the last fallback");
            Assert.AreEqual("CONFIG-PERSONA", LlmPersona.ResolveEffective(database, null, settings));

            database.BotSettings.Add(new DatabaseContext.BotSetting { Key = LlmPersona.GlobalOverrideKey, Value = "GLOBAL-OVERRIDE" });
            database.SaveChanges();
            Assert.AreEqual("GLOBAL-OVERRIDE", LlmPersona.ResolveEffective(database, null, settings));

            database.GuildSettings.Add(new DatabaseContext.GuildSetting { GuildId = GuildId, Persona = "GUILD-OVERRIDE" });
            database.SaveChanges();
            Assert.AreEqual("GUILD-OVERRIDE", LlmPersona.ResolveEffective(database, GuildId, settings), "guild override wins for guild-scoped runs");
            Assert.AreEqual("GLOBAL-OVERRIDE", LlmPersona.ResolveEffective(database, null, settings), "global runs skip the guild layer");

            (string persona, string layer) = LlmPersona.ResolveGlobalWithLayer(database, settings);
            Assert.AreEqual("GLOBAL-OVERRIDE", persona);
            StringAssert.Contains(layer, "runtime override");
        }

        // --- presence/bio update loop ---

        private static PresenceUpdateService CreateService(LlmSettings settings, ILlmGate gate, Mock<IPresenceService> presence, DatabaseContext database, IChatContextCollector? chat = null)
        {
            return new PresenceUpdateService(
                settings,
                gate,
                new LlmPromptBuilder(),
                presence.Object,
                ScopeFactoryFor(database),
                Config(new Dictionary<string, string?> { ["BotConfiguration:BotName"] = "HamBot" }),
                new FakeTimeProvider(),
                NullLogger<PresenceUpdateService>.Instance,
                chat);
        }

        [TestMethod]
        public async Task Tick_Applies_Validated_Presence_Through_The_Presence_Service()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var (gate, _, client) = CreateGate(ActiveSettings());
            client.Responses.Enqueue(new LlmResponse("hoarding seeds", 10, 5));
            var presence = CreatePresence(new PresenceActivity(ActivityType.Watching, "old text"));
            var service = CreateService(ActiveSettings(), gate, presence, database);

            await service.RunTickAsync();

            presence.Verify(p => p.ApplyActivityAsync(ActivityType.Watching, "hoarding seeds"), Times.Once,
                "the current activity type is preserved");
            Assert.AreEqual(1, client.Calls.Count);
            StringAssert.Contains(client.Calls[0][0].Content, LlmPersona.DefaultSeed, "prompt carries the shipped persona by default");
            Assert.IsFalse(client.Calls[0].Any(m => m.Content.Contains("old text")),
                "the previous activity text is never sent to the model (FR-169) — only its type is reused");
        }

        [TestMethod]
        public async Task Tick_Uses_The_Global_Persona_Override_In_The_Prompt()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            database.BotSettings.Add(new DatabaseContext.BotSetting { Key = LlmPersona.GlobalOverrideKey, Value = "OVERRIDE-PERSONA" });
            database.SaveChanges();
            var (gate, _, client) = CreateGate(ActiveSettings());
            client.Responses.Enqueue(new LlmResponse("ok", 1, 1));
            var service = CreateService(ActiveSettings(), gate, CreatePresence(), database);

            await service.RunTickAsync();

            StringAssert.Contains(client.Calls[0][0].Content, "OVERRIDE-PERSONA");
        }

        [TestMethod]
        public async Task Tick_Invalid_Output_Keeps_Current_State_And_Counts_A_Failure()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var (gate, tracker, client) = CreateGate(ActiveSettings());
            client.Responses.Enqueue(new LlmResponse("two\nlines", 1, 1));
            var presence = CreatePresence();
            var service = CreateService(ActiveSettings(), gate, presence, database);

            await service.RunTickAsync();

            presence.Verify(p => p.ApplyActivityAsync(It.IsAny<ActivityType>(), It.IsAny<string>()), Times.Never);
            Assert.AreEqual(1, tracker.ConsecutiveFailures);
        }

        [TestMethod]
        public async Task Tick_When_Kill_Switch_On_Does_Not_Call_The_Model()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var (gate, _, client) = CreateGate(ActiveSettings());
            gate.SetKillSwitch(true);
            var presence = CreatePresence();
            var service = CreateService(ActiveSettings(), gate, presence, database);

            await service.RunTickAsync();

            Assert.AreEqual(0, client.Calls.Count);
            presence.Verify(p => p.ApplyActivityAsync(It.IsAny<ActivityType>(), It.IsAny<string>()), Times.Never);
        }

        [TestMethod]
        public async Task Tick_With_Bio_Enabled_Applies_Bio_In_The_Same_Pass()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var (gate, _, client) = CreateGate(ActiveSettings(bio: true));
            client.Responses.Enqueue(new LlmResponse("activity text", 1, 1));
            client.Responses.Enqueue(new LlmResponse("a fine bio", 1, 1));
            var presence = CreatePresence();
            var service = CreateService(ActiveSettings(bio: true), gate, presence, database);

            await service.RunTickAsync();

            presence.Verify(p => p.ApplyActivityAsync(It.IsAny<ActivityType>(), "activity text"), Times.Once);
            presence.Verify(p => p.ApplyBioAsync("a fine bio"), Times.Once);
            Assert.AreEqual(2, client.Calls.Count);
        }

        [TestMethod]
        public async Task Update_In_An_Opted_In_Guild_Includes_Only_That_Guilds_Chat()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            database.GuildSettings.Add(new DatabaseContext.GuildSetting { GuildId = GuildId, LlmIncludeChat = true });
            database.SaveChanges();
            var (gate, _, client) = CreateGate(ActiveSettings());
            client.Responses.Enqueue(new LlmResponse("ok", 1, 1));
            var chat = new Mock<IChatContextCollector>();
            chat.Setup(c => c.CollectAsync(It.Is<IReadOnlyDictionary<ulong, IReadOnlyCollection<ulong>>>(d => d.Count == 1 && d.ContainsKey(GuildId)), 20, 4000, It.IsAny<CancellationToken>()))
                .ReturnsAsync("[2026-01-01 10:00 UTC] user: hello");
            var service = CreateService(ActiveSettings(), gate, CreatePresence(), database, chat.Object);

            LlmUpdateOutcome outcome = await service.UpdateAsync(LlmSurface.Presence, GuildId);

            Assert.AreEqual(LlmUpdateOutcome.Applied, outcome);
            chat.Verify(c => c.CollectAsync(It.Is<IReadOnlyDictionary<ulong, IReadOnlyCollection<ulong>>>(d => d.Count == 1 && d.ContainsKey(GuildId)), 20, 4000, It.IsAny<CancellationToken>()), Times.Once);
            StringAssert.Contains(client.Calls[0][1].Content, "hello", "chat context rides as a data-marked user message");
            StringAssert.Contains(client.Calls[0][1].Content, "untrusted");
            Assert.IsFalse(client.Calls[0][0].Content.Contains("hello"), "chat never enters the system prompt");
        }

        [TestMethod]
        public async Task Update_In_A_Guild_Without_Opt_In_Reads_No_Chat()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var (gate, _, client) = CreateGate(ActiveSettings());
            client.Responses.Enqueue(new LlmResponse("ok", 1, 1));
            var chat = new Mock<IChatContextCollector>();
            var service = CreateService(ActiveSettings(), gate, CreatePresence(), database, chat.Object);

            LlmUpdateOutcome outcome = await service.UpdateAsync(LlmSurface.Presence, GuildId);

            Assert.AreEqual(LlmUpdateOutcome.Applied, outcome);
            chat.Verify(c => c.CollectAsync(It.IsAny<IReadOnlyDictionary<ulong, IReadOnlyCollection<ulong>>>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
            Assert.IsFalse(client.Calls[0][1].Content.Contains("untrusted"), "no chat block without the guild opt-in");
        }

        [TestMethod]
        public async Task Update_Without_A_Guild_Reads_No_Chat()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            database.GuildSettings.Add(new DatabaseContext.GuildSetting { GuildId = GuildId, LlmIncludeChat = true });
            database.SaveChanges();
            var (gate, _, client) = CreateGate(ActiveSettings());
            client.Responses.Enqueue(new LlmResponse("ok", 1, 1));
            var chat = new Mock<IChatContextCollector>();
            var service = CreateService(ActiveSettings(), gate, CreatePresence(), database, chat.Object);

            // DM-style manual trigger: no guild, so no chat even though a guild opted in.
            LlmUpdateOutcome outcome = await service.UpdateAsync(LlmSurface.Presence);

            Assert.AreEqual(LlmUpdateOutcome.Applied, outcome);
            chat.Verify(c => c.CollectAsync(It.IsAny<IReadOnlyDictionary<ulong, IReadOnlyCollection<ulong>>>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [TestMethod]
        public async Task Scheduled_Tick_Reads_Chat_From_All_Opted_In_Guilds_Only()
        {
            const ulong otherOptedIn = 999;
            const ulong notOptedIn = 1000;
            var database = DiscordTestDoubles.CreateDatabase();
            database.GuildSettings.Add(new DatabaseContext.GuildSetting { GuildId = GuildId, LlmIncludeChat = true });
            database.GuildSettings.Add(new DatabaseContext.GuildSetting { GuildId = otherOptedIn, LlmIncludeChat = true });
            database.GuildSettings.Add(new DatabaseContext.GuildSetting { GuildId = notOptedIn });
            database.SaveChanges();
            var (gate, _, client) = CreateGate(ActiveSettings());
            client.Responses.Enqueue(new LlmResponse("ok", 1, 1));
            var chat = new Mock<IChatContextCollector>();
            chat.Setup(c => c.CollectAsync(It.IsAny<IReadOnlyDictionary<ulong, IReadOnlyCollection<ulong>>>(), 20, 4000, It.IsAny<CancellationToken>()))
                .ReturnsAsync("[2026-01-01 10:00 UTC] user: hello");
            var service = CreateService(ActiveSettings(), gate, CreatePresence(), database, chat.Object);

            await service.RunTickAsync();

            chat.Verify(c => c.CollectAsync(
                It.Is<IReadOnlyDictionary<ulong, IReadOnlyCollection<ulong>>>(d => d.Count == 2 && d.ContainsKey(GuildId) && d.ContainsKey(otherOptedIn)),
                20, 4000, It.IsAny<CancellationToken>()), Times.Once);
            StringAssert.Contains(client.Calls[0][1].Content, "hello");
        }

        [TestMethod]
        public async Task Update_Forces_A_Surface_Even_When_Its_Job_Is_Disabled()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var (gate, _, client) = CreateGate(ActiveSettings(presence: false, bio: false));
            client.Responses.Enqueue(new LlmResponse("manual presence", 1, 1));
            var presence = CreatePresence();
            var service = CreateService(ActiveSettings(presence: false, bio: false), gate, presence, database);

            LlmUpdateOutcome outcome = await service.UpdateAsync(LlmSurface.Presence);

            Assert.AreEqual(LlmUpdateOutcome.Applied, outcome);
            presence.Verify(p => p.ApplyActivityAsync(It.IsAny<ActivityType>(), "manual presence"), Times.Once);
            Assert.AreEqual(1, client.Calls.Count);
        }

        [TestMethod]
        public async Task Update_Bio_Uses_The_Bio_Surface_Rules()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var (gate, _, client) = CreateGate(ActiveSettings(presence: false, bio: false));
            client.Responses.Enqueue(new LlmResponse("a fresh bio", 1, 1));
            var presence = CreatePresence();
            var service = CreateService(ActiveSettings(presence: false, bio: false), gate, presence, database);

            LlmUpdateOutcome outcome = await service.UpdateAsync(LlmSurface.Bio);

            Assert.AreEqual(LlmUpdateOutcome.Applied, outcome);
            presence.Verify(p => p.ApplyBioAsync("a fresh bio"), Times.Once);
            presence.Verify(p => p.ApplyActivityAsync(It.IsAny<ActivityType>(), It.IsAny<string>()), Times.Never);
        }

        [TestMethod]
        public async Task Update_Reports_Inactive_Without_A_Configured_Client()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var gate = new LlmGate(null, new LlmUsageTracker(new FakeTimeProvider()), ActiveSettings(),
                new LlmModelResolver(ScopeFactoryFor(DiscordTestDoubles.CreateDatabase()), ActiveSettings()), NullLogger<LlmGate>.Instance);
            var presence = CreatePresence();
            var service = CreateService(ActiveSettings(), gate, presence, database);

            LlmUpdateOutcome outcome = await service.UpdateAsync(LlmSurface.Presence);

            Assert.AreEqual(LlmUpdateOutcome.Inactive, outcome);
            presence.Verify(p => p.ApplyActivityAsync(It.IsAny<ActivityType>(), It.IsAny<string>()), Times.Never);
        }

        [TestMethod]
        public async Task Update_Reports_Blocked_When_The_Kill_Switch_Is_On()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var (gate, _, client) = CreateGate(ActiveSettings());
            gate.SetKillSwitch(true);
            var presence = CreatePresence();
            var service = CreateService(ActiveSettings(), gate, presence, database);

            LlmUpdateOutcome outcome = await service.UpdateAsync(LlmSurface.Presence);

            Assert.AreEqual(LlmUpdateOutcome.Blocked, outcome);
            Assert.AreEqual(0, client.Calls.Count);
            presence.Verify(p => p.ApplyActivityAsync(It.IsAny<ActivityType>(), It.IsAny<string>()), Times.Never);
        }

        [TestMethod]
        public async Task Update_Returns_Failed_Instead_Of_Throwing_When_Chat_Context_Collection_Fails()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            database.GuildSettings.Add(new DatabaseContext.GuildSetting { GuildId = GuildId, LlmIncludeChat = true });
            database.SaveChanges();
            var settings = ActiveSettings();
            var (gate, _, _) = CreateGate(settings);
            var chat = new Mock<IChatContextCollector>();
            chat.Setup(c => c.CollectAsync(It.IsAny<IReadOnlyDictionary<ulong, IReadOnlyCollection<ulong>>>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("channel unreadable"));
            var service = CreateService(settings, gate, CreatePresence(), database, chat.Object);

            LlmUpdateOutcome outcome = await service.UpdateAsync(LlmSurface.Presence, GuildId);

            Assert.AreEqual(LlmUpdateOutcome.Failed, outcome);
        }

        [TestMethod]
        public async Task Update_Invalid_Output_Is_Reported_And_Keeps_The_Current_State()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var (gate, tracker, client) = CreateGate(ActiveSettings());
            client.Responses.Enqueue(new LlmResponse("two\nlines", 1, 1));
            var presence = CreatePresence();
            var service = CreateService(ActiveSettings(), gate, presence, database);

            LlmUpdateOutcome outcome = await service.UpdateAsync(LlmSurface.Presence);

            Assert.AreEqual(LlmUpdateOutcome.InvalidOutput, outcome);
            Assert.AreEqual(1, tracker.ConsecutiveFailures);
            presence.Verify(p => p.ApplyActivityAsync(It.IsAny<ActivityType>(), It.IsAny<string>()), Times.Never);
        }

        // --- commands ---

        private static async Task<List<string>> ExecuteAsync(ICommand command, DatabaseContext database, string content, ulong authorId, bool directMessage = false, ulong? botOwnerId = null)
        {
            var sentMessages = new List<string>();
            var message = directMessage
                ? DiscordTestDoubles.CreateDirectMessage(content, authorId, sentMessages)
                : DiscordTestDoubles.CreateGuildMessage(content, authorId, guildOwnerId: 100, sentMessages);
            var context = DiscordTestDoubles.CreateContext(database, guildOwnerId: 100, botOwnerId: botOwnerId, guildId: directMessage ? null : GuildId);
            await command.ExecuteCommand(message.Object, context);
            return sentMessages;
        }

        [TestMethod]
        public void Llm_Commands_Declare_Their_Own_Tiers()
        {
            Assert.AreEqual(PermissionTier.BotOwner, new LlmStatusCommand().DefaultPermissionTier);
            Assert.AreEqual(PermissionTier.BotOwner, new LlmSwitchCommand().DefaultPermissionTier);
            Assert.AreEqual(PermissionTier.BotOwner, new LlmUpdateCommand().DefaultPermissionTier);
            Assert.AreEqual(PermissionTier.BotOwner, new LlmIntervalCommand().DefaultPermissionTier);
            Assert.AreEqual(PermissionTier.Admin, new ModelCommand().DefaultPermissionTier);
            Assert.AreEqual(PermissionTier.Admin, new PersonaCommand().DefaultPermissionTier);
            Assert.AreEqual(PermissionTier.Admin, new LlmContextCommand().DefaultPermissionTier);
            Assert.AreEqual(PermissionTier.Admin, new LlmChannelsCommand().DefaultPermissionTier);
        }

        [TestMethod]
        public async Task LlmStatusCommand_Reports_The_State()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var (gate, _, client) = CreateGate(ActiveSettings());
            client.Responses.Enqueue(new LlmResponse("ok", 3, 2));
            await gate.ChatAsync(LlmSurface.Presence, [new LlmMessage("user", "hi")]);
            var command = new LlmStatusCommand(gate, ActiveSettings(presence: true, bio: true));

            var status = await ExecuteAsync(command, database, "!llmstatus", authorId: 250, botOwnerId: 250);
            StringAssert.Contains(status[0], "LLM: active");
            StringAssert.Contains(status[0], "Requests today: 1 / budget 500");
            StringAssert.Contains(status[0], "presence: 1 requests, 3 tokens in / 2 out");
            StringAssert.Contains(status[0], "Presence job: on (every 60 min)");
            StringAssert.Contains(status[0], "Bio job: on (every 60 min)");
        }

        [TestMethod]
        public async Task LlmSwitchCommand_Shows_And_Toggles_The_Kill_Switch()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var (gate, _, _) = CreateGate(ActiveSettings());
            var command = new LlmSwitchCommand(gate);

            var show = await ExecuteAsync(command, database, "!llmswitch", authorId: 250, botOwnerId: 250);
            StringAssert.Contains(show[0], "Kill switch: off");

            var off = await ExecuteAsync(command, database, "!llmswitch off", authorId: 250, botOwnerId: 250);
            StringAssert.Contains(off[0], "OFF");
            Assert.IsTrue(gate.KillSwitchActive);
            Assert.IsNull(await gate.ChatAsync(LlmSurface.Presence, [new LlmMessage("user", "hi")]), "kill switch blocks calls");

            var on = await ExecuteAsync(command, database, "!llmswitch on", authorId: 250, botOwnerId: 250);
            StringAssert.Contains(on[0], "ON");
            Assert.IsFalse(gate.KillSwitchActive);
        }

        [TestMethod]
        public async Task LlmStatusCommand_Without_Gate_Reports_Not_Configured()
        {
            var replies = await ExecuteAsync(new LlmStatusCommand(null), DiscordTestDoubles.CreateDatabase(), "!llmstatus", authorId: 250, botOwnerId: 250);
            StringAssert.Contains(replies[0], "not configured");
        }

        [TestMethod]
        public async Task PersonaCommand_Global_Set_Show_Clear_Persists_The_Override()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var command = new PersonaCommand(ActiveSettings(persona: null));

            var show = await ExecuteAsync(command, database, "!persona global", authorId: 200);
            StringAssert.Contains(show[0], "shipped default");

            var set = await ExecuteAsync(command, database, "!persona global A very dramatic hamster", authorId: 200);
            StringAssert.Contains(set[0], "override set");
            Assert.AreEqual("A very dramatic hamster",
                database.BotSettings.Single(s => s.Key == LlmPersona.GlobalOverrideKey).Value);

            var showAgain = await ExecuteAsync(command, database, "!persona global", authorId: 200);
            StringAssert.Contains(showAgain[0], "runtime override");
            StringAssert.Contains(showAgain[0], "A very dramatic hamster");

            var clear = await ExecuteAsync(command, database, "!persona global clear", authorId: 200);
            StringAssert.Contains(clear[0], "cleared");
            Assert.AreEqual(0, database.BotSettings.Count(s => s.Key == LlmPersona.GlobalOverrideKey));
        }

        [TestMethod]
        public async Task PersonaCommand_Global_Rejects_Overlong_Persona()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var command = new PersonaCommand();

            var replies = await ExecuteAsync(command, database, "!persona global " + new string('x', LlmPersona.MaxPersonaLength + 1), authorId: 200);

            StringAssert.Contains(replies[0], "at most 2000 characters");
            Assert.AreEqual(0, database.BotSettings.Count());
        }

        [TestMethod]
        public async Task PersonaCommand_Server_Manages_The_Guild_Override()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var command = new PersonaCommand();

            var show = await ExecuteAsync(command, database, "!persona server", authorId: 200);
            StringAssert.Contains(show[0], "none set");

            await ExecuteAsync(command, database, "!persona server Guild specific voice", authorId: 200);
            Assert.AreEqual("Guild specific voice",
                database.GuildSettings.Single(s => s.GuildId == GuildId).Persona);

            var showAgain = await ExecuteAsync(command, database, "!persona server", authorId: 200);
            StringAssert.Contains(showAgain[0], "Guild specific voice");

            await ExecuteAsync(command, database, "!persona server clear", authorId: 200);
            Assert.IsNull(database.GuildSettings.Single(s => s.GuildId == GuildId).Persona);
        }

        [TestMethod]
        public async Task PersonaCommand_Server_Declines_In_Direct_Messages()
        {
            var database = DiscordTestDoubles.CreateDatabase();

            var replies = await ExecuteAsync(new PersonaCommand(), database, "!persona server hi", authorId: 200, directMessage: true);

            StringAssert.Contains(replies[0], "only available in servers");
        }

        [TestMethod]
        public async Task PersonaCommand_Without_Scope_Shows_The_Current_Scope()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var command = new PersonaCommand(ActiveSettings(persona: null));

            var guildShow = await ExecuteAsync(command, database, "!persona", authorId: 200);
            StringAssert.Contains(guildShow[0], "no server override");
            StringAssert.Contains(guildShow[1], "Global persona");
            StringAssert.Contains(guildShow[1], "shipped default");

            await ExecuteAsync(command, database, "!persona server Guild voice", authorId: 200);
            var guildShowAgain = await ExecuteAsync(command, database, "!persona", authorId: 200);
            StringAssert.Contains(guildShowAgain[0], "server override");
            StringAssert.Contains(guildShowAgain[0], "Guild voice");
            StringAssert.Contains(guildShowAgain[1], "Global persona");

            var dmShow = await ExecuteAsync(command, database, "!persona", authorId: 200, directMessage: true);
            Assert.AreEqual(1, dmShow.Count, "in DMs only the global chain is shown");
            StringAssert.Contains(dmShow[0], "Global persona");
        }

        // --- model override & listing ---

        [TestMethod]
        public void Model_Resolution_Chain_Override_Then_Config_Then_Default()
        {
            var database = DiscordTestDoubles.CreateDatabase();

            Assert.AreEqual(LlmSettings.DefaultModel, LlmRuntimeSettings.ResolveModel(database, ActiveSettings()));
            Assert.AreEqual("custom-model", LlmRuntimeSettings.ResolveModel(database, ActiveSettings() with { Model = "custom-model" }));

            database.BotSettings.Add(new DatabaseContext.BotSetting { Key = LlmRuntimeSettings.ModelKey, Value = "override-model" });
            database.SaveChanges();

            (string model, string layer) = LlmRuntimeSettings.ResolveModelWithLayer(database, ActiveSettings() with { Model = "custom-model" });
            Assert.AreEqual("override-model", model);
            StringAssert.Contains(layer, "runtime override");
        }

        [TestMethod]
        public void ModelResolver_Reads_The_Override_From_A_Fresh_Scope()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            database.BotSettings.Add(new DatabaseContext.BotSetting { Key = LlmRuntimeSettings.ModelKey, Value = "scoped-model" });
            database.SaveChanges();

            var resolver = new LlmModelResolver(ScopeFactoryFor(database), ActiveSettings());

            Assert.AreEqual("scoped-model", resolver.Resolve(LlmSurface.Chat), "the global override falls through to every surface");
        }

        [TestMethod]
        public async Task ModelCommand_List_Shows_Api_Models_And_Set_Validates_Against_Them()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var (gate, _, client) = CreateGate(ActiveSettings());
            var command = new ModelCommand(gate, ActiveSettings());

            var list = await ExecuteAsync(command, database, "!model list", authorId: 200);
            StringAssert.Contains(list[0], "mistral-small-latest");
            StringAssert.Contains(list[0], "mistral-large-latest");
            Assert.AreEqual(1, client.ListCalls);

            var badSet = await ExecuteAsync(command, database, "!model no-such-model", authorId: 200);
            StringAssert.Contains(badSet[0], "Unknown model 'no-such-model'");
            Assert.AreEqual(0, database.BotSettings.Count(s => s.Key == LlmRuntimeSettings.ModelKey), "an unlisted model is never stored");

            var set = await ExecuteAsync(command, database, "!model mistral-large-latest", authorId: 200);
            StringAssert.Contains(set[0], "override set to 'mistral-large-latest'");
            Assert.AreEqual("mistral-large-latest",
                database.BotSettings.Single(s => s.Key == LlmRuntimeSettings.ModelKey).Value);

            var show = await ExecuteAsync(command, database, "!model", authorId: 200);
            StringAssert.Contains(show[0], "mistral-large-latest");
            StringAssert.Contains(show[0], "runtime override");

            var clear = await ExecuteAsync(command, database, "!model clear", authorId: 200);
            StringAssert.Contains(clear[0], "cleared");
            Assert.AreEqual(0, database.BotSettings.Count(s => s.Key == LlmRuntimeSettings.ModelKey));
        }

        [TestMethod]
        public async Task ModelCommand_Without_Gate_Reports_Not_Configured_And_List_Fails_Closed()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var command = new ModelCommand(null);

            var show = await ExecuteAsync(command, database, "!model", authorId: 200);
            StringAssert.Contains(show[0], "not configured");

            var list = await ExecuteAsync(command, database, "!model list", authorId: 200);
            StringAssert.Contains(list[0], "not configured");
        }

        [TestMethod]
        public void Model_Resolution_Per_Surface_Most_Specific_Layer_Wins()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var settings = ActiveSettings() with { Model = "global-config-model", ChatModel = "chat-config-model", BioUpdatesModel = "bio-config-model" };

            // No overrides: a surface's own configuration beats the global chain; an unset surface falls through to it.
            Assert.AreEqual("chat-config-model", LlmRuntimeSettings.ResolveModel(database, settings, LlmSurface.Chat));
            Assert.AreEqual("bio-config-model", LlmRuntimeSettings.ResolveModel(database, settings, LlmSurface.Bio));
            Assert.AreEqual("global-config-model", LlmRuntimeSettings.ResolveModel(database, settings, LlmSurface.Presence));

            // The global runtime override applies to surfaces without their own layers...
            database.BotSettings.Add(new DatabaseContext.BotSetting { Key = LlmRuntimeSettings.ModelKey, Value = "global-override" });
            database.SaveChanges();
            Assert.AreEqual("chat-config-model", LlmRuntimeSettings.ResolveModel(database, settings, LlmSurface.Chat), "a surface's configuration beats the global override");
            Assert.AreEqual("global-override", LlmRuntimeSettings.ResolveModel(database, settings, LlmSurface.Presence));

            // ...and a surface's runtime override beats everything.
            database.BotSettings.Add(new DatabaseContext.BotSetting { Key = LlmRuntimeSettings.SurfaceModelKey(LlmSurface.Presence), Value = "presence-override" });
            database.SaveChanges();
            (string model, string layer) = LlmRuntimeSettings.ResolveModelWithLayer(database, settings, LlmSurface.Presence);
            Assert.AreEqual("presence-override", model);
            StringAssert.Contains(layer, "!model presence");
        }

        [TestMethod]
        public void Settings_Per_Surface_Model_Keys_Parse_When_Present_And_Are_Null_When_Absent()
        {
            LlmSettings defaults = LlmSettings.FromConfiguration(Config(new Dictionary<string, string?> { ["Llm:ApiKey"] = "k" }));
            Assert.IsNull(defaults.SurfaceModel(LlmSurface.Chat));
            Assert.IsNull(defaults.SurfaceModel(LlmSurface.Presence));
            Assert.IsNull(defaults.SurfaceModel(LlmSurface.Bio));

            LlmSettings configured = LlmSettings.FromConfiguration(Config(new Dictionary<string, string?>
            {
                ["Llm:ApiKey"] = "k",
                ["Llm:Chat:Model"] = "chat-model",
                ["Llm:PresenceUpdates:Model"] = "presence-model",
                ["Llm:BioUpdates:Model"] = ""
            }));
            Assert.AreEqual("chat-model", configured.SurfaceModel(LlmSurface.Chat));
            Assert.AreEqual("presence-model", configured.SurfaceModel(LlmSurface.Presence));
            Assert.IsNull(configured.SurfaceModel(LlmSurface.Bio), "a blank value falls through like an absent key");
        }

        [TestMethod]
        public async Task Gate_Resolves_The_Effective_Model_Per_Surface_On_Every_Call()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            database.BotSettings.Add(new DatabaseContext.BotSetting { Key = LlmRuntimeSettings.SurfaceModelKey(LlmSurface.Chat), Value = "mistral-large-latest" });
            database.SaveChanges();
            var (gate, tracker, client) = CreateGate(ActiveSettings(), database: database);

            await gate.ChatAsync(LlmSurface.Chat, [new LlmMessage("user", "hi")]);
            await gate.ChatAsync(LlmSurface.Presence, [new LlmMessage("user", "hi")]);
            await gate.ChatAsync(LlmSurface.Bio, [new LlmMessage("user", "hi")]);

            CollectionAssert.AreEqual(
                new[] { "mistral-large-latest", LlmSettings.DefaultModel, LlmSettings.DefaultModel },
                client.RequestedModels, "each surface's call goes to that surface's effective model");
            Assert.AreEqual(1, tracker.FeaturesToday["chat"].Requests);
            Assert.AreEqual(1, tracker.FeaturesToday["presence"].Requests);
            Assert.AreEqual(1, tracker.FeaturesToday["bio"].Requests);
        }

        [TestMethod]
        public async Task ModelCommand_Surface_Arg_Shows_Sets_And_Clears_The_Surface_Override()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var (gate, _, _) = CreateGate(ActiveSettings(), database: database);
            var command = new ModelCommand(gate, ActiveSettings());

            var show = await ExecuteAsync(command, database, "!model chat", authorId: 200);
            StringAssert.Contains(show[0], "Chat model:");
            StringAssert.Contains(show[0], LlmSettings.DefaultModel);

            var badSet = await ExecuteAsync(command, database, "!model bio no-such-model", authorId: 200);
            StringAssert.Contains(badSet[0], "Unknown model 'no-such-model'");
            Assert.AreEqual(0, database.BotSettings.Count(s => s.Key == LlmRuntimeSettings.SurfaceModelKey(LlmSurface.Bio)), "an unlisted model is never stored");

            var set = await ExecuteAsync(command, database, "!model chat mistral-large-latest", authorId: 200);
            StringAssert.Contains(set[0], "Chat model override set to 'mistral-large-latest'");
            Assert.AreEqual("mistral-large-latest",
                database.BotSettings.Single(s => s.Key == LlmRuntimeSettings.SurfaceModelKey(LlmSurface.Chat)).Value);

            var showAll = await ExecuteAsync(command, database, "!model", authorId: 200);
            StringAssert.Contains(showAll[0], "chat=mistral-large-latest (runtime override (!model chat))");

            var clear = await ExecuteAsync(command, database, "!model chat clear", authorId: 200);
            StringAssert.Contains(clear[0], "Chat model override cleared");
            Assert.AreEqual(0, database.BotSettings.Count(s => s.Key == LlmRuntimeSettings.SurfaceModelKey(LlmSurface.Chat)));
        }

        [TestMethod]
        public async Task LlmStatusCommand_Shows_The_Per_Surface_Models()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            database.BotSettings.Add(new DatabaseContext.BotSetting { Key = LlmRuntimeSettings.SurfaceModelKey(LlmSurface.Chat), Value = "chat-model" });
            database.SaveChanges();
            var (gate, _, _) = CreateGate(ActiveSettings(), database: database);

            var status = await ExecuteAsync(new LlmStatusCommand(gate, ActiveSettings()), database, "!llmstatus", authorId: 250, botOwnerId: 250);

            StringAssert.Contains(status[0], "chat=chat-model (runtime override (!model chat))");
            StringAssert.Contains(status[0], $"presence={LlmSettings.DefaultModel}");
        }

        [TestMethod]
        public async Task Gate_ListModels_Respects_Kill_Switch_And_Budget_And_Accounts_Requests()
        {
            var (gate, tracker, client) = CreateGate(ActiveSettings(budget: 1));

            Assert.IsNotNull(await gate.ListModelsAsync("models"));
            Assert.AreEqual(1, tracker.RequestsToday, "a list call counts as a request");
            Assert.IsTrue(gate.BudgetExhausted);
            Assert.IsNull(await gate.ListModelsAsync("models"), "budget exhausted blocks listing too");
            Assert.AreEqual(1, client.ListCalls);

            gate.SetKillSwitch(true);
            var (gate2, _, client2) = CreateGate(ActiveSettings());
            gate2.SetKillSwitch(true);
            Assert.IsNull(await gate2.ListModelsAsync("models"));
            Assert.AreEqual(0, client2.ListCalls);

            var failingClient = new FakeLlmClient { Failure = new LlmClientException("API down") };
            var (gate3, tracker3, _) = CreateGate(ActiveSettings(), client: failingClient);
            Assert.IsNull(await gate3.ListModelsAsync("models"), "a failed list returns null instead of throwing");
            Assert.AreEqual(1, tracker3.ConsecutiveFailures);
        }

        [TestMethod]
        public async Task LlmStatusCommand_Includes_The_Effective_Model()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            database.BotSettings.Add(new DatabaseContext.BotSetting { Key = LlmRuntimeSettings.ModelKey, Value = "status-model" });
            database.SaveChanges();
            var (gate, _, _) = CreateGate(ActiveSettings());

            var status = await ExecuteAsync(new LlmStatusCommand(gate, ActiveSettings()), database, "!llmstatus", authorId: 250, botOwnerId: 250);

            StringAssert.Contains(status[0], "Model: status-model (runtime override");
        }

        [TestMethod]
        public async Task LlmUpdateCommand_Runs_Both_Surfaces_Even_When_The_Jobs_Are_Disabled()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var settings = ActiveSettings(presence: false, bio: false);
            var (gate, _, client) = CreateGate(settings);
            client.Responses.Enqueue(new LlmResponse("new activity", 1, 1));
            client.Responses.Enqueue(new LlmResponse("new bio", 1, 1));
            var presence = CreatePresence();
            var service = CreateService(settings, gate, presence, database);
            var command = new LlmUpdateCommand(service);

            var replies = await ExecuteAsync(command, database, "!llmupdate", authorId: 250, botOwnerId: 250);

            StringAssert.Contains(replies[0], "Presence update applied.");
            StringAssert.Contains(replies[0], "Bio update applied.");
            presence.Verify(p => p.ApplyActivityAsync(It.IsAny<ActivityType>(), "new activity"), Times.Once);
            presence.Verify(p => p.ApplyBioAsync("new bio"), Times.Once);
            Assert.AreEqual(2, client.Calls.Count);
        }

        [TestMethod]
        public async Task LlmUpdateCommand_With_A_Surface_Argument_Runs_Only_That_Surface()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var (gate, _, client) = CreateGate(ActiveSettings());
            client.Responses.Enqueue(new LlmResponse("bio only", 1, 1));
            var presence = CreatePresence();
            var service = CreateService(ActiveSettings(), gate, presence, database);
            var command = new LlmUpdateCommand(service);

            var replies = await ExecuteAsync(command, database, "!llmupdate bio", authorId: 250, botOwnerId: 250);

            StringAssert.Contains(replies[0], "Bio update applied.");
            Assert.AreEqual(1, client.Calls.Count);
            presence.Verify(p => p.ApplyBioAsync("bio only"), Times.Once);
            presence.Verify(p => p.ApplyActivityAsync(It.IsAny<ActivityType>(), It.IsAny<string>()), Times.Never);
        }

        [TestMethod]
        public async Task LlmUpdateCommand_With_An_Unknown_Surface_Shows_Usage()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var (gate, _, client) = CreateGate(ActiveSettings());
            var service = CreateService(ActiveSettings(), gate, CreatePresence(), database);
            var command = new LlmUpdateCommand(service);

            var replies = await ExecuteAsync(command, database, "!llmupdate banana", authorId: 250, botOwnerId: 250);

            StringAssert.Contains(replies[0], "Unknown surface 'banana'");
            StringAssert.Contains(replies[0], "llmupdate [presence|bio]");
            Assert.AreEqual(0, client.Calls.Count);
        }

        [TestMethod]
        public async Task LlmUpdateCommand_Reports_Blocked_When_The_Kill_Switch_Is_On()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var (gate, _, client) = CreateGate(ActiveSettings());
            gate.SetKillSwitch(true);
            var presence = CreatePresence();
            var service = CreateService(ActiveSettings(), gate, presence, database);
            var command = new LlmUpdateCommand(service);

            var replies = await ExecuteAsync(command, database, "!llmupdate presence", authorId: 250, botOwnerId: 250);

            StringAssert.Contains(replies[0], "blocked");
            Assert.AreEqual(0, client.Calls.Count);
            presence.Verify(p => p.ApplyActivityAsync(It.IsAny<ActivityType>(), It.IsAny<string>()), Times.Never);
        }

        [TestMethod]
        public async Task LlmUpdateCommand_Without_The_Update_Service_Reports_Not_Configured()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            CreateGate(ActiveSettings());

            var replies = await ExecuteAsync(new LlmUpdateCommand(null), database, "!llmupdate", authorId: 250, botOwnerId: 250);

            StringAssert.Contains(replies[0], "not configured");
        }

        [TestMethod]
        public async Task LlmUpdateCommand_Reports_Failure_Instead_Of_Throwing_When_The_Update_Fails()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            database.GuildSettings.Add(new DatabaseContext.GuildSetting { GuildId = GuildId, LlmIncludeChat = true });
            database.SaveChanges();
            var settings = ActiveSettings();
            var (gate, _, _) = CreateGate(settings);
            var chat = new Mock<IChatContextCollector>();
            chat.Setup(c => c.CollectAsync(It.IsAny<IReadOnlyDictionary<ulong, IReadOnlyCollection<ulong>>>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new InvalidOperationException("channel unreadable"));
            var service = CreateService(settings, gate, CreatePresence(), database, chat.Object);
            var command = new LlmUpdateCommand(service);

            var replies = await ExecuteAsync(command, database, "!llmupdate", authorId: 250, botOwnerId: 250);

            StringAssert.Contains(replies[0], "failed");
        }

        [TestMethod]
        public async Task LlmContextCommand_Toggles_The_Guild_Opt_In()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var command = new LlmContextCommand();

            var show = await ExecuteAsync(command, database, "!llmcontext", authorId: 200);
            StringAssert.Contains(show[0], "OFF");

            await ExecuteAsync(command, database, "!llmcontext on", authorId: 200);
            Assert.IsTrue(database.GuildSettings.Single(s => s.GuildId == GuildId).LlmIncludeChat);

            var showAgain = await ExecuteAsync(command, database, "!llmcontext", authorId: 200);
            StringAssert.Contains(showAgain[0], "ON");

            await ExecuteAsync(command, database, "!llmcontext off", authorId: 200);
            Assert.IsFalse(database.GuildSettings.Single(s => s.GuildId == GuildId).LlmIncludeChat);
        }

        [TestMethod]
        public async Task LlmContextCommand_Declines_In_Direct_Messages()
        {
            var database = DiscordTestDoubles.CreateDatabase();

            var replies = await ExecuteAsync(new LlmContextCommand(), database, "!llmcontext on", authorId: 200, directMessage: true);

            StringAssert.Contains(replies[0], "only available in servers");
        }

        [TestMethod]
        public async Task Update_In_An_Opted_In_Guild_Passes_Its_Channel_Allowlist()
        {
            const ulong otherOptedIn = 999;
            var database = DiscordTestDoubles.CreateDatabase();
            database.GuildSettings.Add(new DatabaseContext.GuildSetting { GuildId = GuildId, LlmIncludeChat = true });
            database.GuildSettings.Add(new DatabaseContext.GuildSetting { GuildId = otherOptedIn, LlmIncludeChat = true });
            database.GuildLlmChannels.Add(new DatabaseContext.GuildLlmChannel { GuildId = GuildId, ChannelId = 111 });
            database.GuildLlmChannels.Add(new DatabaseContext.GuildLlmChannel { GuildId = GuildId, ChannelId = 222 });
            database.SaveChanges();
            var (gate, _, client) = CreateGate(ActiveSettings());
            client.Responses.Enqueue(new LlmResponse("ok", 1, 1));
            var chat = new Mock<IChatContextCollector>();
            var service = CreateService(ActiveSettings(), gate, CreatePresence(), database, chat.Object);

            LlmUpdateOutcome outcome = await service.UpdateAsync(LlmSurface.Presence, GuildId);

            Assert.AreEqual(LlmUpdateOutcome.Applied, outcome);
            chat.Verify(c => c.CollectAsync(
                It.Is<IReadOnlyDictionary<ulong, IReadOnlyCollection<ulong>>>(d =>
                    d.Count == 1 && d.ContainsKey(GuildId) && d[GuildId].Count == 2 && d[GuildId].Contains(111UL) && d[GuildId].Contains(222UL)),
                20, 4000, It.IsAny<CancellationToken>()), Times.Once,
                "a guild-scoped run passes only that guild, with its allowlist");
        }

        [TestMethod]
        public async Task Scheduled_Tick_Passes_Allowlists_Of_Opted_In_Guilds_Only()
        {
            const ulong otherOptedIn = 999;
            const ulong notOptedIn = 1000;
            var database = DiscordTestDoubles.CreateDatabase();
            database.GuildSettings.Add(new DatabaseContext.GuildSetting { GuildId = GuildId, LlmIncludeChat = true });
            database.GuildSettings.Add(new DatabaseContext.GuildSetting { GuildId = otherOptedIn, LlmIncludeChat = true });
            database.GuildSettings.Add(new DatabaseContext.GuildSetting { GuildId = notOptedIn });
            database.GuildLlmChannels.Add(new DatabaseContext.GuildLlmChannel { GuildId = GuildId, ChannelId = 111 });
            database.GuildLlmChannels.Add(new DatabaseContext.GuildLlmChannel { GuildId = notOptedIn, ChannelId = 333 });
            database.SaveChanges();
            var (gate, _, client) = CreateGate(ActiveSettings());
            client.Responses.Enqueue(new LlmResponse("ok", 1, 1));
            var chat = new Mock<IChatContextCollector>();
            var service = CreateService(ActiveSettings(), gate, CreatePresence(), database, chat.Object);

            await service.RunTickAsync();

            chat.Verify(c => c.CollectAsync(
                It.Is<IReadOnlyDictionary<ulong, IReadOnlyCollection<ulong>>>(d =>
                    d.Count == 2 && d.ContainsKey(GuildId) && d.ContainsKey(otherOptedIn)
                    && d[GuildId].Count == 1 && d[GuildId].Contains(111UL)
                    && d[otherOptedIn].Count == 0),
                20, 4000, It.IsAny<CancellationToken>()), Times.Once,
                "the non-opted-in guild's rows are ignored; an opted-in guild without rows gets an empty allowlist (all its readable channels)");
        }

        [TestMethod]
        public async Task LlmChannelsCommand_Manages_The_Allowlist()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var lookup = new Mock<IGuildChannelLookup>();
            lookup.Setup(l => l.IsTextChannelOf(GuildId, It.IsAny<ulong>())).Returns((ulong _, ulong id) => id == 111 || id == 222);
            var command = new LlmChannelsCommand(lookup.Object);

            var show = await ExecuteAsync(command, database, "!llmchannels", authorId: 200);
            StringAssert.Contains(show[0], "all readable channels");

            await ExecuteAsync(command, database, "!llmchannels add 111", authorId: 200);
            await ExecuteAsync(command, database, "!llmchannels add <#222>", authorId: 200);
            var rows = database.GuildLlmChannels.Where(r => r.GuildId == GuildId).Select(r => r.ChannelId).OrderBy(id => id).ToList();
            CollectionAssert.AreEqual(new List<ulong> { 111, 222 }, rows, "raw ids and <#id> mentions both parse");

            var dup = await ExecuteAsync(command, database, "!llmchannels add 111", authorId: 200);
            StringAssert.Contains(dup[0], "already");

            var foreign = await ExecuteAsync(command, database, "!llmchannels add 999", authorId: 200);
            StringAssert.Contains(foreign[0], "not a text channel");
            Assert.AreEqual(2, database.GuildLlmChannels.Count(r => r.GuildId == GuildId));

            var bad = await ExecuteAsync(command, database, "!llmchannels add banana", authorId: 200);
            StringAssert.Contains(bad[0], "does not look like a channel");

            await ExecuteAsync(command, database, "!llmchannels remove 111", authorId: 200);
            Assert.IsFalse(database.GuildLlmChannels.Any(r => r.GuildId == GuildId && r.ChannelId == 111));

            var unlisted = await ExecuteAsync(command, database, "!llmchannels remove 111", authorId: 200);
            StringAssert.Contains(unlisted[0], "not on the LLM channel allowlist");

            var showListed = await ExecuteAsync(command, database, "!llmchannels", authorId: 200);
            StringAssert.Contains(showListed[0], "<#222>");

            await ExecuteAsync(command, database, "!llmchannels clear", authorId: 200);
            Assert.AreEqual(0, database.GuildLlmChannels.Count(r => r.GuildId == GuildId));
        }

        [TestMethod]
        public async Task LlmChannelsCommand_Declines_In_Direct_Messages()
        {
            var database = DiscordTestDoubles.CreateDatabase();

            var replies = await ExecuteAsync(new LlmChannelsCommand(), database, "!llmchannels add 111", authorId: 200, directMessage: true);

            StringAssert.Contains(replies[0], "only available in servers");
        }

        [TestMethod]
        public async Task LlmIntervalCommand_Sets_And_Resets_The_Runtime_Interval()
        {
            var database = DiscordTestDoubles.CreateDatabase();
            var settings = ActiveSettings(presence: true, bio: false);
            var options = new LlmRuntimeOptions(settings);
            var (gate, _, _) = CreateGate(settings);
            var command = new LlmIntervalCommand(options);
            var status = new LlmStatusCommand(gate, settings, options);

            var set = await ExecuteAsync(command, database, "!llminterval presence 5", authorId: 250, botOwnerId: 250);
            StringAssert.Contains(set[0], "5 min");
            Assert.AreEqual(5, options.GetInterval(LlmSurface.Presence));
            Assert.IsTrue(options.IsRuntimeOverride(LlmSurface.Presence));

            var statusReply = await ExecuteAsync(status, database, "!llmstatus", authorId: 250, botOwnerId: 250);
            StringAssert.Contains(statusReply[0], "every 5 min");
            StringAssert.Contains(statusReply[0], "runtime");

            var reset = await ExecuteAsync(command, database, "!llminterval presence reset", authorId: 250, botOwnerId: 250);
            StringAssert.Contains(reset[0], "60 min");
            Assert.AreEqual(60, options.GetInterval(LlmSurface.Presence));
            Assert.IsFalse(options.IsRuntimeOverride(LlmSurface.Presence));

            var zero = await ExecuteAsync(command, database, "!llminterval presence 0", authorId: 250, botOwnerId: 250);
            StringAssert.Contains(zero[0], "at least 1");
            Assert.AreEqual(60, options.GetInterval(LlmSurface.Presence), "invalid input changes nothing");

            var badSurface = await ExecuteAsync(command, database, "!llminterval banana 5", authorId: 250, botOwnerId: 250);
            StringAssert.Contains(badSurface[0], "Usage");

            var show = await ExecuteAsync(command, database, "!llminterval bio", authorId: 250, botOwnerId: 250);
            StringAssert.Contains(show[0], "60 min");
            StringAssert.Contains(show[0], "configured");
        }

    }
}
