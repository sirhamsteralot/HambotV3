using Discord;
using Discord.WebSocket;
using HambotV2.Commands;
using Microsoft.Extensions.Configuration;

namespace HambotV2.SlashCommands
{
    /// <summary>
    /// The opt-in slash surface (<c>SlashCommands:Enabled</c>): invocations run through the real command pipeline via the virtual-invocation seam. See docs/software-design.md §3.15.
    /// </summary>
    internal sealed class SlashCommandService
    {
        /// <summary>The generic error reply shared with the text pipeline: no exception details.</summary>
        internal const string GenericErrorReply = "An unexpected error occurred while executing the command. Please try again later.";

        private readonly DiscordSocketClient _client;
        private readonly ICommandService _commandService;
        private readonly IVirtualCommandRunner _virtualCommandRunner;
        private readonly ILogger<SlashCommandService> _logger;
        private bool _registered;

        public SlashCommandService(DiscordSocketClient client, ICommandService commandService, IVirtualCommandRunner virtualCommandRunner, IConfiguration configuration, ILogger<SlashCommandService> logger)
        {
            _client = client;
            _commandService = commandService;
            _virtualCommandRunner = virtualCommandRunner;
            _logger = logger;
            Enabled = ParseEnabled(configuration["SlashCommands:Enabled"]);
        }

        public bool Enabled { get; }

        public void Attach()
        {
            _client.Ready += OnReadyAsync;
            _client.SlashCommandExecuted += OnSlashCommandExecutedAsync;
        }

        private async Task OnReadyAsync()
        {
            // Ready fires on every (re)connect; register once per boot — the bulk overwrite is idempotent anyway.
            if (_registered)
                return;

            _registered = true;

            try
            {
                int count = await RegisterApplicationCommandsAsync();
                _logger.LogInformation("Registered {Count} application commands with Discord.", count);
            }
            catch (Exception ex)
            {
                // A failed registration disables the slash surface, never the bot — the text surface keeps working.
                _logger.LogCritical(ex, "Registering the application commands with Discord failed; the slash surface stays unavailable this boot.");
            }
        }

        internal async Task<int> RegisterApplicationCommandsAsync()
        {
            if (!_commandService.CommandsRegistered)
                _commandService.RegisterCommands();

            var properties = new List<ApplicationCommandProperties>();
            foreach (ICommand command in _commandService.Commands.Values.OrderBy(command => command.Name, StringComparer.Ordinal))
            {
                // Only commands that declare an ApplicationCommand register; the rest stay text-only.
                if (command.ApplicationCommand is null)
                    continue;

                if (!ApplicationCommandDefinitionFactory.TryCreate(command, out ApplicationCommandDefinition? definition, out string? error))
                    throw new InvalidOperationException(error);

                properties.Add(BuildProperties(definition));
            }

            await ((IDiscordClient)_client).BulkOverwriteGlobalApplicationCommand([.. properties]);
            return properties.Count;
        }

        private static ApplicationCommandProperties BuildProperties(ApplicationCommandDefinition definition)
        {
            // SlashCommandBuilder is Discord.Net's creation path — ApplicationCommandProperties has no public constructor.
            var builder = new SlashCommandBuilder()
                .WithName(definition.Name)
                .WithDescription(definition.Description);

            foreach (ApplicationCommandOption option in definition.Options)
            {
                builder.AddOption(new SlashCommandOptionBuilder
                {
                    Name = option.Name,
                    Description = option.Description,
                    Type = ToDiscordOptionType(option.Kind),
                    IsRequired = option.Required
                });
            }

            return builder.Build();
        }

        private static ApplicationCommandOptionType ToDiscordOptionType(ApplicationCommandOptionKind kind)
        {
            return kind switch
            {
                ApplicationCommandOptionKind.Text => ApplicationCommandOptionType.String,
                ApplicationCommandOptionKind.Integer => ApplicationCommandOptionType.Integer,
                ApplicationCommandOptionKind.User => ApplicationCommandOptionType.User,
                ApplicationCommandOptionKind.Channel => ApplicationCommandOptionType.Channel,
                _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown application-command option kind."),
            };
        }

        private async Task OnSlashCommandExecutedAsync(SocketSlashCommand command)
        {
            try
            {
                // Acknowledge immediately — the pipeline may take a moment; the deferral resolves into the followups below.
                await command.DeferAsync(ephemeral: true);

                if (!_commandService.Commands.TryGetValue(command.Data.Name, out ICommand? serviceCommand)
                    || serviceCommand.ApplicationCommand is not { } declaration)
                {
                    await command.FollowupAsync("The requested command is unavailable", ephemeral: true);
                    return;
                }

                var optionValues = command.Data.Options.ToDictionary(option => option.Name, option => (object?)option.Value);
                if (!SlashCommandLineBuilder.TryBuild(serviceCommand.Name, declaration, optionValues, out string commandLine))
                {
                    await command.FollowupAsync(GenericErrorReply, ephemeral: true);
                    return;
                }

                var invocation = new VirtualCommandInvocation(command.User, command.Channel, commandLine, command.CreatedAt);
                VirtualCommandResult result = await _virtualCommandRunner.RunAsync(invocation);

                // Replies are ephemeral — the slash surface is private to the invoker; the text surface stays public.
                foreach (VirtualCommandReply reply in result.Replies)
                    await command.FollowupAsync(reply.Text, components: reply.Components, ephemeral: true);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Application command '{CommandName}' invocation failed.", command.Data.Name);

                try
                {
                    if (command.HasResponded)
                        await command.FollowupAsync(GenericErrorReply, ephemeral: true);
                    else
                        await command.RespondAsync(GenericErrorReply, ephemeral: true);
                }
                catch (Exception replyEx)
                {
                    _logger.LogError(replyEx, "Failed to send the error reply for application command '{CommandName}'.", command.Data.Name);
                }
            }
        }

        private static bool ParseEnabled(string? configuredValue)
        {
            return bool.TryParse(configuredValue, out bool enabled) && enabled;
        }
    }
}
