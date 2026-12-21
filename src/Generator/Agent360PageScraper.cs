using System.Net;
using System.Text.Json.Nodes;
using CliWrap;
using CliWrap.Buffered;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Generator;

internal interface IAgent360BrowserSessionFactory
{
    Task<IAgent360BrowserSession> CreateAsync(
        CancellationToken cancellationToken);
}

internal interface IAgent360BrowserSession : IAsyncDisposable
{
    Task<JsonObject> NavigateAsync(
        Uri url,
        CancellationToken cancellationToken);

    Task<JsonObject> GetPageContentAsync(
        int maximumCharacters,
        CancellationToken cancellationToken);

    Task CloseAsync(CancellationToken cancellationToken);
}

public sealed class Agent360PageScraper : IPageScraper, IAsyncDisposable
{
    private const int MaximumAttempts = 2;
    private const int MaximumCaptureAttempts = 10;
    private const int MaximumHtmlCharacters = 10_000_000;
    private static readonly TimeSpan DefaultOperationTimeout =
        TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MaximumCleanupTimeout =
        TimeSpan.FromSeconds(10);
    private readonly IAgent360BrowserSessionFactory _sessionFactory;
    private readonly TimeSpan _operationTimeout;
    private readonly TimeSpan _cleanupTimeout;
    private readonly TimeSpan _pageSettleDelay;
    private readonly Action<string> _warning;
    private readonly RemoteRequestPolicy _requests;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IAgent360BrowserSession? _session;

    public Agent360PageScraper()
        : this(Console.Error.WriteLine)
    {
    }

    public Agent360PageScraper(Action<string>? warning)
        : this(warning, RemoteRequestPolicy.Shared)
    {
    }

    internal Agent360PageScraper(Action<string>? warning, RemoteRequestPolicy requests)
        : this(
            new Agent360BrowserSessionFactory(),
            DefaultOperationTimeout,
            TimeSpan.FromSeconds(1),
            warning,
            requests)
    {
    }

    internal Agent360PageScraper(
        IAgent360BrowserSessionFactory sessionFactory,
        TimeSpan operationTimeout,
        TimeSpan pageSettleDelay,
        Action<string>? warning = null,
        RemoteRequestPolicy? requests = null)
    {
        if (operationTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(operationTimeout));

        if (pageSettleDelay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(pageSettleDelay));

        _sessionFactory = sessionFactory;
        _operationTimeout = operationTimeout;
        _pageSettleDelay = pageSettleDelay;
        _warning = warning ?? Console.Error.WriteLine;
        _requests = requests ?? RemoteRequestPolicy.Shared;
        _cleanupTimeout = operationTimeout < MaximumCleanupTimeout
            ? operationTimeout
            : MaximumCleanupTimeout;
    }

    public async Task RunWithCleanupAsync(Func<Task> run)
    {
        await CleanupAsync();

        try
        {
            await run();
        }
        finally
        {
            await CleanupAsync();
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);

        try
        {
            await ExecuteWithReconnectAsync(
                static (_, _) => Task.FromResult(true),
                cancellationToken);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task<string> GetContentAsync(
        Uri url,
        CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);

        try
        {
            return await ExecuteWithReconnectAsync(
                async (session, operationToken) =>
                {
                    var navigation = await _requests.SendAsync(
                        token => RunWithDeadlineAsync(
                            navigationToken => session.NavigateAsync(url, navigationToken),
                            "navigation", token),
                        operationToken);
                    ValidateNavigation(navigation, url);

                    for (var attempt = 1;
                        attempt <= MaximumCaptureAttempts;
                        attempt++)
                    {
                        await Task.Delay(_pageSettleDelay, operationToken);
                        var page = await RunWithDeadlineAsync(
                            token => session.GetPageContentAsync(
                                MaximumHtmlCharacters,
                                token),
                            "page capture",
                            operationToken);

                        if (page["afkortet"]?.GetValue<bool>() == true)
                            throw new InvalidOperationException(
                                $"Chrome DOM exceeded {MaximumHtmlCharacters} " +
                                "characters.");

                        var html = page["content"]?.GetValue<string>();

                        if (html is not null &&
                            HtmlPromptContent.HasVisibleContent(html))
                            return html;
                    }

                    throw new InvalidOperationException(
                        "Chrome returned no visible DOM content.");
                },
                cancellationToken);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CleanupAsync();
        _lock.Dispose();
    }

    public async Task CleanupAsync()
    {
        await _lock.WaitAsync();

        try
        {
            await ResetSessionAsync();
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<T> ExecuteWithReconnectAsync<T>(
        Func<IAgent360BrowserSession, CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= MaximumAttempts; attempt++)
        {
            try
            {
                var session = await GetSessionAsync(cancellationToken);
                return await operation(session, cancellationToken);
            }
            catch (OperationCanceledException)
                when (cancellationToken.IsCancellationRequested)
            {
                await ResetSessionAsync();
                throw;
            }
            catch (Exception exception)
            {
                await ResetSessionAsync();

                if (attempt == MaximumAttempts || exception is RemoteRateLimitException)
                    throw;
            }
        }

        throw new InvalidOperationException("Agent360 retry limit was invalid.");
    }

    private async Task<IAgent360BrowserSession> GetSessionAsync(
        CancellationToken cancellationToken)
    {
        if (_session is not null)
            return _session;

        _session = await RunWithDeadlineAsync(
            _sessionFactory.CreateAsync,
            "connection",
            cancellationToken);
        await CloseSessionTabsAsync(_session);
        cancellationToken.ThrowIfCancellationRequested();
        return _session;
    }

    private async Task<T> RunWithDeadlineAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        string operationName,
        CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource
            .CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_operationTimeout);

        try
        {
            return await operation(deadline.Token).WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
            when (cancellationToken.IsCancellationRequested == false)
        {
            throw new TimeoutException(
                $"Agent360 {operationName} exceeded " +
                $"{_operationTimeout.TotalSeconds:g} seconds.");
        }
    }

    private async Task ResetSessionAsync()
    {
        var session = _session;
        _session = null;

        if (session is null)
            return;

        await CloseSessionTabsAsync(session);

        try
        {
            await session.DisposeAsync().AsTask().WaitAsync(_cleanupTimeout);
        }
        catch (Exception exception)
        {
            _warning("Browser session shutdown failed: " + exception.Message);
        }
    }

    private async Task CloseSessionTabsAsync(IAgent360BrowserSession session)
    {
        using var cleanup = new CancellationTokenSource(_cleanupTimeout);

        try
        {
            await session.CloseAsync(cleanup.Token).WaitAsync(cleanup.Token);
        }
        catch (OperationCanceledException) when (cleanup.IsCancellationRequested)
        {
            _warning($"Browser tab cleanup exceeded {_cleanupTimeout.TotalSeconds:g} seconds.");
        }
        catch (Exception exception)
        {
            _warning("Browser tab cleanup failed: " + exception.Message);
        }
    }

    private static void ValidateNavigation(JsonObject navigation, Uri url)
    {
        if (navigation["captcha_detected"] is JsonNode captcha)
            throw new HttpRequestException(
                $"Chrome detected CAPTCHA: {captcha.GetValue<string>()}.");

        if (navigation["ok"]?.GetValue<bool>() == false)
        {
            var error = navigation["error"]?.GetValue<string>()
                ?? "unknown navigation error";
            throw new HttpRequestException(
                $"Chrome could not load {url}: {error}.");
        }
    }
}

internal sealed class Agent360BrowserSessionFactory
    : IAgent360BrowserSessionFactory
{
    public async Task<IAgent360BrowserSession> CreateAsync(
        CancellationToken cancellationToken)
    {
        await EnsureChromeRunningAsync(cancellationToken);
        var transport = new StdioClientTransport(
            new StdioClientTransportOptions
            {
                Name = "Agent360 Browser MCP",
                Command = "npx",
                Arguments = ["--yes", "@agent360/browser-mcp@latest"],
                InheritEnvironmentVariables = false,
                EnvironmentVariables =
                    StdioClientTransportOptions.GetDefaultEnvironmentVariables(),
                ShutdownTimeout = TimeSpan.FromSeconds(10),
                StandardErrorLines = _ => { }
            });
        McpClient? client = null;

        try
        {
            client = await McpClient.CreateAsync(
                transport,
                cancellationToken: cancellationToken);
            var tools = await client.ListToolsAsync(
                cancellationToken: cancellationToken);
            return new Agent360BrowserSession(
                client,
                GetRequiredTool(tools, "browser_navigate"),
                GetRequiredTool(tools, "browser_get_page_content"),
                GetRequiredTool(tools, "browser_list_tabs"),
                GetRequiredTool(tools, "browser_close_tab"),
                tools.FirstOrDefault(tool => tool.Name == "browser_network"));
        }
        catch
        {
            if (client is not null)
            {
                try
                {
                    await client.DisposeAsync()
                        .AsTask()
                        .WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch
                {
                }
            }

            throw;
        }
    }

    private static async Task EnsureChromeRunningAsync(
        CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsMacOS() == false)
            throw new PlatformNotSupportedException(
                "Automatic Chrome startup currently requires macOS.");

        var status = await Cli.Wrap("/usr/bin/osascript")
            .WithArguments(arguments => arguments
                .Add("-e")
                .Add("""application id "com.google.Chrome" is running"""))
            .ExecuteBufferedAsync(cancellationToken);

        if (status.StandardOutput.Trim() == "true")
            return;

        var result = await Cli.Wrap("/usr/bin/open")
            .WithArguments(arguments => arguments
                .Add("-a")
                .Add("Google Chrome"))
            .WithValidation(CommandResultValidation.None)
            .ExecuteAsync(cancellationToken);

        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"Chrome launch exited with {result.ExitCode}.");
    }

    private static McpClientTool GetRequiredTool(
        IList<McpClientTool> tools,
        string name)
    {
        for (var index = 0; index < tools.Count; index++)
            if (string.Equals(
                tools[index].Name,
                name,
                StringComparison.Ordinal))
                return tools[index];

        throw new InvalidOperationException(
            $"Agent360 does not provide {name}.");
    }
}

internal sealed class Agent360BrowserSession(
    McpClient client,
    McpClientTool navigate,
    McpClientTool getPageContent,
    McpClientTool listTabs,
    McpClientTool closeTab,
    McpClientTool? network = null) : IAgent360BrowserSession
{
    private McpClientTool? _network = network;

    public async Task<JsonObject> NavigateAsync(
        Uri url,
        CancellationToken cancellationToken)
    {
        var capture = await TryNetworkCallAsync(new Dictionary<string, object?> { ["action"] = "start" }, cancellationToken);
        var navigation = await CallAsync(
            navigate,
            new Dictionary<string, object?>
            {
                ["url"] = url.ToString(),
                ["new_tab"] = false
            },
            "navigation",
            cancellationToken);

        if (capture?["tab_id"] is JsonValue id && id.TryGetValue<int>(out var tabId) &&
            capture["capturing"]?.GetValue<bool>() == true)
            await CheckNavigationStatusAsync(tabId, capture["last_id"]?.GetValue<int>() ?? 0,
                navigation, url, cancellationToken);

        return navigation;
    }

    private async Task CheckNavigationStatusAsync(int tabId, int previousRequestId, JsonObject navigation,
        Uri requestedUrl, CancellationToken cancellationToken)
    {
        var url = Uri.TryCreate(navigation["url"]?.GetValue<string>(), UriKind.Absolute, out var finalUrl)
            ? finalUrl
            : requestedUrl;
        var page = url.GetLeftPart(UriPartial.Path);
        var result = await TryNetworkCallAsync(new Dictionary<string, object?>
        {
            ["action"] = "read",
            ["tab_id"] = tabId,
            ["since_id"] = previousRequestId,
            ["resource_type"] = "Document",
            ["status"] = (int)HttpStatusCode.TooManyRequests,
            ["url_contains"] = page
        }, cancellationToken);

        if (result?["requests"] is JsonArray responses && responses.Any(response =>
            response?["status"] is JsonValue status && status.TryGetValue<int>(out var code) &&
            code == (int)HttpStatusCode.TooManyRequests &&
            Uri.TryCreate(response?["url"]?.GetValue<string>(), UriKind.Absolute, out var address) &&
            address.GetLeftPart(UriPartial.Path) == page))
            throw new HttpRequestException($"Chrome received HTTP 429 from {url.Host}.", null, HttpStatusCode.TooManyRequests);
    }

    private async Task<JsonObject?> TryNetworkCallAsync(
        IReadOnlyDictionary<string, object?> arguments, CancellationToken cancellationToken)
    {
        if (_network is null)
            return null;

        try
        {
            return await CallAsync(_network, arguments, "network status", cancellationToken);
        }
        catch (HttpRequestException)
        {
            // Older extensions can navigate without supporting network capture.
            _network = null;
            return null;
        }
    }

    public Task<JsonObject> GetPageContentAsync(
        int maximumCharacters,
        CancellationToken cancellationToken)
    {
        return CallAsync(
            getPageContent,
            new Dictionary<string, object?>
            {
                ["format"] = "html",
                ["max_chars"] = maximumCharacters
            },
            "page capture",
            cancellationToken);
    }

    public async Task CloseAsync(CancellationToken cancellationToken)
    {
        var response = await CallAsync(
            listTabs,
            null,
            "tab listing",
            cancellationToken);
        var tabs = response["tabs"]?.AsArray()
            ?? throw new InvalidOperationException(
                "Agent360 tab listing returned no tabs array.");
        List<Exception>? failures = null;

        for (var index = 0; index < tabs.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                var tabId = tabs[index]?["id"]?.GetValue<int>()
                    ?? throw new InvalidOperationException(
                        "Agent360 tab listing returned no tab ID.");
                var result = await CallAsync(
                    closeTab,
                    new Dictionary<string, object?> { ["tab_id"] = tabId },
                    "tab cleanup",
                    cancellationToken);

                if (result["ok"]?.GetValue<bool>() is not true)
                    throw new HttpRequestException(
                        "Agent360 tab cleanup failed: " + result.ToJsonString());
            }
            catch (Exception exception)
                when (cancellationToken.IsCancellationRequested == false)
            {
                (failures ??= []).Add(exception);
            }
        }

        if (failures is not null)
            throw new AggregateException(
                "Could not close all Generator browser tabs.",
                failures);
    }

    public ValueTask DisposeAsync()
    {
        return client.DisposeAsync();
    }

    private static async Task<JsonObject> CallAsync(
        McpClientTool tool,
        IReadOnlyDictionary<string, object?>? arguments,
        string operation,
        CancellationToken cancellationToken)
    {
        var result = await tool.CallAsync(
            arguments,
            cancellationToken: cancellationToken);
        var text = GetText(result);

        if (result.IsError == true)
            throw new HttpRequestException(
                $"Agent360 {operation} failed: {text}");

        try
        {
            return JsonNode.Parse(text)?.AsObject()
                ?? throw new InvalidOperationException(
                    $"Agent360 {operation} returned no JSON.");
        }
        catch (System.Text.Json.JsonException exception)
        {
            throw new InvalidOperationException(
                $"Agent360 {operation} returned invalid JSON.",
                exception);
        }
    }

    private static string GetText(CallToolResult result)
    {
        for (var index = 0; index < result.Content.Count; index++)
            if (result.Content[index] is TextContentBlock text)
                return text.Text;

        throw new InvalidOperationException(
            "Agent360 returned no text response.");
    }
}
