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
    /// the peak-ranked boards, the admin commands, and the throttle with deferred coalesced edits — all
    /// over InMemory + FakeTimeProvider + a fake gateway seam.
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
            private static ulong _nextPostId = 1000; // shared so post ids are unique across fake channels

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
            public Dictionary<ulong, string> RestUserNames { get; } = new(); // the REST fallback behind a cache miss
            public Dictionary<(ulong Guild, ulong User), string> Nicknames { get; } = new();
            public HashSet<ulong> BotUsers { get; } = new();
            public HashSet<(ulong Guild, ulong Emoji)> GuildEmojis { get; } = new();
            public Dictionary<(ulong Channel, ulong Message), ReactionMessageSnapshot?> FetchResults { get; } = new();
            public Dictionary<(ulong Channel, ulong Message, string Emoji), List<ulong>> ReactionUsers { get; } = new();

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

            public Task<string?> GetDisplayNameAsync(ulong guildId, ulong userId, CancellationToken cancellationToken = default)
            {
                string? username = UserNames.TryGetValue(userId, out string? name) ? name
                    : RestUserNames.TryGetValue(userId, out string? restName) ? restName : null;
                if (username is null)
                    return Task.FromResult<string?>(null);
                return Task.FromResult<string?>(Nicknames.TryGetValue((guildId, userId), out string? nickname)
                    ? $"{nickname} ({username})" : username);
            }

            public Task<bool> IsBotUserAsync(ulong userId, CancellationToken cancellationToken = default) =>
                Task.FromResult(BotUsers.Contains(userId));

            public bool IsGuildEmoji(ulong guildId, ulong emojiId) => GuildEmojis.Contains((guildId, emojiId));

            public Task<IReadOnlyList<ulong>> GetHumanReactorIdsAsync(ulong channelId, ulong messageId, string emojiKey, CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<ulong>>(ReactionUsers.TryGetValue((channelId, messageId, emojiKey), out List<ulong>? ids)
                    ? ids.Where(id => !BotUsers.Contains(id)).ToList()
                    : []);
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

            public void Group(string alias, string group, ulong guildId = GuildId)
            {
                Database.TrackedReactionEmojiAliases.Add(new DatabaseContext.TrackedReactionEmojiAlias { GuildId = guildId, AliasKey = alias, GroupKey = group });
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

            public void Fetchable(ulong channelId, ulong messageId, ulong authorId = AuthorId, ulong guildId = GuildId)
            {
                Gateway.FetchResults[(channelId, messageId)] = new ReactionMessageSnapshot(guildId, channelId, messageId, authorId);
            }

            // The helpers keep the fake's reactor list in sync, the way Discord's message state would.
            public ReactionEvent Add(ulong messageId = MessageId, string emoji = Emoji, ulong reactor = 60, bool reactorBot = false, ulong authorId = AuthorId, ulong channelId = ChannelId, ulong guildId = GuildId)
            {
                if (!Gateway.ReactionUsers.TryGetValue((channelId, messageId, emoji), out List<ulong>? list))
                    Gateway.ReactionUsers[(channelId, messageId, emoji)] = list = [];
                if (!list.Contains(reactor))
                    list.Add(reactor);
                return new(guildId, channelId, messageId, authorId, emoji, reactor, reactorBot, true);
            }

            public ReactionEvent Remove(ulong messageId = MessageId, string emoji = Emoji, ulong reactor = 60, ulong channelId = ChannelId, ulong guildId = GuildId)
            {
                if (Gateway.ReactionUsers.TryGetValue((channelId, messageId, emoji), out List<ulong>? list))
                    list.Remove(reactor);
                return new(guildId, channelId, messageId, AuthorId, emoji, reactor, false, false);
            }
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
        public async Task IntakeGates_BotReactor_Excluded_DmOrUnfetchable()
        {
            var h = new Harness();
            h.Track();
            h.SetChannels();
            h.Gateway.AddChannel(AnnouncementChannelId);
            h.Fetchable(ChannelId, MessageId);
            h.Gateway.BotUsers.Add(61);
            h.Exclude(102);
            h.Fetchable(ChannelId, 102);

            await h.Service.HandleReactionAsync(h.Add(reactorBot: true, reactor: 61));                 // bot reactor
            await h.Service.HandleReactionAsync(h.Add(messageId: 102));                                 // excluded message
            await h.Service.ProcessReactionEventAsync(ChannelId, 999, Emoji, 60, added: true);          // unfetchable (DM/unknown)

            Assert.AreEqual(0, h.Database.ReactionScores.Count());
            Assert.AreEqual(0, h.Database.ReactionHighscores.Count());
        }

        [TestMethod]
        public async Task BotAuthoredMessage_ReactionsScore()
        {
            var h = new Harness();
            h.Track();
            var announcement = h.Gateway.AddChannel(AnnouncementChannelId);
            h.SetChannels(boardChannel: null);
            h.Gateway.BotUsers.Add(AuthorId); // the post's author is a bot — reactions to it still count

            await h.Service.HandleReactionAsync(h.Add(reactor: 60));

            Assert.AreEqual(1, h.Database.ReactionScores.Count());
            Assert.AreEqual(1, Peak(h));
            Assert.AreEqual(1, announcement.Sends.Count);
        }

        [TestMethod]
        public async Task AuthorSelfReaction_NeverScoresPeaksOrAnnounces()
        {
            var h = new Harness();
            h.Track();
            var announcement = h.Gateway.AddChannel(AnnouncementChannelId);
            h.SetChannels(boardChannel: null);

            // The author's own reaction is dropped entirely: no score row, no peak row, no post.
            await h.Service.HandleReactionAsync(h.Add(reactor: AuthorId));
            Assert.AreEqual(0, h.Database.ReactionScores.Count());
            Assert.AreEqual(0, h.Database.ReactionHighscores.Count());
            Assert.AreEqual(0, announcement.Sends.Count);

            // A real reactor afterwards counts as 1, not 2 — the self-reaction left no trace.
            await h.Service.HandleReactionAsync(h.Add(reactor: 60));
            Assert.AreEqual(1, h.Database.ReactionScores.Count());
            Assert.AreEqual(1, Peak(h));
            Assert.AreEqual(1, announcement.Sends.Count);

            // A self-reaction removal changes nothing either.
            await h.Service.HandleReactionAsync(h.Remove(reactor: AuthorId));
            Assert.AreEqual(1, h.Database.ReactionScores.Count());
            Assert.AreEqual(1, Peak(h));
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
        public async Task SameReactor_MultipleEmojisOfOneGroup_CountsOnce()
        {
            var h = new Harness();
            h.Track();
            h.Group("😂", Emoji);
            h.SetChannels(announcementChannel: null, boardChannel: null);

            // One user reacting with several emojis of the same group is a single vote:
            // one row per actual reaction, but the live score counts distinct reactors over the group.
            await h.Service.HandleReactionAsync(h.Add(emoji: "😂", reactor: 60));
            await h.Service.HandleReactionAsync(h.Add(reactor: 60)); // canonical, same reactor

            Assert.AreEqual(2, h.Database.ReactionScores.Count());
            Assert.AreEqual(1, Peak(h));

            // Removing one of the group's emojis does not decrement while another remains:
            // reactor 60 still votes via 🔥, so reactor 62's add raises the live score to 3.
            await h.Service.HandleReactionAsync(h.Add(reactor: 61));
            Assert.AreEqual(2, Peak(h));
            await h.Service.HandleReactionAsync(h.Remove(emoji: "😂", reactor: 60));
            Assert.AreEqual(2, h.Database.ReactionScores.Count(), "The 🔥 row of reactor 60 remains.");
            await h.Service.HandleReactionAsync(h.Add(reactor: 62));
            Assert.AreEqual(3, Peak(h), "Reactor 60 is still counted via the remaining group emoji.");

            // Removing the last group emoji of a reactor does decrement.
            await h.Service.HandleReactionAsync(h.Remove(reactor: 60));
            await h.Service.HandleReactionAsync(h.Add(reactor: 63));
            Assert.AreEqual(3, Peak(h), "Live dropped back to 3 (61, 62, 63); the peak stays at 3.");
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
        public async Task BoardChannelSwitch_PostsFreshBoardInNewChannel()
        {
            var h = new Harness();
            h.Track();
            var board = h.Gateway.AddChannel(BoardChannelId);
            var other = h.Gateway.AddChannel(13);
            h.SetChannels(announcementChannel: null);

            var sent = new List<string>();
            var context = DiscordTestDoubles.CreateContext(h.Database, guildOwnerId: 999);
            var lookup = new Mock<IGuildChannelLookup>();
            lookup.Setup(l => l.IsTextChannelOf(GuildId, BoardChannelId)).Returns(true);
            lookup.Setup(l => l.IsTextChannelOf(GuildId, 13UL)).Returns(true);
            var command = new ReactionHighscoreBoardCommand(lookup.Object, h.Service);

            await command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscoreboard <#12>", 60, 999, sent).Object, context);
            Assert.AreEqual(1, board.Sends.Count);
            ulong originalPostId = h.Database.GuildSettings.Single().ReactionHighscoreBoardMessageId!.Value;

            // Delete the post, then switch channels: a fresh post is created in the new channel.
            board.DeletedPosts.Add(originalPostId);
            await command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactionhighscoreboard <#13>", 60, 999, sent).Object, context);

            Assert.AreEqual(13UL, h.Database.GuildSettings.Single().ReactionHighscoreBoardChannelId);
            Assert.AreEqual(1, other.Sends.Count, "A new board post is created in the new channel.");
            StringAssert.Contains(other.Sends[0].Content, "🔥 highscores");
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
        public async Task TrackCommand_Add_Duplicate_Cap_AndValidation()
        {
            var h = new Harness(new ReactionHighscoresSettings { MaxTrackedEmojisPerGuild = 2 });
            var sent = new List<string>();
            var context = DiscordTestDoubles.CreateContext(h.Database, guildOwnerId: 999);
            var command = new ReactionTrackCommand(h.Settings, h.Service);
            void Run(string content)
            {
                sent.Clear();
                command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage(content, 60, 999, sent).Object, context).Wait();
            }

            Run("!reactiontrack 🔥");
            StringAssert.Contains(sent[0], "Now tracking");
            Run("!reactiontrack 🔥");
            StringAssert.Contains(sent[0], "already tracked");
            // A custom emoji of another server is accepted (nitro users can use it) — only the mention format is validated.
            Run("!reactiontrack <:pepo:123456789012345678>");
            StringAssert.Contains(sent[0], "Now tracking");
            Run("!reactiontrack notanemoji");
            StringAssert.Contains(sent[0], "Usage");
            Run("!reactiontrack 😂");
            StringAssert.Contains(sent[0], "cap");

            // DM decline.
            sent.Clear();
            await command.ExecuteCommand(DiscordTestDoubles.CreateDirectMessage("!reactiontrack 🔥", 60, sent).Object,
                DiscordTestDoubles.CreateContext(h.Database, guildId: null));
            StringAssert.Contains(sent[0], "only available in servers");
        }

        [TestMethod]
        public async Task TrackCommand_GroupsAliasUnderTrackedEmoji()
        {
            var h = new Harness(new ReactionHighscoresSettings { MaxTrackedEmojisPerGuild = 1 });
            h.Track();
            var sent = new List<string>();
            var context = DiscordTestDoubles.CreateContext(h.Database, guildOwnerId: 999);
            var command = new ReactionTrackCommand(h.Settings, h.Service);
            void Run(string content)
            {
                sent.Clear();
                command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage(content, 60, 999, sent).Object, context).Wait();
            }

            Run("!reactiontrack 😂 <:kekw:123456789012345678>");   // group emoji not tracked
            StringAssert.Contains(sent[0], "not tracked");
            Run("!reactiontrack 🔥 🔥");                            // an emoji cannot be its own alias
            StringAssert.Contains(sent[0], "under itself");
            Run("!reactiontrack 🔥 <:kekw:123456789012345678>");    // foreign custom emoji as alias: fine
            StringAssert.Contains(sent[0], "Now grouping");
            var alias = h.Database.TrackedReactionEmojiAliases.Single();
            Assert.AreEqual("<:kekw:123456789012345678>", alias.AliasKey);
            Assert.AreEqual(Emoji, alias.GroupKey);
            Run("!reactiontrack 🔥 <:kekw:123456789012345678>");    // duplicate alias
            StringAssert.Contains(sent[0], "already grouped");
            Run("!reactiontrack 🔥 <:pepo:123456789012345679>");    // alias cap (same value as the group cap)
            StringAssert.Contains(sent[0], "cap");
        }

        [TestMethod]
        public async Task UntrackCommand_RemovesGroupWithAliases_OrSingleAlias()
        {
            var h = new Harness(new ReactionHighscoresSettings { MaxTrackedEmojisPerGuild = 2 });
            h.Track();
            h.Track("😂");
            h.Group("<:kekw:123456789012345678>", Emoji);
            var sent = new List<string>();
            var context = DiscordTestDoubles.CreateContext(h.Database, guildOwnerId: 999);
            var untrack = new ReactionUntrackCommand(h.Service);
            var track = new ReactionTrackCommand(h.Settings, h.Service);
            void Run(ICommand command, string content)
            {
                sent.Clear();
                command.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage(content, 60, 999, sent).Object, context).Wait();
            }

            // An emoji tracked as its own group cannot be added as an alias.
            Run(track, "!reactiontrack 🔥 😂");
            StringAssert.Contains(sent[0], "already tracked as its own emoji");

            Run(untrack, "!reactionuntrack <:kekw:123456789012345678>");
            StringAssert.Contains(sent[0], "No longer grouping");
            Assert.AreEqual(0, h.Database.TrackedReactionEmojiAliases.Count());
            Assert.AreEqual(2, h.Database.TrackedReactionEmojis.Count());

            h.Group("<:pepo:123456789012345679>", Emoji);
            Run(untrack, "!reactionuntrack 🔥");
            StringAssert.Contains(sent[0], "No longer tracking 🔥");
            StringAssert.Contains(sent[0], "alias");
            Assert.AreEqual(1, h.Database.TrackedReactionEmojis.Count());
            Assert.AreEqual(0, h.Database.TrackedReactionEmojiAliases.Count());

            Run(untrack, "!reactionuntrack 🔥");
            StringAssert.Contains(sent[0], "not tracked");
        }

        [TestMethod]
        public async Task TrackListAndClear_Commands()
        {
            var h = new Harness();
            var sent = new List<string>();
            var context = DiscordTestDoubles.CreateContext(h.Database, guildOwnerId: 999);
            var list = new ReactionTrackListCommand(h.Settings);
            var clear = new ReactionTrackClearCommand(h.Service);

            await list.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactiontracklist", 60, 999, sent).Object, context);
            StringAssert.Contains(sent[0], "No emojis are tracked");

            h.Track();
            h.Group("<:kekw:123456789012345678>", Emoji);
            sent.Clear();
            await list.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactiontracklist", 60, 999, sent).Object, context);
            StringAssert.Contains(sent[0], "Tracked emojis (1/20)");
            StringAssert.Contains(sent[0], $"{Emoji} (grouped: <:kekw:123456789012345678>)");

            await clear.ExecuteCommand(DiscordTestDoubles.CreateGuildMessage("!reactiontrackclear", 60, 999, sent).Object, context);
            StringAssert.Contains(sent[^1], "Cleared all 1 tracked emoji(s) and 1 grouped alias(es)");
            Assert.AreEqual(0, h.Database.TrackedReactionEmojis.Count());
            Assert.AreEqual(0, h.Database.TrackedReactionEmojiAliases.Count());

            // DM decline.
            sent.Clear();
            await list.ExecuteCommand(DiscordTestDoubles.CreateDirectMessage("!reactiontracklist", 60, sent).Object,
                DiscordTestDoubles.CreateContext(h.Database, guildId: null));
            StringAssert.Contains(sent[0], "only available in servers");
        }

        [TestMethod]
        public async Task AuthorName_PrefersGuildNickname_WithUsernameAfterIt()
        {
            var h = new Harness();
            h.Track();
            var announcement = h.Gateway.AddChannel(AnnouncementChannelId);
            h.SetChannels(boardChannel: null);
            h.Gateway.UserNames[AuthorId] = "alice";
            h.Gateway.Nicknames[(GuildId, AuthorId)] = "Al";

            await h.Service.HandleReactionAsync(h.Add(reactor: 60));

            StringAssert.Contains(announcement.Sends[0].Content, "Al (alice)");
            StringAssert.Contains((await h.Service.RenderOnDemandBoardAsync(GuildId, null, 10)), "Al (alice)");
        }

        [TestMethod]
        public async Task AuthorName_FallsBackToRest_WhenNotCached()
        {
            var h = new Harness();
            h.Track();
            var announcement = h.Gateway.AddChannel(AnnouncementChannelId);
            h.SetChannels(boardChannel: null);
            const ulong UncachedAuthor = 77;
            h.Gateway.RestUserNames[UncachedAuthor] = "rest-resolved-name"; // not in the cache, resolvable via REST

            await h.Service.HandleReactionAsync(h.Add(authorId: UncachedAuthor, reactor: 60));

            StringAssert.Contains(announcement.Sends[0].Content, "rest-resolved-name");
            Assert.IsFalse(announcement.Sends[0].Content.Contains("unknown user", StringComparison.Ordinal));
        }

        [TestMethod]
        public async Task EveryEvent_ReconcilesCurrentValidReactions_AsPeak()
        {
            var h = new Harness();
            h.Track();
            var announcement = h.Gateway.AddChannel(AnnouncementChannelId);
            h.SetChannels(boardChannel: null);
            h.Gateway.BotUsers.Add(99);
            // The message already had these reactions (feature added later / bot was offline); 62 reacts now.
            h.Gateway.ReactionUsers[(ChannelId, MessageId, Emoji)] = [60, 61, AuthorId, 99, 62];

            await h.Service.HandleReactionAsync(h.Add(reactor: 62));

            Assert.AreEqual(3, h.Database.ReactionScores.Count(), "60, 61 and 62 — not the author, not the bot.");
            Assert.AreEqual(3, Peak(h), "The current total becomes the peak.");
            StringAssert.Contains(announcement.Sends[0].Content, "**3**");
        }

        [TestMethod]
        public async Task MissedEvents_SelfHealOnTheNextEvent()
        {
            var h = new Harness();
            h.Track();
            h.SetChannels(announcementChannel: null, boardChannel: null);
            // 60 and 61 reacted while the bot was offline (no events seen); only 62's add arrives now.
            h.Gateway.ReactionUsers[(ChannelId, MessageId, Emoji)] = [60, 61, 62];

            await h.Service.HandleReactionAsync(h.Add(reactor: 62));

            Assert.AreEqual(3, h.Database.ReactionScores.Count());
            Assert.AreEqual(3, Peak(h), "The missed reactions are picked up from the current count.");
        }

        [TestMethod]
        public async Task RemovalEvent_ReconcilesToo_AndNeverLowersPeak()
        {
            var h = new Harness();
            h.Track();
            h.SetChannels(announcementChannel: null, boardChannel: null);
            h.Gateway.ReactionUsers[(ChannelId, MessageId, Emoji)] = [60, 61];

            await h.Service.HandleReactionAsync(h.Add(reactor: 60));
            await h.Service.HandleReactionAsync(h.Add(reactor: 61));
            Assert.AreEqual(2, Peak(h));

            await h.Service.HandleReactionAsync(h.Remove(reactor: 61)); // Discord's list is now just [60]

            Assert.AreEqual(1, h.Database.ReactionScores.Count());
            Assert.AreEqual(2, Peak(h), "The removal lowers the live score, never the peak.");
        }

        [TestMethod]
        public async Task DisplayEmoji_PrefersOneThatRendersInThePostingGuild()
        {
            const string Foreign = "<:kekw:111111111111111111>";   // canonical, not an emoji of this guild
            const string Local = "<:kekw:222222222222222222>";     // alias, an emoji of this guild

            var h = new Harness();
            h.Track(Foreign);
            h.Group(Local, Foreign);
            h.Gateway.GuildEmojis.Add((GuildId, 222222222222222222UL));
            var announcement = h.Gateway.AddChannel(AnnouncementChannelId);
            h.SetChannels(boardChannel: null);

            await h.Service.HandleReactionAsync(h.Add(emoji: Foreign, reactor: 60));

            StringAssert.Contains(announcement.Sends[0].Content, Local);
            Assert.IsFalse(announcement.Sends[0].Content.Contains(Foreign, StringComparison.Ordinal), "The foreign emoji must not degrade to plaintext when a local alias exists.");
            string board = await h.Service.RenderOnDemandBoardAsync(GuildId, null, 10);
            StringAssert.Contains(board, $"**{Local} highscores**");

            // Canonical renders in the guild → it stays the display, alias not needed.
            var h2 = new Harness();
            h2.Track(Local);
            h2.Group(Foreign, Local);
            h2.Gateway.GuildEmojis.Add((GuildId, 222222222222222222UL));
            await h2.Service.HandleReactionAsync(h2.Add(emoji: Local, reactor: 60));
            string board2 = await h2.Service.RenderOnDemandBoardAsync(GuildId, null, 10);
            StringAssert.Contains(board2, $"**{Local} highscores**");

            // Unicode canonical always renders as-is.
            var h3 = new Harness();
            h3.Track();
            h3.Group(Foreign, Emoji);
            await h3.Service.HandleReactionAsync(h3.Add(reactor: 60));
            string board3 = await h3.Service.RenderOnDemandBoardAsync(GuildId, null, 10);
            StringAssert.Contains(board3, $"**{Emoji} highscores**");
        }

        [TestMethod]
        public async Task GroupedAlias_ReactionsScoreOnCanonicalEmoji()
        {
            var h = new Harness();
            h.Track();
            h.Group("😂", Emoji);
            var announcement = h.Gateway.AddChannel(AnnouncementChannelId);
            h.SetChannels(boardChannel: null);

            // A reaction with the alias is stored under the raw key but scores on the canonical group.
            await h.Service.HandleReactionAsync(h.Add(emoji: "😂", reactor: 60));
            Assert.AreEqual("😂", h.Database.ReactionScores.Single().EmojiKey);
            Assert.AreEqual(1, Peak(h));
            StringAssert.Contains(announcement.Sends[0].Content, Emoji);
            Assert.IsFalse(announcement.Sends[0].Content.Contains("😂", StringComparison.Ordinal));

            // The canonical emoji still scores into the same group.
            await h.Service.HandleReactionAsync(h.Add(reactor: 61));
            Assert.AreEqual(2, h.Database.ReactionScores.Count());
            Assert.AreEqual(2, Peak(h));

            // An alias removal removes the canonical row.
            await h.Service.HandleReactionAsync(h.Remove(emoji: "😂", reactor: 60));
            Assert.AreEqual(1, h.Database.ReactionScores.Count());
            Assert.AreEqual(2, Peak(h), "The peak survives the removal.");

            // The on-demand board accepts the alias as the filter and shows the canonical section.
            string board = await h.Service.RenderOnDemandBoardAsync(GuildId, "😂", 10);
            StringAssert.Contains(board, $"**{Emoji} highscores**");

            // A genuinely untracked emoji still writes nothing.
            await h.Service.HandleReactionAsync(h.Add(emoji: "👍", reactor: 62));
            Assert.AreEqual(1, h.Database.ReactionScores.Count());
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

            // Un-excluded: the next event reconciles against Discord's current count — 60, 61 (reacted while
            // excluded) and 62 are all valid reactors now, so the peak catches up to the true total.
            await h.Service.HandleReactionAsync(h.Add(messageId: 100, reactor: 62));
            Assert.AreEqual(3, Peak(h, messageId: 100));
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

            foreach (string name in new[] { "reactiontrack", "reactionuntrack", "reactiontracklist", "reactiontrackclear", "reactionhighscoreignore", "reactionhighscorechannel", "reactionhighscoreboard" })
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
