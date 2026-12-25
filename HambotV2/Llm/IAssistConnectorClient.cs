using System.Collections.Concurrent;
using System.Net;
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

        /// <summary>Drops the cached MCP session for the named connector, if any — called when the connector is removed or re-registered.</summary>
        void InvalidateSession(string connectorName);
    }

    /// <summary>
    /// HTTP-based MCP connector client: sends JSON-RPC 2.0 requests to the connector's URL using
    /// the streamable HTTP transport (POST with JSON body). Implements the minimal MCP message
    /// set: initialize, notifications/initialized, tools/list, tools/call. Tokens are sent as
    /// bearer credentials. The server-issued Mcp-Session-Id is kept per connector and echoed on
    /// subsequent requests, as the streamable HTTP transport requires. A 400/404 answer (the
    /// transport's expired-session signal) drops the cached session and retries once after
    /// re-initializing, so a server restart does not kill the connector until the bot restarts.
    /// </summary>
    internal sealed class HttpAssistConnectorClient : IAssistConnectorClient
    {
        private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(30) };
        private readonly ILogger<HttpAssistConnectorClient> _logger;

        /// <summary>Per-connector MCP state: the server-issued session id (when the server issues one) and whether initialize completed.</summary>
        private sealed class ConnectorSession
        {
            public string? SessionId { get; set; }
            public bool Initialized { get; set; }
        }

        /// <summary>One JSON-RPC round trip: the HTTP status and the parsed body (null on a non-success status or an unparseable body).</summary>
        private readonly record struct RpcReply(HttpStatusCode Status, JsonElement? Body);

        /// <summary>MCP session state, keyed by connector name.</summary>
        private readonly ConcurrentDictionary<string, ConnectorSession> _sessions = new();

        public HttpAssistConnectorClient(ILogger<HttpAssistConnectorClient> logger)
        {
            _logger = logger;
        }

        public void InvalidateSession(string connectorName) => _sessions.TryRemove(connectorName, out _);

        public async Task<IReadOnlyList<string>> ListToolsAsync(DatabaseContext.AssistConnector connector, string? token, CancellationToken cancellationToken = default)
        {
            try
            {
                if (!await EnsureInitializedAsync(connector, token, cancellationToken))
                    return [];

                RpcReply reply = await SendWithSessionRetryAsync(connector, token, "tools/list", null, cancellationToken);
                JsonElement? response = reply.Body;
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
                if (!await EnsureInitializedAsync(connector, token, cancellationToken))
                    return new AssistConnectorToolResult(false, "Connector unreachable.");

                JsonDocument? args = null;
                try { args = JsonDocument.Parse(argumentsJson); } catch (JsonException) { /* use empty args */ }

                var parameters = args is null
                    ? new Dictionary<string, object?> { ["name"] = toolName, ["arguments"] = new Dictionary<string, object?>() }
                    : new Dictionary<string, object?> { ["name"] = toolName, ["arguments"] = args.RootElement };

                RpcReply reply = await SendWithSessionRetryAsync(connector, token, "tools/call", parameters, cancellationToken);
                JsonElement? response = reply.Body;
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
        /// Mcp-Session-Id when the server issues one, then sends the required
        /// notifications/initialized notification before any other request. Returns false when
        /// initialize fails or answers with a JSON-RPC error — the connector stays uninitialized
        /// (no initialized notification, no real call) so a later call retries from scratch.
        /// </summary>
        private async Task<bool> EnsureInitializedAsync(DatabaseContext.AssistConnector connector, string? token, CancellationToken cancellationToken)
        {
            if (_sessions.TryGetValue(connector.Name, out ConnectorSession? cached) && cached.Initialized)
                return true;

            RpcReply initialize = await SendRpcAsync(connector, token, "initialize", new Dictionary<string, object?>
            {
                ["protocolVersion"] = "2025-03-26",
                ["capabilities"] = new Dictionary<string, object?>(),
                ["clientInfo"] = new Dictionary<string, object?> { ["name"] = "hambot-assist", ["version"] = BotVersion.Current }
            }, cancellationToken);

            if (initialize.Body is null)
            {
                _sessions.TryRemove(connector.Name, out _);
                _logger.LogWarning("MCP connector '{Name}' initialize failed with HTTP {Status}.", connector.Name, initialize.Status);
                return false;
            }
            if (initialize.Body.Value.TryGetProperty("error", out JsonElement error))
            {
                _sessions.TryRemove(connector.Name, out _);
                _logger.LogWarning("MCP connector '{Name}' initialize returned a JSON-RPC error: {Error}.", connector.Name, error.GetRawText());
                return false;
            }

            await SendRpcAsync(connector, token, "notifications/initialized", null, cancellationToken, isNotification: true);
            _sessions.GetOrAdd(connector.Name, _ => new ConnectorSession()).Initialized = true;
            return true;
        }

        /// <summary>
        /// Sends a post-initialize request; on a 400/404 answer (the streamable HTTP transport's
        /// expired/unknown-session signal) drops the cached session, re-initializes, and retries
        /// exactly once.
        /// </summary>
        private async Task<RpcReply> SendWithSessionRetryAsync(DatabaseContext.AssistConnector connector, string? token, string method, object? parameters, CancellationToken cancellationToken)
        {
            RpcReply reply = await SendRpcAsync(connector, token, method, parameters, cancellationToken);
            if (reply.Status is not (HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
                || !_sessions.ContainsKey(connector.Name))
                return reply;

            _sessions.TryRemove(connector.Name, out _);
            if (await EnsureInitializedAsync(connector, token, cancellationToken))
                reply = await SendRpcAsync(connector, token, method, parameters, cancellationToken);
            return reply;
        }

        private async Task<RpcReply> SendRpcAsync(DatabaseContext.AssistConnector connector, string? token, string method, object? parameters, CancellationToken cancellationToken, bool isNotification = false)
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
            if (_sessions.TryGetValue(connector.Name, out ConnectorSession? session) && session.SessionId is not null)
                message.Headers.TryAddWithoutValidation("Mcp-Session-Id", session.SessionId);

            using var response = await Client.SendAsync(message, cancellationToken);

            // Keep a session id the server issues (initialize response) for subsequent requests.
            if (response.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues))
                _sessions.GetOrAdd(connector.Name, _ => new ConnectorSession()).SessionId = sessionValues.First();

            if (!response.IsSuccessStatusCode)
                return new RpcReply(response.StatusCode, null);

            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            return new RpcReply(response.StatusCode, TryParseJson(body));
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
