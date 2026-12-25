using Discord;

namespace HambotV2.Commands
{
    /// <summary>One non-gateway invocation through the real command pipeline; a guild channel carries the guild scope, anything else runs in the DM scope.</summary>
    /// <param name="OriginChannel">The origin channel; guild data and audit ids flow through, replies are captured.</param>
    /// <param name="CommandLine">The equivalent text command line without identifier, e.g. <c>userpermission &lt;@1&gt; 2</c>.</param>
    /// <param name="Timestamp">When the invocation happened; reminder scheduling uses it.</param>
    /// <param name="OperatorAgentUserId">The Discord id granted tier-4 authority for this invocation (the MCP run_command tool); null keeps the invoking user's real tiers.</param>
    internal sealed record VirtualCommandInvocation(IUser Author, IMessageChannel OriginChannel, string CommandLine, DateTimeOffset Timestamp, ulong? OperatorAgentUserId = null);

    /// <summary>One captured reply: the text plus any components the command attached (e.g. help's pagination buttons) so the origin can re-post it intact.</summary>
    internal sealed record VirtualCommandReply(string Text, MessageComponent? Components);

    /// <summary>The pipeline outcome plus every reply the pipeline sent, in order — nothing is posted to the origin channel.</summary>
    internal sealed record VirtualCommandResult(CommandOutcome Outcome, IReadOnlyList<VirtualCommandReply> Replies);

    internal interface IVirtualCommandRunner
    {
        Task<VirtualCommandResult> RunAsync(VirtualCommandInvocation invocation);
    }

    /// <summary>Runs invocations through the real pipeline exactly like the gateway path (transient handler per invocation, guild identifier prefixed) and captures the replies instead of posting them; consumed by the slash surface and the MCP <c>run_command</c> tool.</summary>
    internal sealed class VirtualCommandRunner : IVirtualCommandRunner
    {
        private readonly IGuildSettingsService _guildSettingsService;
        private readonly IServiceProvider _serviceProvider;

        public VirtualCommandRunner(IGuildSettingsService guildSettingsService, IServiceProvider serviceProvider)
        {
            _guildSettingsService = guildSettingsService;
            _serviceProvider = serviceProvider;
        }

        public async Task<VirtualCommandResult> RunAsync(VirtualCommandInvocation invocation)
        {
            var channel = invocation.OriginChannel is IGuildChannel
                ? new VirtualGuildCommandChannel(invocation.OriginChannel)
                : new VirtualCommandChannel(invocation.OriginChannel);

            // Prefix the guild's effective identifier so the pipeline resolves the command exactly as for a text message.
            string identifier = invocation.OriginChannel is IGuildChannel guildChannel
                ? _guildSettingsService.GetCommandIdentifier(guildChannel.GuildId)
                : _guildSettingsService.GlobalCommandIdentifier;

            string content = string.IsNullOrWhiteSpace(invocation.CommandLine)
                ? identifier
                : $"{identifier}{invocation.CommandLine.TrimStart()}";

            var message = new VirtualCommandMessage(invocation.Author, channel, content, invocation.Timestamp, invocation.OperatorAgentUserId);

            using var handler = _serviceProvider.GetService<ICommandHandler>();
            if (handler is null)
                throw new InvalidOperationException("No command handler is registered to serve virtual invocations.");

            CommandOutcome outcome = await handler.HandleCommand(message);
            return new VirtualCommandResult(outcome, channel.SentMessages);
        }
    }
}
