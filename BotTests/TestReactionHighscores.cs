using Discord;
using Discord.Net;
using HambotV2.Commands;
using HambotV2.Commands.ReactionHighscoreCommands;
using HambotV2.Connections;
using HambotV2.ReactionHighscores;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using System.Net;

namespace BotTests
{
    /// <summary>
    /// The reaction-highscore feature (design §3.25, NFR-38): intake gating, live/peak scoring, the
    /// new-highscore trigger (one announcement post per topscore message, edited in place on new peaks),
    /// the peak-ranked boards, the admin commands, the throttle with deferred coalesced edits, and the
    /// timed safety net — all over InMemory + FakeTimeProvider + a fake gateway seam.
    /// </summary>
    [TestClass]
    public sealed class TestReactionHighscores
    {
        private const ulong GuildId = 1;
        private const ulong ChannelId = 10;
        private const ulong AnnouncementChannelId = 11;
        private const ulong BoardChannelId = 12;
        private const ulong MessageId = 100;
        private const ulong AuthorId = 50;
        private const string Emoji = "🔥";
        private static readonly DateTimeOffset StartTime = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        /// <summary>A fake channel: captures sends and edits; can simulate a deleted post.</summary>
        private sealed class FakeChannel
        {
            public ulong Id { get; }
            public List<(string Content, AllowedMentions? Mentions)> Sends { get; } = new();
            public List<(ulong PostId, string Content)> Edits { get; } = new();
            public HashSet<ulong> DeletedPosts { get; } = new();
            public Mock<IMessageChannel> Mock { get; }
            private readonly Dictionary<ulong, Mock<IUserMessage>> _posts = new();
            private ulong _nextPostId = 1000;

            public FakeChannel(ulong id)
            {
                Id = id;
                Mock = new Mock<IMessageChannel>();
                Mock.SetupGet(c => c.Id).Returns(id);
                Mock.Setup(c => c.SendMessageAsync(
                        It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<Embed?>(), It.IsAny<RequestOptions?>(),
                        It.IsAny<AllowedMentions?>(), It.IsAny<MessageReference?>(), It.IsAny<MessageComponent?>(),
                        It.IsAny<ISticker[]?>(), It.IsAny<Embed[]?>(), It.IsAny<MessageFlags>(), It.IsAny<PollProperties?>()))
                    .Callback<string?, bool, Embed?, RequestOptions?, AllowedMentions?, MessageReference?, MessageComponent, ISticker[]?, Embed[]?, MessageFlags, PollProperties?>(
                        (text, _, _, _, mentions, _, _, _, _, _, _) => Sends.Add((text ?? string.Empty, mentions)))
                    .Returns(() =>
                    {
                        ulong postId = _nextPostId++;
                        var post = new Mock<IUserMessage>();
                        post.SetupGet(m => m.Id).Returns(postId);
                        post.Setup(m => m.ModifyAsync(It.IsAny<Action<MessageProperties>>(), It.IsAny<RequestOptions?>()))
                            .Callback<Action<MessageProperties>, RequestOptions?>((apply, _) =>
                            {
                                var properties = new MessageProperties();
                                apply(properties);
                                if (properties.Content.IsSpecified)
                                    Edits.Add((postId, properties.Content.Value!));
                            })
                            .Returns(Task.CompletedTask);
                        _posts[postId] = post;
                        return Task.FromResult<IUserMessage?>(post.Object);
                    });
                Mock.Setup(c => c.GetMessageAsync(It.IsAny<ulong>(), It.IsAny<CacheMode>(), It.IsAny<RequestOptions?>()))
                    .Returns((ulong postId, CacheMode _, RequestOptions? _) =>
                    {
                        if (DeletedPosts.Contains(postId) || !_posts.TryGetValue(postId, out Mock<IUserMessage>? post))
                            throw new HttpException(HttpStatusCode.NotFound, null!, DiscordErrorCode.UnknownMessage, "Unknown Message", []);
                        return Task.FromResult<IMessage>(post.Object);
                    });
            }
        }

        private sealed class FakeGateway : IReactionHighscoreGateway
        {
            public Dictionary<ulong, FakeChannel> Channels { get; } = new();
            public Dictionary<ulong, string> UserNames { get; } = new();
            public HashSet<ulong> BotUsers { get; } = new();
            public HashSet<(ulong Guild, ulong Emoji)> GuildEmojis { get; } = new();
            public Dictionary<(ulong Channel, ulong Message), ReactionMessageSnapshot?> FetchResults { get; } = new();

            public FakeChannel AddChannel(ulong id)
            {
                var channel = new FakeChannel(id);
                Channels[id] = channel;
                return channel;
            }

            public Task<ReactionMessageSnapshot?> TryGetMessageAsync(ulong channelId, ulong messageId, CancellationToken cancellationToken = default) =>
                Task.FromResult(FetchResults.TryGetValue((channelId, messageId), out ReactionMessageSnapshot? snapshot) ? snapshot : null);

            public IMessageChannel? GetChannel(ulong channelId) =>
                Channels.TryGetValue(channelId, out FakeChannel? channel) ? channel.Mock.Object : null;

            public string? GetUserName(ulong userId) => UserNames.TryGetValue(userId, out string? name) ? name : null;

            public Task<bool> IsBotUserAsync(ulong userId, CancellationToken cancellationToken = default) =>
                Task.FromResult(BotUsers.Contains(userId));

            public bool IsGuildEmoji(ulong guildId, ulong emojiId) => GuildEmojis.Contains((guildId, emojiId));

            public Task<bool> MessageExistsAsync(ulong channelId, ulong messageId, CancellationToken cancellationToken = default) =>
                Task.FromResult(Channels.TryGetValue(channelId, out FakeChannel? channel) && !channel.DeletedPosts.Contains(messageId) && channel.Sends.Any());
        }

        private sealed class RecordingLogger<T> : ILogger<T>
        {
            public List<string> Messages { get; } = new();
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => Messages.Add(formatter(state, exception));
        }

        private sealed class Harness
        {
            public Harness(ReactionHighscoresSettings? settings = null)
            {
                Settings = settings ?? new ReactionHighscoresSettings();
                Service = new ReactionHighscoreService(Gateway, Settings, ScopeFactoryFor(Database), Time, Logger);
            }

            public DatabaseContext Database { get; } = DiscordTestDoubles.CreateDatabase();
            public FakeTimeProvider Time { get; } = new(StartTime);
            public FakeGateway Gateway { get; } = new();
            public RecordingLogger<ReactionHighscoreService> Logger { get; } = new();
            public ReactionHighscoresSettings Settings { get; }
            public ReactionHighscoreService Service { get; }

            public void Track(string emoji = Emoji, ulong guildId = GuildId)
            {
                Database.TrackedReactionEmojis.Add(new DatabaseContext.TrackedReactionEmoji { GuildId = guildId, EmojiKey = emoji });
                Database.SaveChanges();
            }

            public void Exclude(ulong messageId, ulong guildId = GuildId)
            {
                Database.ExcludedReactionMessages.Add(new DatabaseContext.ExcludedReactionMessage { GuildId = guildId, MessageId = messageId });
                Database.SaveChanges();
            }

            public void SetChannels(ulong? announcementChannel = AnnouncementChannelId, ulong? boardChannel = BoardChannelId, ulong guildId = GuildId)
            {
                var setting = GuildSettingStore.GetOrAddAsync(Database, guildId).Result;
                setting.ReactionHighscoreChannelId = announcementChannel;
                setting.ReactionHighscoreBoardChannelId = boardChannel;
                Database.SaveChanges();
            }

            public void Fetchable(ulong channelId, ulong messageId, ulong authorId = AuthorId, bool authorIsBot = false, ulong guildId = GuildId)
            {
                Gateway.FetchResults[(channelId, messageId)] = new ReactionMessageSnapshot(guildId, channelId, messageId, authorId, authorIsBot);
            }

            public ReactionEvent Add(ulong messageId = MessageId, string emoji = Emoji, ulong reactor = 60, bool reactorBot = false, ulong authorId = AuthorId, bool authorBot = false, ulong channelId = ChannelId, ulong guildId = GuildId) =>
                new(guildId, channelId, messageId, authorId, authorBot, emoji, reactor, reactorBot, true);

            public ReactionEvent Remove(ulong messageId = MessageId, string emoji = Emoji, ulong reactor = 60, ulong channelId = ChannelId, ulong guildId = GuildId) =>
                new(guildId, channelId, messageId, AuthorId, false, emoji, reactor, false, false);
        }

        private static IServiceScopeFactory ScopeFactoryFor(DatabaseContext database)
        {
            var services = new ServiceCollection();
            // Singleton so a scope created per event never disposes the shared test database.
            services.AddSingleton<IDatabaseContext>(database);
            return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        }

        private static int Peak(Harness h, ulong messageId = MessageId, string emoji = Emoji) =>
            h.Database.ReactionHighscores.Single(row => row.MessageId == messageId && row.EmojiKey == emoji).PeakScore;

        // --- intake gating ---

        [TestMethod]
        public async Task UntrackedEmoji_NoWriteNoPost()
        {
            var h = new Harness();
            var announcement = h.Gateway.AddChannel(AnnouncementChannelId);
            h.SetChannels();
            h.Fetchable(ChannelId, MessageId);

            await h.Service.ProcessReactionEventAsync(ChannelId, MessageId, Emoji, reactorId: 60, added: true);

            Assert.AreEqual(0, h.Database.ReactionScores.Count());
            Assert.AreEqual(0, h.Database.ReactionHighscores.Count());
            Assert.AreEqual(0, announcement.Sends.Count);
        }

        [TestMethod]
        public async Task IntakeGates_BotAuthor_BotReactor_SelfReaction_Excluded_DmOrUnfetchable()
        {
            var h = new Harness();
            h.Track();
            h.SetChannels();
            h.Gateway.AddChannel(AnnouncementChannelId);
            h.Fetchable(ChannelId, MessageId);
            h.Fetchable(ChannelId, 101, authorIsBot: true);
            h.Gateway.BotUsers.Add(61);
            h.Exclude(102);
            h.Fetchable(ChannelId, 102);

            await h.Service.HandleReactionAsync(h.Add(reactorBot: true, reactor: 61));                 // bot reactor
            await h.Service.HandleReactionAsync(h.Add(reactor: AuthorId));                              // self reaction
            await h.Service.HandleReactionAsync(h.Add(messageId: 101, authorBot: true));                // bot-authored message
            await h.Service.HandleReactionAsync(h.Add(messageId: 102));                                 // excluded message
            await h.Service.ProcessReactionEventAsync(ChannelId, 999, Emoji, 60, added: true);          // unfetchable (DM/unknown)

            Assert.AreEqual(0, h.Database.ReactionScores.Count());
            Assert.AreEqual(0, h.Database.ReactionHighscores.Count());
        }

        [TestMethod]
        public async Task CacheMissFetchFailure_DropsEvent()
        {
            var h = new Harness();
            h.Track();
            // No FetchResults entry → TryGetMessageAsync returns null.
            await h.Service.ProcessReactionEventAsync(ChannelId, MessageId, Emoji, 60, added: true);
            Assert.AreEqual(0, h.Database.ReactionScores.Count());
        }

        // --- scoring & peaks ---

        [TestMethod]
        public async Task Adds_CountDistinctReactors_PeakRises()
        {
            var h = new Harness();
            h.Track();
            h.SetChannels(announcementChannel: null, boardChannel: null);

            await h.Service.HandleReactionAsync(h.Add(reactor: 60));
            await h.Service.HandleReactionAsync(h.Add(reactor: 61));
            await h.Service.HandleReactionAsync(h.Add(reactor: 60)); // same reactor again — no double count

            Assert.AreEqual(2, h.Database.ReactionScores.Count());
            Assert.AreEqual(2, Peak(h));
        }

        [TestMethod]
        public async Task Removal_DecrementsLiveButNeverLowersPeak()
        {
            var h = new Harness();
            h.Track();
            h.SetChannels(announcementChannel: null, boardChannel: null);

            await h.Service.HandleReactionAsync(h.Add(reactor: 60));
            await h.Service.HandleReactionAsync(h.Add(reactor: 61));
            Assert.AreEqual(2, Peak(h));

            await h.Service.HandleReactionAsync(h.Remove(reactor: 61));

            Assert.AreEqual(1, h.Database.ReactionScores.Count());
            Assert.AreEqual(2, Peak(h), "The peak must survive the removal.");
        }

        // --- announcement trigger ---

        [TestMethod]
        public async Task FirstReaction_InauguralHighscore_CreatesOnePost()
        {
            var h = new Harness();
            h.Track();
            var announcement = h.Gateway.AddChannel(AnnouncementChannelId);
            h.SetChannels(boardChannel: null);
            h.Gateway.UserNames[AuthorId] = "alice";

            await h.Service.HandleReactionAsync(h.Add());

            Assert.AreEqual(1, announcement.Sends.Count);
            var send = announcement.Sends[0];
            StringAssert.Contains(send.Content, Emoji);
            StringAssert.Contains(send.Content, "**1**");
            StringAssert.Contains(send.Content, $"https://discord.com/channels/{GuildId}/{ChannelId}/{MessageId}");
            StringAssert.Contains(send.Content, "alice");
            Assert.AreSame(AllowedMentions.None, send.Mentions);
            Assert.IsNotNull(h.Database.ReactionHighscores.Single().AnnouncementPostId);
        }

        [TestMethod]
        public async Task NewPeakOnSameMessage_EditsExistingPost_NeverReposts()
        {
            var h = new Harness(new ReactionHighscoresSettings { PostEditMinInterval = TimeSpan.FromSeconds(30) });
            h.Track();
            var announcement = h.Gateway.AddChannel(AnnouncementChannelId);
            h.SetChannels(boardChannel: null);
            h.Gateway.UserNames[AuthorId] = "alice";

            await h.Service.HandleReactionAsync(h.Add(reactor: 60));
            Assert.AreEqual(1, announcement.Sends.Count);

            h.Time.Advance(TimeSpan.FromSeconds(5));
            await h.Service.HandleReactionAsync(h.Add(reactor: 61)); // peak 2 — inside the throttle interval → deferred

            Assert.AreEqual(1, announcement.Sends.Count, "No repost for the same message.");
            Assert.AreEqual(0, announcement.Edits.Count, "The edit is deferred past the min interval.");

            await DiscordTestDoubles.AdvanceUntilAsync(h.Time, () => announcement.Edits.Count == 1, TimeSpan.FromSeconds(5));

            Assert.AreEqual(1, announcement.Sends.Count, "Still exactly one post.");
            Assert.AreEqual(1, announcement.Edits.Count);
            StringAssert.Contains(announcement.Edits[0].Content, "**2**");
            Assert.AreEqual(1, announcement.Sends.Count);
        }

        [TestMethod]
        public async Task Removal_NeverCreatesOrEditsAnnouncement()
        {
            var h = new Harness();
            h.Track();
            var announcement = h.Gateway.AddChannel(AnnouncementChannelId);
            h.SetChannels(boardChannel: null);

            await h.Service.HandleReactionAsync(h.Add(reactor: 60));
            await h.Service.HandleReactionAsync(h.Add(reactor: 61));
            await DiscordTestDoubles.AdvanceUntilAsync(h.Time, () => announcement.Edits.Count == 1, TimeSpan.FromSeconds(5));
            int editsBefore = announcement.Edits.Count;

            h.Time.Advance(TimeSpan.FromSeconds(60));
            await h.Service.HandleReactionAsync(h.Remove(reactor: 61));
            await Pump(h.Time); // let any stray timer run

            Assert.AreEqual(1, announcement.Sends.Count);
            Assert.AreEqual(editsBefore, announcement.Edits.Count, "A removal never edits the announcement post.");
            Assert.AreEqual(2, Peak(h), "Displayed peak never decreases.");
        }

        [TestMethod]
        public async Task PeakTie_KeepsIncumbent_NewLeaderMessageGetsOwnSinglePost()
        {
            var h = new Harness();
            h.Track();
            var announcement = h.Gateway.AddChannel(AnnouncementChannelId);
            h.SetChannels(boardChannel: null);

            await h.Service.HandleReactionAsync(h.Add(messageId: MessageId, reactor: 60));   // A peak 1 → post
            await h.Service.HandleReactionAsync(h.Add(messageId: 200, reactor: 60));          // B peak 1 → tie, no post
            Assert.AreEqual(1, announcement.Sends.Count);

            h.Time.Advance(TimeSpan.FromSeconds(60));
            await h.Service.HandleReactionAsync(h.Add(messageId: 200, reactor: 61));          // B peak 2 > A peak 1 → own post

            Assert.AreEqual(2, announcement.Sends.Count, "A different message breaking the record gets its own single post.");
            Assert.IsNotNull(h.Database.ReactionHighscores.Single(row => row.MessageId == 200).AnnouncementPostId);
        }

        [TestMethod]
        public async Task AnnouncementChannelOff_NoPostNoError()
        {
            var h = new Harness();
            h.Track();
            h.SetChannels(announcementChannel: null, boardChannel: null);

            await h.Service.HandleReactionAsync(h.Add());

            Assert.IsNull(h.Database.ReactionHighscores.Single().AnnouncementPostId);
            Assert.AreEqual(0, h.Gateway.Channels.Values.Sum(c => c.Sends.Count));
        }

        // --- boards ---

        [TestMethod]
        public async Task OnDemandBoard_RanksByPeak_LinkAuthorNoMentions()
        {
            var h = new Harness();
            h.Track();
            h.Gateway.UserNames[AuthorId] = "alice";
            h.SetChannels(announcementChannel: null, boardChannel: null);

            await h.Service.HandleReactionAsync(h.Add(messageId: MessageId, reactor: 60));
            await h.Service.HandleReactionAsync(h.Add(messageId: MessageId, reactor: 61)); // peak 2
            h.Time.Advance(TimeSpan.FromSeconds(60));
            await h.Service.HandleReactionAsync(h.Add(messageId: 200, reactor: 60));      // peak 1

            var sent = new List<string>();
            var message = DiscordTestDoubles.CreateGuildMessage("!reactionhighscores", authorId: 60, guildOwnerId: 999, sentMessages: sent);
            var context = DiscordTestDoubles.CreateContext(h.Database, guildOwnerId: 999);
            var command = new ReactionHighscoresCommand(h.Service, h.Settings);

            await command.ExecuteCommand(message.Object, context);

            Assert.AreEqual(1, sent.Count);
            StringAssert.Contains(sent[0], "**🔥 highscores**");
            Assert.IsTrue(sent[0].IndexOf($"/{MessageId}", StringComparison.Ordinal) < sent[0].IndexOf("/200", StringComparison.Ordinal), "Higher peak ranks first.");
            StringAssert.Contains(sent[0], "**2** —");
            StringAssert.Contains(sent[0], "alice");
        }

        [TestMethod]
        public async Task OnDemandBoard_TopCountBound_EmojiFilter_UntrackedArg_NoTracked_DmDecline()
        {
            var h = new Harness(new ReactionHighscoresSettings { TopCount = 1 });
            h.Track();
            h.Track("😂");
            h.SetChannels(announcementChannel: null, boardChannel: null);
            await h.Service.HandleReactionAsync(h.Add(messageId: MessageId, reactor: 60));
            await h.Service.HandleReactionAsync(h.Add(messageId: 200, reactor: 60));

            var command = new ReactionHighscoresCommand(h.Service, h.Settings);

            // TopCount bound: two messages, top 1 shown.
            var sent = new List<string>();
            await command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscores 99", 60, 999, sent).Object,
                DiscordTestDoubles.CreateContext(h.Database, guildOwnerId: 999));
            Assert.AreEqual(1, sent.Count);
            Assert.IsFalse(sent[0].Contains("/200"), "TopCount caps the board at 1.");

            // Emoji filter.
            sent.Clear();
            await command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscores 😂", 60, 999, sent).Object,
                DiscordTestDoubles.CreateContext(h.Database, guildOwnerId: 999));
            StringAssert.Contains(sent[0], "😂");

            // Untracked emoji argument → in-channel error.
            sent.Clear();
            await command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscores 👍", 60, 999, sent).Object,
                DiscordTestDoubles.CreateContext(h.Database, guildOwnerId: 999));
            StringAssert.Contains(sent[0], "not tracked");

            // No tracked emojis at all → friendly reply.
            var empty = new Harness();
            sent.Clear();
            await command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscores", 60, 999, sent).Object,
                DiscordTestDoubles.CreateContext(empty.Database, guildOwnerId: 999));
            StringAssert.Contains(sent[0], "No emojis are tracked");

            // DM decline.
            sent.Clear();
            await command.ExecuteCommand(DiscordTestDoubles.CreateDirectMessage("!reactionhighscores", 60, sent).Object,
                DiscordTestDoubles.CreateContext(empty.Database, guildId: null));
            StringAssert.Contains(sent[0], "only available in servers");
        }

        [TestMethod]
        public async Task PermanentBoard_CreatedOnceOnChannelSet_ThenEditedOnEvents()
        {
            var h = new Harness(new ReactionHighscoresSettings { PostEditMinInterval = TimeSpan.FromSeconds(30) });
            h.Track();
            var board = h.Gateway.AddChannel(BoardChannelId);
            h.Gateway.UserNames[AuthorId] = "alice";
            h.SetChannels(announcementChannel: null);

            var sent = new List<string>();
            var context = DiscordTestDoubles.CreateContext(h.Database, guildOwnerId: 999);
            var channelLookup = Mock.Of<IGuildChannelLookup>(l => l.IsTextChannelOf(GuildId, BoardChannelId));
            await new ReactionHighscoreBoardCommand(channelLookup, h.Service)
                .ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscoreboard <#12>", 60, 999, sent).Object, context);

            Assert.AreEqual(1, board.Sends.Count, "Setting the channel creates the post once.");
            StringAssert.Contains(board.Sends[0].Content, "🔥 highscores");
            Assert.IsNotNull(h.Database.GuildSettings.Single().ReactionHighscoreBoardMessageId);

            // A reaction event updates the board (deferred past the min interval).
            await h.Service.HandleReactionAsync(h.Add());
            Assert.AreEqual(0, board.Edits.Count);
            await DiscordTestDoubles.AdvanceUntilAsync(h.Time, () => board.Edits.Count == 1, TimeSpan.FromSeconds(5));
            StringAssert.Contains(board.Edits[0].Content, $"/{MessageId}");
            Assert.AreEqual(1, board.Sends.Count, "The board post is edited in place, never reposted.");
        }

        [TestMethod]
        public async Task PermanentBoard_EditsCoalescedWithinInterval_IdenticalContentSkipped()
        {
            var h = new Harness(new ReactionHighscoresSettings { PostEditMinInterval = TimeSpan.FromSeconds(30) });
            h.Track();
            var board = h.Gateway.AddChannel(BoardChannelId);
            h.SetChannels(announcementChannel: null);

            var sent = new List<string>();
            await new ReactionHighscoreBoardCommand(Mock.Of<IGuildChannelLookup>(l => l.IsTextChannelOf(GuildId, BoardChannelId)), h.Service)
                .ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscoreboard <#12>", 60, 999, sent).Object,
                    DiscordTestDoubles.CreateContext(h.Database, guildOwnerId: 999));
            Assert.AreEqual(1, board.Sends.Count);

            // Two events inside the interval → one coalesced edit after it.
            await h.Service.HandleReactionAsync(h.Add(reactor: 60));
            h.Time.Advance(TimeSpan.FromSeconds(5));
            await h.Service.HandleReactionAsync(h.Add(reactor: 61));
            await DiscordTestDoubles.AdvanceUntilAsync(h.Time, () => board.Edits.Count == 1, TimeSpan.FromSeconds(5));
            await Pump(h.Time);
            Assert.AreEqual(1, board.Edits.Count, "Pending changes combine into a single deferred edit.");
            StringAssert.Contains(board.Edits[0].Content, "**2**");

            // A removal changes live but not the peak board → identical content → no edit.
            h.Time.Advance(TimeSpan.FromSeconds(60));
            await h.Service.HandleReactionAsync(h.Remove(reactor: 61));
            await Pump(h.Time);
            Assert.AreEqual(1, board.Edits.Count, "Identical content is skipped.");
        }

        [TestMethod]
        public async Task PermanentBoard_DeletedPost_RecreatedOnce()
        {
            var h = new Harness(new ReactionHighscoresSettings { PostEditMinInterval = TimeSpan.FromSeconds(30) });
            h.Track();
            var board = h.Gateway.AddChannel(BoardChannelId);
            h.SetChannels(announcementChannel: null);

            var sent = new List<string>();
            await new ReactionHighscoreBoardCommand(Mock.Of<IGuildChannelLookup>(l => l.IsTextChannelOf(GuildId, BoardChannelId)), h.Service)
                .ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscoreboard <#12>", 60, 999, sent).Object,
                    DiscordTestDoubles.CreateContext(h.Database, guildOwnerId: 999));
            ulong originalPostId = h.Database.GuildSettings.Single().ReactionHighscoreBoardMessageId!.Value;

            board.DeletedPosts.Add(originalPostId);
            await h.Service.HandleReactionAsync(h.Add(reactor: 60));
            await DiscordTestDoubles.AdvanceUntilAsync(h.Time, () => board.Sends.Count == 2, TimeSpan.FromSeconds(5));

            Assert.AreEqual(2, board.Sends.Count, "The deleted post is re-created once.");
            Assert.AreNotEqual(originalPostId, h.Database.GuildSettings.Single().ReactionHighscoreBoardMessageId);
        }

        [TestMethod]
        public async Task RefreshSafetyNet_RecreatesDeletedBoardPost()
        {
            var h = new Harness();
            h.Track();
            var board = h.Gateway.AddChannel(BoardChannelId);
            h.SetChannels(announcementChannel: null);

            var sent = new List<string>();
            await new ReactionHighscoreBoardCommand(Mock.Of<IGuildChannelLookup>(l => l.IsTextChannelOf(GuildId, BoardChannelId)), h.Service)
                .ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscoreboard <#12>", 60, 999, sent).Object,
                    DiscordTestDoubles.CreateContext(h.Database, guildOwnerId: 999));
            ulong originalPostId = h.Database.GuildSettings.Single().ReactionHighscoreBoardMessageId!.Value;

            board.DeletedPosts.Add(originalPostId);
            await h.Service.RefreshBoardsAsync();

            Assert.AreEqual(2, board.Sends.Count);
            Assert.AreNotEqual(originalPostId, h.Database.GuildSettings.Single().ReactionHighscoreBoardMessageId);
        }

        [TestMethod]
        public async Task BoardChannelOff_PostUntouched()
        {
            var h = new Harness();
            h.Track();
            var board = h.Gateway.AddChannel(BoardChannelId);
            h.SetChannels(announcementChannel: null, boardChannel: BoardChannelId);

            var sent = new List<string>();
            var context = DiscordTestDoubles.CreateContext(h.Database, guildOwnerId: 999);
            var command = new ReactionHighscoreBoardCommand(Mock.Of<IGuildChannelLookup>(l => l.IsTextChannelOf(GuildId, BoardChannelId)), h.Service);
            await command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscoreboard <#12>", 60, 999, sent).Object, context);
            Assert.AreEqual(1, board.Sends.Count);

            await command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscoreboard off", 60, 999, sent).Object, context);
            Assert.IsNull(h.Database.GuildSettings.Single().ReactionHighscoreBoardChannelId);

            await h.Service.HandleReactionAsync(h.Add());
            await Task.Delay(50);
            Assert.AreEqual(1, board.Sends.Count);
            Assert.AreEqual(0, board.Edits.Count, "While off, the post is left untouched.");
        }

        // --- admin commands ---

        [TestMethod]
        public async Task TrackCommand_AddValidation_Cap_Duplicate_Remove_List_Clear()
        {
            var h = new Harness(new ReactionHighscoresSettings { MaxTrackedEmojisPerGuild = 2 });
            h.Gateway.GuildEmojis.Add((GuildId, 123456789012345678UL));
            var sent = new List<string>();
            var context = DiscordTestDoubles.CreateContext(h.Database, guildOwnerId: 999);
            var command = new ReactionTrackCommand(h.Settings, h.Service, h.Gateway);
            Mock<IMessage> Run(string content)
            {
                sent.Clear();
                var message = DiscordTestDoubles.CreateGuildMessage(content, 60, 999, sent);
                command.ExecuteCommand(message.Object, context).Wait();
                return message;
            }

            Run("!reactiontrack add 🔥");
            StringAssert.Contains(sent[0], "Now tracking");
            Run("!reactiontrack add 🔥");
            StringAssert.Contains(sent[0], "already tracked");
            Run("!reactiontrack add <:pepo:123456789012345678>");
            StringAssert.Contains(sent[0], "Now tracking");
            Run("!reactiontrack add <:ghost:999999999999999999>");
            StringAssert.Contains(sent[0], "does not exist");
            Run("!reactiontrack add notanemoji");
            StringAssert.Contains(sent[0], "Usage");
            Run("!reactiontrack add 😂");
            StringAssert.Contains(sent[0], "cap");

            Run("!reactiontrack list");
            StringAssert.Contains(sent[0], "🔥");
            StringAssert.Contains(sent[0], "<:pepo:123456789012345678>");

            Run("!reactiontrack remove 🔥");
            StringAssert.Contains(sent[0], "No longer tracking");
            Run("!reactiontrack remove 🔥");
            StringAssert.Contains(sent[0], "not tracked");

            Run("!reactiontrack clear");
            Assert.AreEqual(0, h.Database.TrackedReactionEmojis.Count());

            // DM decline.
            sent.Clear();
            await command.ExecuteCommand(DiscordTestDoubles.CreateDirectMessage("!reactiontrack list", 60, sent).Object,
                DiscordTestDoubles.CreateContext(h.Database, guildId: null));
            StringAssert.Contains(sent[0], "only available in servers");
        }

        [TestMethod]
        public async Task IgnoreCommand_AddListClear_Cap_AndExclusionSuppressesThenRestores()
        {
            var h = new Harness(new ReactionHighscoresSettings { MaxExcludedMessagesPerGuild = 1 });
            h.Track();
            h.SetChannels(announcementChannel: null, boardChannel: null);
            var sent = new List<string>();
            var context = DiscordTestDoubles.CreateContext(h.Database, guildOwnerId: 999);
            var command = new ReactionHighscoreIgnoreCommand(h.Settings, h.Service);

            // Score first, then exclude: the row is retained but suppressed.
            await h.Service.HandleReactionAsync(h.Add(messageId: 100, reactor: 60));
            Assert.AreEqual(1, Peak(h, messageId: 100));

            await command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscoreignore 100", 60, 999, sent).Object, context);
            StringAssert.Contains(sent[^1], "excluded");
            await command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscoreignore 200", 60, 999, sent).Object, context);
            StringAssert.Contains(sent[^1], "cap");

            // While excluded the message scores nothing more, triggers nothing, appears nowhere.
            await h.Service.HandleReactionAsync(h.Add(messageId: 100, reactor: 61));
            Assert.AreEqual(1, h.Database.ReactionScores.Count(row => row.MessageId == 100));
            Assert.AreEqual(1, Peak(h, messageId: 100));

            await command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscoreignore list", 60, 999, sent).Object, context);
            StringAssert.Contains(sent[^1], "100");

            await command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscoreignore clear", 60, 999, sent).Object, context);
            Assert.AreEqual(0, h.Database.ExcludedReactionMessages.Count());

            // Un-excluded: the retained rows count again.
            await h.Service.HandleReactionAsync(h.Add(messageId: 100, reactor: 62));
            Assert.AreEqual(2, Peak(h, messageId: 100));
        }

        [TestMethod]
        public async Task CrossGuild_Isolation()
        {
            var h = new Harness();
            const ulong OtherGuild = 2;
            h.Track(Emoji, GuildId); // only guild 1 tracks 🔥
            var announcement = h.Gateway.AddChannel(AnnouncementChannelId);
            h.SetChannels(); // guild 1 channels
            h.Gateway.UserNames[AuthorId] = "alice";

            // The same emoji in another guild is untracked there: no write, no post.
            await h.Service.HandleReactionAsync(h.Add(guildId: OtherGuild, messageId: 300, reactor: 60));
            Assert.AreEqual(0, h.Database.ReactionScores.Count(row => row.GuildId == OtherGuild));
            Assert.AreEqual(0, h.Database.ReactionHighscores.Count(row => row.GuildId == OtherGuild));
            Assert.AreEqual(0, announcement.Sends.Count);

            // Guild 1 scores and announces normally.
            await h.Service.HandleReactionAsync(h.Add(reactor: 60));
            Assert.AreEqual(1, Peak(h));
            Assert.AreEqual(1, announcement.Sends.Count);

            // The other guild's on-demand board sees nothing of guild 1.
            var sent = new List<string>();
            var command = new ReactionHighscoresCommand(h.Service, h.Settings);
            await command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscores", 60, 999, sent, guildId: OtherGuild).Object,
                DiscordTestDoubles.CreateContext(h.Database, guildOwnerId: 999, guildId: OtherGuild));
            StringAssert.Contains(sent[0], "No emojis are tracked");

            // Both guilds track the emoji; an exclusion in guild 1 suppresses nothing in guild 2.
            h.Track(Emoji, OtherGuild);
            h.Exclude(MessageId, GuildId);
            await h.Service.HandleReactionAsync(h.Add(reactor: 61)); // excluded in guild 1
            Assert.AreEqual(1, Peak(h), "Exclusion in guild 1 still suppresses guild 1.");
            await h.Service.HandleReactionAsync(h.Add(guildId: OtherGuild, messageId: 300, reactor: 60)); // same emoji, other guild
            Assert.AreEqual(1, h.Database.ReactionHighscores.Single(row => row.GuildId == OtherGuild).PeakScore);

            // Guild 1's board shows neither the other guild's message nor its own excluded one.
            string guild1Board = await h.Service.RenderOnDemandBoardAsync(GuildId, null, 10);
            Assert.IsFalse(guild1Board.Contains("/300", StringComparison.Ordinal), "Another guild's message leaks into this board.");
            string guild2Board = await h.Service.RenderOnDemandBoardAsync(OtherGuild, null, 10);
            StringAssert.Contains(guild2Board, "/300");
        }

        /// <summary>Advances the fake clock in small steps, firing pending timers, without asserting a condition.</summary>
        private static async Task Pump(FakeTimeProvider time, int steps = 6)
        {
            for (int i = 0; i < steps; i++)
            {
                await Task.Delay(25);
                time.Advance(TimeSpan.FromSeconds(5));
            }
        }

        [TestMethod]
        public async Task ChannelCommand_SetShowOff_Validation()
        {
            var h = new Harness();
            var sent = new List<string>();
            var context = DiscordTestDoubles.CreateContext(h.Database, guildOwnerId: 999);
            var lookup = new Mock<IGuildChannelLookup>();
            lookup.Setup(l => l.IsTextChannelOf(GuildId, 11UL)).Returns(true);
            var command = new ReactionHighscoreChannelCommand(lookup.Object);

            await command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscorechannel", 60, 999, sent).Object, context);
            StringAssert.Contains(sent[^1], "not announced");

            await command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscorechannel <#11>", 60, 999, sent).Object, context);
            StringAssert.Contains(sent[^1], "<#11>");
            Assert.AreEqual(11UL, h.Database.GuildSettings.Single().ReactionHighscoreChannelId);

            await command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscorechannel <#77>", 60, 999, sent).Object, context);
            StringAssert.Contains(sent[^1], "not a text channel");

            await command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscorechannel off", 60, 999, sent).Object, context);
            Assert.IsNull(h.Database.GuildSettings.Single().ReactionHighscoreChannelId);
        }

        [TestMethod]
        public void CommandContract_TiersAndRegistration()
        {
            var service = new CommandService();
            Assert.IsTrue(service.TryGetCommand("!reactionhighscores", "!", out ICommand? board));
            Assert.AreEqual(PermissionTier.Everyone, board!.DefaultPermissionTier);
            Assert.IsNull(board.ApplicationCommand, "The on-demand board stays text-only (community-facing).");

            foreach (string name in new[] { "reactiontrack", "reactionhighscoreignore", "reactionhighscorechannel", "reactionhighscoreboard" })
            {
                Assert.IsTrue(service.TryGetCommand($"!{name}", "!", out ICommand? command), name);
                Assert.AreEqual(PermissionTier.Admin, command!.DefaultPermissionTier, name);
                Assert.IsNotNull(command.ApplicationCommand, $"{name} is slash-eligible.");
            }
        }

        // --- settings & logs ---

        [TestMethod]
        public void Settings_DefaultsAndParsing()
        {
            var defaults = ReactionHighscoresSettings.FromConfiguration(null);
            Assert.AreEqual(20, defaults.MaxTrackedEmojisPerGuild);
            Assert.AreEqual(100, defaults.MaxExcludedMessagesPerGuild);
            Assert.AreEqual(10, defaults.TopCount);
            Assert.AreEqual(5, defaults.BoardTopCount);
            Assert.AreEqual(TimeSpan.FromSeconds(30), defaults.PostEditMinInterval);
            Assert.AreEqual(TimeSpan.FromMinutes(60), defaults.BoardRefreshInterval);

            var invalid = ReactionHighscoresSettings.FromConfiguration(Config(new Dictionary<string, string?>
            {
                ["ReactionHighscores:TopCount"] = "-3"
            }));
            Assert.AreEqual(defaults.TopCount, invalid.TopCount);

            var custom = ReactionHighscoresSettings.FromConfiguration(Config(new Dictionary<string, string?>
            {
                ["ReactionHighscores:PostEditMinIntervalSeconds"] = "10"
            }));
            Assert.AreEqual(TimeSpan.FromSeconds(10), custom.PostEditMinInterval);
        }

        [TestMethod]
        public async Task Logs_CarryNoContent()
        {
            var h = new Harness();
            h.Track();
            var announcement = h.Gateway.AddChannel(AnnouncementChannelId);
            h.SetChannels(boardChannel: null);
            h.Gateway.UserNames[AuthorId] = "alice-secret-name";

            await h.Service.HandleReactionAsync(h.Add());

            Assert.IsTrue(h.Logger.Messages.Count > 0);
            foreach (string line in h.Logger.Messages)
            {
                Assert.IsFalse(line.Contains("alice-secret-name", StringComparison.Ordinal), "No author name in logs.");
                Assert.IsFalse(line.Contains("discord.com/channels", StringComparison.Ordinal), "No jump link in logs.");
            }
        }
        private static IConfiguration Config(Dictionary<string, string?> values) =>
            new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }
}
