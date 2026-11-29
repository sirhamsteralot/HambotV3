using Discord;
using HambotV2.Connections;
using HambotV2.ReactionHighscores;
using HambotV2.SlashCommands;

namespace HambotV2.Commands.ReactionHighscoreCommands
{
    /// <summary>
    /// Shows, sets, or clears the channel of the permanent reaction-highscore board post. Setting a channel
    /// creates the post once (then edits it in place on every board change); <c>off</c> leaves the existing
    /// post untouched. Admin tier, guild-only.
    /// </summary>
    internal sealed class ReactionHighscoreBoardCommand : ICommand
    {
        private readonly IGuildChannelLookup? _channelLookup;
        private readonly ReactionHighscoreService? _service;

        public ReactionHighscoreBoardCommand(IGuildChannelLookup? channelLookup = null, ReactionHighscoreService? service = null)
        {
            _channelLookup = channelLookup;
            _service = service;
        }

        public string Name => "reactionhighscoreboard";
        public string Description => "Shows, sets, or clears the channel of the permanent reaction-highscore board post";
        public string Usage => "reactionhighscoreboard [<channel mention or id> | off]";
        public int DefaultPermissionTier => PermissionTier.Admin;
        public CommandCategory Category => CommandCategory.PermissionsAndSettings;

        /// <summary>Slash surface: the operation stays free-form so <c>off</c> and a raw channel id parse exactly as on the text surface.</summary>
        public ApplicationCommandDeclaration? ApplicationCommand =>
            ApplicationCommandDeclaration.FreeForm("Omit to show, a channel mention or id, or off");

        public async Task ExecuteCommand(IMessage message, ICommandContext context)
        {
            if (context.GuildId is not ulong guildId)
            {
                await message.Channel.SendMessageAsync("The 'reactionhighscoreboard' setting is per-server and only available in servers.");
                return;
            }

            var arguments = CommandArguments.Parse(message.Content);
            string? first = arguments.Get(0);

            var setting = await GuildSettingStore.GetOrAddAsync(context.DbContext, guildId);

            if (string.IsNullOrWhiteSpace(first))
            {
                await message.Channel.SendMessageAsync(setting.ReactionHighscoreBoardChannelId is ulong current
                    ? $"The permanent highscore board post lives in <#{current}>."
                    : "No board channel is set — there is no permanent board post (off by default).");
                return;
            }

            if (arguments.Count != 1)
            {
                await message.Channel.SendMessageAsync($"Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            if (first == "off")
            {
                setting.ReactionHighscoreBoardChannelId = null;
                await context.DbContext.SaveChangesAsync();
                await message.Channel.SendMessageAsync("The permanent board post is now OFF — the existing post is left untouched.");
                return;
            }

            if (!arguments.TryGetDiscordChannelId(0, out ulong channelId))
            {
                await message.Channel.SendMessageAsync($"'{first}' is not a channel mention or id. Usage: {context.CommandIdentifier}{Usage}");
                return;
            }

            // Null lookup keeps the registry usable in tests; production DI supplies the gateway-backed one.
            if (_channelLookup is not null && !_channelLookup.IsTextChannelOf(guildId, channelId))
            {
                await message.Channel.SendMessageAsync("That is not a text channel of this server.");
                return;
            }

            // A stored post id belongs to the old channel — switching channels starts a fresh post there.
            if (setting.ReactionHighscoreBoardChannelId != channelId)
                setting.ReactionHighscoreBoardMessageId = null;
            setting.ReactionHighscoreBoardChannelId = channelId;
            await context.DbContext.SaveChangesAsync();
            await message.Channel.SendMessageAsync($"The permanent highscore board post will live in <#{channelId}>.");

            // Create the post now (once per channel); later board changes edit it in place.
            if (_service is not null)
                await _service.RenderBoardAsync(guildId);
        }
    }
}
