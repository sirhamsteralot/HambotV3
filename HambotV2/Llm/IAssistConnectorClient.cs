using System.Text.Json;
using HambotV2.Connections;
using Microsoft.Extensions.Logging;

namespace HambotV2.Llm
{
    /// <summary>
    /// One tool invocation result from an external MCP connector.
    /// </summary>
    internal sealed record AssistConnectorToolResult(bool Success, string Content);

    /// <summary>
    /// The seam for invoking tools on external MCP connectors registered via <c>!assistconnector</c>
    /// (FR-252). Implementations connect to the connector's MCP server, discover its tools, and
    /// call them on the user's behalf. Behind an interface so the assist is unit-testable.
    /// </summary>
    internal interface IAssistConnectorClient
    {
        /// <summary>Lists the tools available on the named connector; empty when unreachable.</summary>
        Task<IReadOnlyList<string>> ListToolsAsync(DatabaseContext.AssistConnector connector, string? token, CancellationToken cancellationToken = default);

        /// <summary>Calls a tool on the named connector; returns failure when unreachable or the tool errors.</summary>
        Task<AssistConnectorToolResult> CallToolAsync(DatabaseContext.AssistConnector connector, string? token, string toolName, string argumentsJson, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// HTTP-based MCP connector client: sends JSON-RPC 2.0 requests to the connector's URL using
    /// the streamable HTTP transport (POST with JSON body). Implements the minimal MCP message
    /// set: initialize, tools/list, tools/call. Tokens are sent as bearer credentials.
    /// </summary>
    internal sealed class HttpAssistConnectorClient : IAssistConnectorClient
    {
        private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(30) };
        private readonly ILogger<HttpAssistConnectorClient> _logger;

        public HttpAssistConnectorClient(ILogger<HttpAssistConnectorClient> logger)
        {
            _logger = logger;
        }

        public async Task<IReadOnlyList<string>> ListToolsAsync(DatabaseContext.AssistConnector connector, string? token, CancellationToken cancellationToken = default)
        {
            try
            {
                await InitializeAsync(connector, token, cancellationToken);
                JsonElement? response = await SendRpcAsync(connector, token, "tools/list", null, cancellationToken);
                if (response is null || !response.Value.TryGetProperty("result", out var result) || !result.TryGetProperty("tools", out var tools))
                    return [];
                return tools.EnumerateArray()
                    .Select(t => t.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "")
                    .Where(n => n.Length > 0)
                    .ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "MCP connector '{Name}' tools/list failed.", connector.Name);
                return [];
            }
        }

        public async Task<AssistConnectorToolResult> CallToolAsync(DatabaseContext.AssistConnector connector, string? token, string toolName, string argumentsJson, CancellationToken cancellationToken = default)
        {
            try
            {
                await InitializeAsync(connector, token, cancellationToken);

                JsonDocument? args = null;
                try { args = JsonDocument.Parse(argumentsJson); } catch (JsonException) { /* use empty args */ }

                var parameters = args is null
                    ? new Dictionary<string, object?> { ["name"] = toolName, ["arguments"] = new Dictionary<string, object?>() }
                    : new Dictionary<string, object?> { ["name"] = toolName, ["arguments"] = args.RootElement };

                JsonElement? response = await SendRpcAsync(connector, token, "tools/call", parameters, cancellationToken);
                if (response is null)
                    return new AssistConnectorToolResult(false, "Connector unreachable.");

                if (response.Value.TryGetProperty("error", out var error))
                    return new AssistConnectorToolResult(false, $"Tool error: {error.GetProperty("message").GetString()}");

                if (response.Value.TryGetProperty("result", out var result) && result.TryGetProperty("content", out var content))
                {
                    var texts = content.EnumerateArray()
                        .Where(c => c.TryGetProperty("type", out var t) && t.GetString() == "text")
                        .Select(c => c.TryGetProperty("text", out var text) ? text.GetString() ?? "" : "");
                    return new AssistConnectorToolResult(true, string.Join("\n", texts));
                }

                return new AssistConnectorToolResult(true, "Tool called successfully.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "MCP connector '{Name}' tools/call '{Tool}' failed.", connector.Name, toolName);
                return new AssistConnectorToolResult(false, $"Connector error: {ex.Message}");
            }
        }

        private async Task InitializeAsync(DatabaseContext.AssistConnector connector, string? token, CancellationToken cancellationToken)
        {
            await SendRpcAsync(connector, token, "initialize", new Dictionary<string, object?>
            {
                ["protocolVersion"] = "2025-03-26",
                ["capabilities"] = new Dictionary<string, object?>(),
                ["clientInfo"] = new Dictionary<string, object?> { ["name"] = "hambot-assist", ["version"] = BotVersion.Current }
            }, cancellationToken);
        }

        private async Task<JsonElement?> SendRpcAsync(DatabaseContext.AssistConnector connector, string? token, string method, object? parameters, CancellationToken cancellationToken)
        {
            var request = new Dictionary<string, object?>
            {
                ["jsonrpc"] = "2.0",
                ["id"] = Guid.NewGuid().ToString("N")[..8],
                ["method"] = method
            };
            if (parameters is not null)
                request["params"] = parameters;

            using var message = new HttpRequestMessage(HttpMethod.Post, connector.Url);
            message.Content = new StringContent(JsonSerializer.Serialize(request), System.Text.Encoding.UTF8, "application/json");
            message.Headers.Accept.ParseAdd("application/json, text/event-stream");
            if (!string.IsNullOrWhiteSpace(token))
                message.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

            using var response = await Client.SendAsync(message, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;

            string body = await response.Content.ReadAsStringAsync(cancellationToken);

            // Streamable HTTP may return SSE format; extract the JSON from the data: line.
            if (body.Contains("data:", StringComparison.Ordinal))
            {
                foreach (string line in body.Split('\n'))
                {
                    if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        body = line[5..].Trim();
                        break;
                    }
                }
            }

            try
            {
                using var doc = JsonDocument.Parse(body);
                return doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
