using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using HambotV2.Commands;
using HambotV2.Connections;
using HambotV2.Llm;
using Microsoft.Extensions.Logging.Abstractions;

namespace BotTests
{
    /// <summary>
    /// Integration tests for <see cref="HttpAssistConnectorClient"/> and the validated download
    /// path of <see cref="HttpContentDownloader"/> against a real in-process HTTP server
    /// (HttpListener on loopback) — no external network.
    /// </summary>
    [TestClass]
    public sealed class TestAssistHttp
    {
        /// <summary>A scripted in-process HTTP server: one handler delegate per request path.</summary>
        private sealed class StubServer : IDisposable
        {
            private readonly HttpListener _listener = new();
            private readonly CancellationTokenSource _stop = new();
            private readonly Task _loop;

            public int Port { get; }
            public List<(string Method, string Path, string? SessionId, string Body)> Requests { get; } = new();

            public Func<HttpListenerContext, Task>? Handler { get; set; }

            public StubServer()
            {
                Port = FreePort();
                _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
                _listener.Start();
                _loop = Task.Run(ServeLoop);
            }

            public string Url(string path) => $"http://127.0.0.1:{Port}{path}";

            /// <summary>The most recently recorded request (the one the handler is serving).</summary>
            public (string Method, string Path, string? SessionId, string Body) LastRequest
            {
                get
                {
                    lock (Requests)
                        return Requests[^1];
                }
            }

            private static int FreePort()
            {
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                int port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                return port;
            }

            private async Task ServeLoop()
            {
                while (!_stop.IsCancellationRequested)
                {
                    HttpListenerContext context;
                    try
                    {
                        context = await _listener.GetContextAsync();
                    }
                    catch (Exception) when (_stop.IsCancellationRequested)
                    {
                        return;
                    }

                    try
                    {
                        string body = await new StreamReader(context.Request.InputStream).ReadToEndAsync();
                        lock (Requests)
                        {
                            Requests.Add((context.Request.HttpMethod, context.Request.Url?.AbsolutePath ?? "", context.Request.Headers["Mcp-Session-Id"], body));
                        }
                        if (Handler is not null)
                            await Handler(context);
                        else
                            context.Response.StatusCode = 404;
                    }
                    catch (Exception)
                    {
                        try { context.Response.StatusCode = 500; } catch (Exception) { }
                    }
                    finally
                    {
                        try { context.Response.Close(); } catch (Exception) { }
                    }
                }
            }

            public static async Task RespondJson(HttpListenerContext context, string json, string? sessionId = null, HttpStatusCode status = HttpStatusCode.OK)
            {
                if (sessionId is not null)
                    context.Response.Headers["Mcp-Session-Id"] = sessionId;
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                context.Response.StatusCode = (int)status;
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
            }

            public void Dispose()
            {
                _stop.Cancel();
                try { _listener.Stop(); } catch (Exception) { }
                try { _listener.Close(); } catch (Exception) { }
                try { _loop.Wait(TimeSpan.FromSeconds(5)); } catch (Exception) { }
                _stop.Dispose();
            }
        }

        private static DatabaseContext.AssistConnector Connector(StubServer server) => new()
        {
            Name = "stub",
            Url = server.Url("/mcp"),
            CreatedAtUtc = DateTimeOffset.UtcNow
        };

        private static string RpcResult(string id, string resultJson) =>
            $"{{\"jsonrpc\":\"2.0\",\"id\":\"{id}\",\"result\":{resultJson}}}";

        private static string RequestId(string body)
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("id", out var id) ? id.GetString() ?? "?" : "?";
        }

        [TestMethod]
        public async Task McpClient_Keeps_Session_And_Sends_Initialized_Before_Tools()
        {
            using var server = new StubServer();
            server.Handler = async context =>
            {
                string recordedBody = server.LastRequest.Body;
                using var doc = JsonDocument.Parse(recordedBody);
                string method = doc.RootElement.GetProperty("method").GetString()!;

                switch (method)
                {
                    case "initialize":
                        await StubServer.RespondJson(context, RpcResult(RequestId(recordedBody), "{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{},\"serverInfo\":{\"name\":\"stub\",\"version\":\"1\"}}"), sessionId: "sess-1");
                        break;
                    case "notifications/initialized":
                        context.Response.StatusCode = 202;
                        break;
                    case "tools/list":
                        await StubServer.RespondJson(context, RpcResult(RequestId(recordedBody), "{\"tools\":[{\"name\":\"tool-a\"}]}"));
                        break;
                    default:
                        context.Response.StatusCode = 400;
                        break;
                }
            };

            var client = new HttpAssistConnectorClient(NullLogger<HttpAssistConnectorClient>.Instance);
            var connector = Connector(server);

            IReadOnlyList<string> tools = await client.ListToolsAsync(connector, null);
            Assert.AreEqual(1, tools.Count);
            Assert.AreEqual("tool-a", tools[0]);

            // A second call reuses the session: no second initialize.
            await client.ListToolsAsync(connector, null);

            List<(string Method, string Path, string? SessionId, string Body)> requests;
            lock (server.Requests)
                requests = server.Requests.ToList();

            Assert.AreEqual(1, requests.Count(r => r.Body.Contains("\"initialize\"")), "initialize is sent once per session");
            int initializedIndex = requests.FindIndex(r => r.Body.Contains("notifications/initialized"));
            int toolsListIndex = requests.FindIndex(r => r.Body.Contains("tools/list"));
            Assert.IsTrue(initializedIndex >= 0, "notifications/initialized is sent");
            Assert.IsTrue(initializedIndex < toolsListIndex, "notifications/initialized precedes tools/list");
            Assert.IsTrue(requests.Where(r => r.Body.Contains("tools/list")).All(r => r.SessionId == "sess-1"),
                "Every post-initialize request echoes the Mcp-Session-Id");
        }

        [TestMethod]
        public async Task McpClient_Parses_Multi_Line_Sse_Data()
        {
            using var server = new StubServer();
            server.Handler = async context =>
            {
                string recordedBody = server.LastRequest.Body;
                using var doc = JsonDocument.Parse(recordedBody);
                string method = doc.RootElement.GetProperty("method").GetString()!;

                if (method == "initialize")
                {
                    await StubServer.RespondJson(context, RpcResult(RequestId(recordedBody), "{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{}}"), sessionId: "sess-1");
                    return;
                }
                if (method == "notifications/initialized")
                {
                    context.Response.StatusCode = 202;
                    return;
                }

                // The JSON-RPC response spans two data: lines of one SSE event.
                string sse = "event: message\n"
                    + "data: {\"jsonrpc\":\"2.0\",\"id\":\"" + RequestId(recordedBody) + "\",\"result\":{\"content\":[\n"
                    + "data: {\"type\":\"text\",\"text\":\"hello from sse\"}]}}\n\n";
                byte[] bytes = Encoding.UTF8.GetBytes(sse);
                context.Response.StatusCode = 200;
                context.Response.ContentType = "text/event-stream";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
            };

            var client = new HttpAssistConnectorClient(NullLogger<HttpAssistConnectorClient>.Instance);
            AssistConnectorToolResult result = await client.CallToolAsync(Connector(server), null, "tool-a", "{}");

            Assert.IsTrue(result.Success, $"The multi-line SSE response parses (got: {result.Content})");
            Assert.AreEqual("hello from sse", result.Content);
        }

        [TestMethod]
        public async Task McpClient_Tolerates_Error_Object_Without_Message()
        {
            using var server = new StubServer();
            server.Handler = async context =>
            {
                string recordedBody = server.LastRequest.Body;
                using var doc = JsonDocument.Parse(recordedBody);
                string method = doc.RootElement.GetProperty("method").GetString()!;

                if (method == "initialize")
                {
                    await StubServer.RespondJson(context, RpcResult(RequestId(recordedBody), "{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{}}"), sessionId: "sess-1");
                    return;
                }
                if (method == "notifications/initialized")
                {
                    context.Response.StatusCode = 202;
                    return;
                }

                // A JSON-RPC error with no "message" property.
                await StubServer.RespondJson(context, $"{{\"jsonrpc\":\"2.0\",\"id\":\"{RequestId(recordedBody)}\",\"error\":{{\"code\":-32000,\"data\":\"details\"}}}}");
            };

            var client = new HttpAssistConnectorClient(NullLogger<HttpAssistConnectorClient>.Instance);
            AssistConnectorToolResult result = await client.CallToolAsync(Connector(server), null, "tool-a", "{}");

            Assert.IsFalse(result.Success, "An error object yields a failure result, not an exception");
            StringAssert.Contains(result.Content, "Tool error");
        }

        [TestMethod]
        public async Task McpClient_Reinitializes_And_Retries_Once_When_The_Session_Expires()
        {
            using var server = new StubServer();
            int initializeCount = 0;
            server.Handler = async context =>
            {
                string recordedBody = server.LastRequest.Body;
                using var doc = JsonDocument.Parse(recordedBody);
                string method = doc.RootElement.GetProperty("method").GetString()!;

                switch (method)
                {
                    case "initialize":
                        initializeCount++;
                        await StubServer.RespondJson(context, RpcResult(RequestId(recordedBody), "{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{}}"), sessionId: $"sess-{initializeCount}");
                        break;
                    case "notifications/initialized":
                        context.Response.StatusCode = 202;
                        break;
                    case "tools/list":
                        // The first session is expired (server restarted); the re-initialized one works.
                        if (server.LastRequest.SessionId == "sess-1")
                        {
                            context.Response.StatusCode = 404;
                            break;
                        }
                        await StubServer.RespondJson(context, RpcResult(RequestId(recordedBody), "{\"tools\":[{\"name\":\"tool-a\"}]}"));
                        break;
                    default:
                        context.Response.StatusCode = 400;
                        break;
                }
            };

            var client = new HttpAssistConnectorClient(NullLogger<HttpAssistConnectorClient>.Instance);
            var connector = Connector(server);

            IReadOnlyList<string> tools = await client.ListToolsAsync(connector, null);

            Assert.AreEqual(1, tools.Count, "The retried call after re-initializing succeeds");
            Assert.AreEqual("tool-a", tools[0]);

            List<(string Method, string Path, string? SessionId, string Body)> requests;
            lock (server.Requests)
                requests = server.Requests.ToList();

            Assert.AreEqual(2, requests.Count(r => r.Body.Contains("\"initialize\"")), "The expired session forces one re-initialize");
            var toolsListRequests = requests.Where(r => r.Body.Contains("tools/list")).ToList();
            Assert.AreEqual(2, toolsListRequests.Count, "The failed call is retried exactly once");
            Assert.AreEqual("sess-1", toolsListRequests[0].SessionId);
            Assert.AreEqual("sess-2", toolsListRequests[1].SessionId, "The retry echoes the new session id");
        }

        [TestMethod]
        public async Task McpClient_Initialize_Error_Sends_No_Further_Requests()
        {
            using var server = new StubServer();
            server.Handler = async context =>
            {
                string recordedBody = server.LastRequest.Body;
                using var doc = JsonDocument.Parse(recordedBody);
                string method = doc.RootElement.GetProperty("method").GetString()!;

                if (method == "initialize")
                {
                    await StubServer.RespondJson(context, $"{{\"jsonrpc\":\"2.0\",\"id\":\"{RequestId(recordedBody)}\",\"error\":{{\"code\":-32000,\"message\":\"no capacity\"}}}}");
                    return;
                }
                context.Response.StatusCode = 500;
            };

            var client = new HttpAssistConnectorClient(NullLogger<HttpAssistConnectorClient>.Instance);

            IReadOnlyList<string> tools = await client.ListToolsAsync(Connector(server), null);
            AssistConnectorToolResult call = await client.CallToolAsync(Connector(server), null, "tool-a", "{}");

            Assert.AreEqual(0, tools.Count);
            Assert.IsFalse(call.Success);

            List<(string Method, string Path, string? SessionId, string Body)> requests;
            lock (server.Requests)
                requests = server.Requests.ToList();

            Assert.IsTrue(requests.All(r => r.Body.Contains("\"initialize\"")),
                "A failed initialize sends no initialized notification and no real call");
            Assert.AreEqual(2, requests.Count, "Each call retries initialize once (no cached failure)");
        }

        [TestMethod]
        public async Task McpClient_Without_Session_Id_Initializes_Only_Once()
        {
            using var server = new StubServer();
            server.Handler = async context =>
            {
                string recordedBody = server.LastRequest.Body;
                using var doc = JsonDocument.Parse(recordedBody);
                string method = doc.RootElement.GetProperty("method").GetString()!;

                switch (method)
                {
                    case "initialize":
                        // No Mcp-Session-Id header: the server issues no session id.
                        await StubServer.RespondJson(context, RpcResult(RequestId(recordedBody), "{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{}}"));
                        break;
                    case "notifications/initialized":
                        context.Response.StatusCode = 202;
                        break;
                    case "tools/list":
                        await StubServer.RespondJson(context, RpcResult(RequestId(recordedBody), "{\"tools\":[{\"name\":\"tool-a\"}]}"));
                        break;
                    default:
                        context.Response.StatusCode = 400;
                        break;
                }
            };

            var client = new HttpAssistConnectorClient(NullLogger<HttpAssistConnectorClient>.Instance);
            var connector = Connector(server);

            await client.ListToolsAsync(connector, null);
            await client.ListToolsAsync(connector, null);

            List<(string Method, string Path, string? SessionId, string Body)> requests;
            lock (server.Requests)
                requests = server.Requests.ToList();

            Assert.AreEqual(1, requests.Count(r => r.Body.Contains("\"initialize\"")),
                "The initialized flag short-circuits even when the server issues no session id");
            Assert.AreEqual(2, requests.Count(r => r.Body.Contains("tools/list")));
        }

        [TestMethod]
        public async Task McpClient_InvalidateSession_Forces_Reinitialize()
        {
            using var server = new StubServer();
            server.Handler = async context =>
            {
                string recordedBody = server.LastRequest.Body;
                using var doc = JsonDocument.Parse(recordedBody);
                string method = doc.RootElement.GetProperty("method").GetString()!;

                switch (method)
                {
                    case "initialize":
                        await StubServer.RespondJson(context, RpcResult(RequestId(recordedBody), "{\"protocolVersion\":\"2025-03-26\",\"capabilities\":{}}"), sessionId: "sess-1");
                        break;
                    case "notifications/initialized":
                        context.Response.StatusCode = 202;
                        break;
                    case "tools/list":
                        await StubServer.RespondJson(context, RpcResult(RequestId(recordedBody), "{\"tools\":[{\"name\":\"tool-a\"}]}"));
                        break;
                    default:
                        context.Response.StatusCode = 400;
                        break;
                }
            };

            var client = new HttpAssistConnectorClient(NullLogger<HttpAssistConnectorClient>.Instance);
            var connector = Connector(server);

            await client.ListToolsAsync(connector, null);
            client.InvalidateSession(connector.Name);
            await client.ListToolsAsync(connector, null);

            List<(string Method, string Path, string? SessionId, string Body)> requests;
            lock (server.Requests)
                requests = server.Requests.ToList();

            Assert.AreEqual(2, requests.Count(r => r.Body.Contains("\"initialize\"")),
                "Invalidation drops the cached session so the next call re-initializes");
        }

        [TestMethod]
        public async Task Downloader_Validated_Follows_Redirect_When_Hops_Are_Allowed()
        {
            using var server = new StubServer();
            server.Handler = context =>
            {
                if (context.Request.Url?.AbsolutePath == "/start")
                {
                    context.Response.StatusCode = 302;
                    context.Response.RedirectLocation = "/final";
                }
                else
                {
                    byte[] bytes = Encoding.UTF8.GetBytes("final content");
                    context.Response.StatusCode = 200;
                    context.Response.ContentLength64 = bytes.Length;
                    context.Response.OutputStream.Write(bytes);
                }
                return Task.CompletedTask;
            };

            var downloader = new HttpContentDownloader();
            string content = await downloader.DownloadTextValidatedAsync(server.Url("/start"), 1024, _ => Task.FromResult(true));

            Assert.AreEqual("final content", content);
        }

        [TestMethod]
        public async Task Downloader_Validated_Rejects_A_Redirect_Hop_To_A_Disallowed_Target()
        {
            using var server = new StubServer();
            server.Handler = context =>
            {
                if (context.Request.Url?.AbsolutePath == "/start")
                {
                    context.Response.StatusCode = 302;
                    context.Response.RedirectLocation = "/final";
                }
                else
                {
                    byte[] bytes = Encoding.UTF8.GetBytes("final content");
                    context.Response.StatusCode = 200;
                    context.Response.ContentLength64 = bytes.Length;
                    context.Response.OutputStream.Write(bytes);
                }
                return Task.CompletedTask;
            };

            var downloader = new HttpContentDownloader();
            // The initial target is allowed, the redirect hop is not.
            Func<Uri, Task<bool>> allowTarget = uri => Task.FromResult(uri.AbsolutePath == "/start");

            await Assert.ThrowsExactlyAsync<HttpRequestException>(
                () => downloader.DownloadTextValidatedAsync(server.Url("/start"), 1024, allowTarget));
        }
    }
}
