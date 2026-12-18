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
    /// set: initialize, notifications/initialized, tools/list, tools/call. Tokens are sent as
    /// bearer credentials. The server-issued Mcp-Session-Id is kept per connector and echoed on
    /// subsequent requests, as the streamable HTTP transport requires.
    /// </summary>
    internal sealed class HttpAssistConnectorClient : IAssistConnectorClient
    {
        private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(30) };
        private readonly ILogger<HttpAssistConnectorClient> _logger;

        /// <summary>MCP session ids issued by initialize, keyed by connector name.</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _sessions = new();

        public HttpAssistConnectorClient(ILogger<HttpAssistConnectorClient> logger)
        {
            _logger = logger;
        }

        public async Task<IReadOnlyList<string>> ListToolsAsync(DatabaseContext.AssistConnector connector, string? token, CancellationToken cancellationToken = default)
        {
            try
            {
                await EnsureInitializedAsync(connector, token, cancellationToken);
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
                await EnsureInitializedAsync(connector, token, cancellationToken);

                JsonDocument? args = null;
                try { args = JsonDocument.Parse(argumentsJson); } catch (JsonException) { /* use empty args */ }

                var parameters = args is null
                    ? new Dictionary<string, object?> { ["name"] = toolName, ["arguments"] = new Dictionary<string, object?>() }
                    : new Dictionary<string, object?> { ["name"] = toolName, ["arguments"] = args.RootElement };

                JsonElement? response = await SendRpcAsync(connector, token, "tools/call", parameters, cancellationToken);
                if (response is null)
                    return new AssistConnectorToolResult(false, "Connector unreachable.");

                if (response.Value.TryGetProperty("error", out var error))
                {
                    // A JSON-RPC error object is not guaranteed to carry a message — fall back to
                    // the raw object instead of throwing KeyNotFoundException.
                    string detail = error.TryGetProperty("message", out var message)
                        ? message.GetString() ?? error.GetRawText()
                        : error.GetRawText();
                    return new AssistConnectorToolResult(false, $"Tool error: {detail}");
                }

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

        /// <summary>
        /// Initializes the MCP session once per connector: sends initialize, keeps the returned
        /// Mcp-Session-Id, then sends the required notifications/initialized notification before
        /// any other request. Servers that issue no session id are re-initialized per call.
        /// </summary>
        private async Task EnsureInitializedAsync(DatabaseContext.AssistConnector connector, string? token, CancellationToken cancellationToken)
        {
            if (_sessions.ContainsKey(connector.Name))
                return;

            await SendRpcAsync(connector, token, "initialize", new Dictionary<string, object?>
            {
                ["protocolVersion"] = "2025-03-26",
                ["capabilities"] = new Dictionary<string, object?>(),
                ["clientInfo"] = new Dictionary<string, object?> { ["name"] = "hambot-assist", ["version"] = BotVersion.Current }
            }, cancellationToken);

            await SendRpcAsync(connector, token, "notifications/initialized", null, cancellationToken, isNotification: true);
        }

        private async Task<JsonElement?> SendRpcAsync(DatabaseContext.AssistConnector connector, string? token, string method, object? parameters, CancellationToken cancellationToken, bool isNotification = false)
        {
            var request = new Dictionary<string, object?>
            {
                ["jsonrpc"] = "2.0",
                ["method"] = method
            };
            if (!isNotification)
                request["id"] = Guid.NewGuid().ToString("N")[..8];
            if (parameters is not null)
                request["params"] = parameters;

            using var message = new HttpRequestMessage(HttpMethod.Post, connector.Url);
            message.Content = new StringContent(JsonSerializer.Serialize(request), System.Text.Encoding.UTF8, "application/json");
            message.Headers.Accept.ParseAdd("application/json, text/event-stream");
            if (!string.IsNullOrWhiteSpace(token))
                message.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            if (_sessions.TryGetValue(connector.Name, out string? sessionId))
                message.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);

            using var response = await Client.SendAsync(message, cancellationToken);

            // Keep a session id the server issues (initialize response) for subsequent requests.
            if (response.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues))
                _sessions[connector.Name] = sessionValues.First();

            if (!response.IsSuccessStatusCode)
                return null;

            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            return TryParseJson(body);
        }

        /// <summary>
        /// Parses a response body that is either plain JSON or an SSE stream. SSE events are
        /// separated by blank lines and one event's payload can span multiple data: lines, which
        /// the spec joins with newlines — all of them are collected, not just the first.
        /// </summary>
        private static JsonElement? TryParseJson(string body)
        {
            string normalized = body.Replace("\r\n", "\n");
            foreach (string eventBlock in normalized.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
            {
                var dataLines = eventBlock.Split('\n')
                    .Where(line => line.StartsWith("data:", StringComparison.Ordinal))
                    .Select(line => line[5..].TrimStart())
                    .ToList();
                string payload = dataLines.Count > 0 ? string.Join("\n", dataLines) : eventBlock.Trim();
                if (payload.Length == 0)
                    continue;
                try
                {
                    using var doc = JsonDocument.Parse(payload);
                    return doc.RootElement.Clone();
                }
                catch (JsonException)
                {
                    // Not this event — try the next one.
                }
            }
            return null;
        }
    }
}
