using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Generator.Tests;

[TestClass]
public sealed class Agent360BrowserSessionTests
{
    [TestMethod]
    [DataRow(true, DisplayName = "Main document 429 is reported")]
    [DataRow(false, DisplayName = "Other document 429 does not block navigation")]
    public async Task NavigateAsync_NetworkCapture_ChecksMainDocument(bool mainDocument)
    {
        var calls = new List<string>();
        var url = new Uri("https://source.test/article");
        var finalUrl = new Uri("https://source.test/final-article");
        await using var browser = await BrowserHarness.CreateAsync(request =>
        {
            if (request.Name == "browser_navigate")
            {
                calls.Add("navigate");
                return Result($$"""{"ok":true,"url":"{{finalUrl}}"}""");
            }

            Assert.AreEqual("browser_network", request.Name);
            Assert.IsNotNull(request.Arguments);
            var action = request.Arguments["action"].GetString();
            calls.Add(action ?? "");

            if (action == "start")
                return Result("""{"ok":true,"capturing":true,"tab_id":7,"last_id":12}""");

            Assert.AreEqual(7, request.Arguments["tab_id"].GetInt32());
            Assert.AreEqual(12, request.Arguments["since_id"].GetInt32());
            Assert.AreEqual(429, request.Arguments["status"].GetInt32());
            Assert.AreEqual("Document", request.Arguments["resource_type"].GetString());
            var responseUrl = mainDocument ? finalUrl.AbsoluteUri : finalUrl.AbsoluteUri + "/frame";
            return Result($$"""{"requests":[{"url":"{{responseUrl}}","status":429}]}""");
        }, enableNetwork: true);

        if (mainDocument)
        {
            var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(
                () => browser.Session.NavigateAsync(url, CancellationToken.None));
            Assert.AreEqual(HttpStatusCode.TooManyRequests, error.StatusCode);
        }
        else
            Assert.IsTrue((await browser.Session.NavigateAsync(url, CancellationToken.None))["ok"]?.GetValue<bool>() ?? false);

        CollectionAssert.AreEqual(new[] { "start", "navigate", "read" }, calls);
    }

    [TestMethod]
    public async Task NavigateAsync_ExtensionLacksNetworkCapture_ContinuesNavigating()
    {
        var calls = new List<string>();
        await using var browser = await BrowserHarness.CreateAsync(request =>
        {
            calls.Add(request.Name);
            return request.Name == "browser_network"
                ? Result("""{"error":"unsupported"}""", isError: true)
                : Result("""{"ok":true}""");
        }, enableNetwork: true);
        var url = new Uri("https://source.test/article");

        await browser.Session.NavigateAsync(url, CancellationToken.None);
        await browser.Session.NavigateAsync(url, CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "browser_network", "browser_navigate", "browser_navigate" }, calls);
    }

    [TestMethod]
    public async Task CloseAsync_SeveralOwnedTabs_ClosesOnlyListedIds()
    {
        var calls = new List<string>();
        var closed = new List<int>();
        await using var browser = await BrowserHarness.CreateAsync(request =>
        {
            calls.Add(request.Name);

            if (request.Name == "browser_list_tabs")
                return Result("{\"tabs\":[{\"id\":7},{\"id\":11}]}");

            Assert.IsNotNull(request.Arguments);
            Assert.HasCount(1, request.Arguments);
            closed.Add(request.Arguments["tab_id"].GetInt32());
            return Result("{\"ok\":true}");
        });

        await browser.Session.CloseAsync(CancellationToken.None);

        CollectionAssert.AreEqual(new[] { 7, 11 }, closed);
        CollectionAssert.AreEqual(new[]
        {
            "browser_list_tabs", "browser_close_tab", "browser_close_tab"
        }, calls);
    }

    [TestMethod]
    public async Task CloseAsync_NoOwnedTabs_DoesNotCloseOrCreateTabs()
    {
        var calls = new List<string>();
        await using var browser = await BrowserHarness.CreateAsync(request =>
        {
            calls.Add(request.Name);
            return Result("{\"tabs\":[]}");
        });

        await browser.Session.CloseAsync(CancellationToken.None);

        CollectionAssert.AreEqual(new[] { "browser_list_tabs" }, calls);
    }

    [TestMethod]
    [DataRow("{}", DisplayName = "Missing owned tabs array")]
    [DataRow("invalid JSON", DisplayName = "Invalid owned tabs response")]
    public async Task CloseAsync_InvalidList_ThrowsWithoutClosingTabs(string response)
    {
        var calls = new List<string>();
        await using var browser = await BrowserHarness.CreateAsync(request =>
        {
            calls.Add(request.Name);
            return Result(response);
        });

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => browser.Session.CloseAsync(CancellationToken.None));

        CollectionAssert.AreEqual(new[] { "browser_list_tabs" }, calls);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Tab close reports browser failure")]
    [DataRow(true, DisplayName = "Tab close reports MCP tool failure")]
    public async Task CloseAsync_OneTabFails_AttemptsRemainingTabsAndReportsFailure(bool toolError)
    {
        var closed = new List<int>();
        await using var browser = await BrowserHarness.CreateAsync(request =>
        {
            if (request.Name == "browser_list_tabs")
                return Result("{\"tabs\":[{\"id\":7},{\"id\":11}]}");

            Assert.IsNotNull(request.Arguments);
            var id = request.Arguments["tab_id"].GetInt32();
            closed.Add(id);
            return id == 7
                ? Result("{\"ok\":false,\"error\":\"tab blocked\"}", toolError)
                : Result("{\"ok\":true}");
        });

        var exception = await Assert.ThrowsExactlyAsync<AggregateException>(
            () => browser.Session.CloseAsync(CancellationToken.None));

        CollectionAssert.AreEqual(new[] { 7, 11 }, closed);
        Assert.Contains("tab blocked", Assert.ContainsSingle(exception.InnerExceptions).Message);
    }

    [TestMethod]
    public async Task CloseAsync_MissingTabId_SkipsInvalidEntryAndClosesRemainingTabs()
    {
        var closed = new List<int>();
        await using var browser = await BrowserHarness.CreateAsync(request =>
        {
            if (request.Name == "browser_list_tabs")
                return Result("{\"tabs\":[{}, {\"id\":11}]}");

            Assert.IsNotNull(request.Arguments);
            closed.Add(request.Arguments["tab_id"].GetInt32());
            return Result("{\"ok\":true}");
        });

        var exception = await Assert.ThrowsExactlyAsync<AggregateException>(
            () => browser.Session.CloseAsync(CancellationToken.None));

        CollectionAssert.AreEqual(new[] { 11 }, closed);
        Assert.AreEqual("Agent360 tab listing returned no tab ID.",
            Assert.ContainsSingle(exception.InnerExceptions).Message);
    }

    private static CallToolResult Result(string json, bool isError = false)
    {
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = json }],
            IsError = isError
        };
    }

    private sealed class BrowserHarness(
        McpServer server,
        Task serverRun,
        Agent360BrowserSession session) : IAsyncDisposable
    {
        public Agent360BrowserSession Session { get; } = session;

        public static async Task<BrowserHarness> CreateAsync(
            Func<CallToolRequestParams, CallToolResult> call, bool enableNetwork = false)
        {
            var requests = Channel.CreateUnbounded<JsonRpcMessage>();
            var responses = Channel.CreateUnbounded<JsonRpcMessage>();
            var server = McpServer.Create(
                new MemoryTransport(requests, responses),
                new McpServerOptions
                {
                    ServerInfo = new Implementation { Name = "Browser cleanup tests", Version = "1.0" },
                    Capabilities = new ServerCapabilities { Tools = new ToolsCapability() },
                    Handlers = new McpServerHandlers
                    {
                        CallToolHandler = (request, _) => ValueTask.FromResult(call(
                            request.Params ?? throw new InvalidOperationException("Missing tool call.")))
                    }
                });
            var serverRun = server.RunAsync();
            var client = await McpClient.CreateAsync(
                new MemoryTransport(responses, requests));

            McpClientTool Tool(string name) => new(client, new Tool
            {
                Name = name,
                InputSchema = JsonSerializer.SerializeToElement(new { type = "object" })
            });

            return new BrowserHarness(server, serverRun, new Agent360BrowserSession(
                client,
                Tool("browser_navigate"),
                Tool("browser_get_page_content"),
                Tool("browser_list_tabs"),
                Tool("browser_close_tab"),
                enableNetwork ? Tool("browser_network") : null));
        }

        public async ValueTask DisposeAsync()
        {
            await Session.DisposeAsync();
            await server.DisposeAsync();
            await serverRun.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    private sealed class MemoryTransport(
        Channel<JsonRpcMessage> input,
        Channel<JsonRpcMessage> output) : ITransport, IClientTransport
    {
        public string Name => "In-memory browser";
        public string? SessionId => null;
        public ChannelReader<JsonRpcMessage> MessageReader => input.Reader;

        public Task<ITransport> ConnectAsync(CancellationToken cancellationToken = default)
        {
            return Task.FromResult<ITransport>(this);
        }

        public async Task SendMessageAsync(
            JsonRpcMessage message,
            CancellationToken cancellationToken = default)
        {
            await output.Writer.WriteAsync(message, cancellationToken);
        }

        public ValueTask DisposeAsync()
        {
            input.Writer.TryComplete();
            output.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
