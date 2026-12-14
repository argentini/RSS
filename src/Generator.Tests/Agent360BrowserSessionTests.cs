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
            Func<CallToolRequestParams, CallToolResult> call)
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
                Tool("browser_close_tab")));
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
