using System.Net;
using System.Text.Json.Nodes;

namespace Generator.Tests;

[TestClass]
public sealed class Agent360PageScraperTests
{
    private readonly FixedTimeProvider _clock = new(DateTimeOffset.UnixEpoch);
    private readonly RemoteRequestPolicy _requests;

    public Agent360PageScraperTests() => _requests = new RemoteRequestPolicy(_clock);

    [TestCleanup]
    public void DisposeRequestPolicy() => _requests.Dispose();

    private Agent360PageScraper CreateScraper(IAgent360BrowserSessionFactory factory, TimeSpan timeout,
        TimeSpan settleDelay, Action<string>? warning = null) => new(factory, timeout, settleDelay, warning, _requests);

    [TestMethod]
    public async Task StartAsync_FirstConnectionFails_RetriesOnce()
    {
        var session = CreateSuccessfulSession();
        var factory = new FakeSessionFactory(
            _ => throw new IOException("transport failed"),
            _ => Task.FromResult<IAgent360BrowserSession>(session));
        await using var scraper = CreateScraper(
            factory,
            TimeSpan.FromSeconds(1),
            TimeSpan.Zero);

        await scraper.StartAsync(CancellationToken.None);

        Assert.AreEqual(2, factory.CreateCount);
        Assert.AreEqual(1, session.CloseCount);
        Assert.AreEqual(0, session.DisposeCount);
    }

    [TestMethod]
    public async Task GetContentAsync_FirstNavigationFails_ReconnectsOnce()
    {
        var failedSession = new FakeSession(
            (_, _) => Task.FromResult(new JsonObject
            {
                ["ok"] = false,
                ["error"] = "navigation failed"
            }),
            (_, _) => throw new AssertFailedException("Capture was unexpected."));
        var successfulSession = CreateSuccessfulSession();
        var factory = new FakeSessionFactory(
            _ => Task.FromResult<IAgent360BrowserSession>(failedSession),
            _ => Task.FromResult<IAgent360BrowserSession>(successfulSession));
        await using var scraper = CreateScraper(
            factory,
            TimeSpan.FromSeconds(1),
            TimeSpan.Zero);

        using var http = new HttpClient(new FeedHandler());
        await new WebFeedClient(http, _requests).DownloadAsync(new Uri("https://source.test/feed"), CancellationToken.None);
        var html = await scraper.GetContentAsync(
            new Uri("https://source.test/article"),
            CancellationToken.None);

        Assert.AreEqual("<html>Article</html>", html);
        Assert.AreEqual(2, factory.CreateCount);
        Assert.AreEqual(2, failedSession.CloseCount);
        Assert.AreEqual(1, failedSession.DisposeCount);
        Assert.AreEqual(1, successfulSession.NavigateCount);
        Assert.AreEqual(1, successfulSession.CaptureCount);
        CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5) }, _clock.Delays);
    }

    private sealed class FeedHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<rss />") });
    }

    [TestMethod]
    public async Task GetContentAsync_Persistent429_StopsAfterFourNavigationRetries()
    {
        var session = new FakeSession(
            (_, _) => throw new HttpRequestException("Too many requests.", null, HttpStatusCode.TooManyRequests),
            (_, _) => throw new AssertFailedException("Capture was unexpected."));
        var factory = new FakeSessionFactory(_ => Task.FromResult<IAgent360BrowserSession>(session));
        await using var scraper = CreateScraper(factory, TimeSpan.FromSeconds(1), TimeSpan.Zero);

        await Assert.ThrowsExactlyAsync<RemoteRateLimitException>(() =>
            scraper.GetContentAsync(new Uri("https://source.test/article"), CancellationToken.None));

        Assert.AreEqual(1, factory.CreateCount);
        Assert.AreEqual(5, session.NavigateCount);
        Assert.AreEqual(0, session.CaptureCount);
        CollectionAssert.AreEqual(new[] { 30, 60, 90, 300 }.Select(seconds => TimeSpan.FromSeconds(seconds)).ToArray(),
            _clock.Delays);
    }

    [TestMethod]
    public async Task GetContentAsync_ShallowThenVisibleCapture_ReturnsVisibleHtml()
    {
        const string visibleHtml = "<html><body>Article body</body></html>";
        var captureCount = 0;
        var session = new FakeSession(
            (_, _) => Task.FromResult(new JsonObject
            {
                ["ok"] = true
            }),
            (_, _) => Task.FromResult(new JsonObject
            {
                ["content"] = ++captureCount == 1
                    ? "<html><head><title>Source</title></head><body></body></html>"
                    : visibleHtml,
                ["afkortet"] = false
            }));
        var factory = new FakeSessionFactory(
            _ => Task.FromResult<IAgent360BrowserSession>(session));
        await using var scraper = CreateScraper(
            factory,
            TimeSpan.FromSeconds(1),
            TimeSpan.Zero);

        var html = await scraper.GetContentAsync(
            new Uri("https://source.test/article"),
            CancellationToken.None);

        Assert.AreEqual(visibleHtml, html);
        Assert.AreEqual(1, factory.CreateCount);
        Assert.AreEqual(1, session.NavigateCount);
        Assert.AreEqual(2, session.CaptureCount);
    }

    [TestMethod]
    public async Task GetContentAsync_ShallowSession_ReconnectsAndReturnsVisibleHtml()
    {
        var shallowSession = new FakeSession(
            (_, _) => Task.FromResult(new JsonObject
            {
                ["ok"] = true
            }),
            (_, _) => Task.FromResult(new JsonObject
            {
                ["content"] =
                    "<html><head><title>Source</title></head><body></body></html>",
                ["afkortet"] = false
            }));
        var successfulSession = CreateSuccessfulSession();
        var factory = new FakeSessionFactory(
            _ => Task.FromResult<IAgent360BrowserSession>(shallowSession),
            _ => Task.FromResult<IAgent360BrowserSession>(successfulSession));
        await using var scraper = CreateScraper(
            factory,
            TimeSpan.FromSeconds(1),
            TimeSpan.Zero);

        var html = await scraper.GetContentAsync(
            new Uri("https://source.test/article"),
            CancellationToken.None);

        Assert.AreEqual("<html>Article</html>", html);
        Assert.AreEqual(2, factory.CreateCount);
        Assert.AreEqual(10, shallowSession.CaptureCount);
        Assert.AreEqual(2, shallowSession.CloseCount);
        Assert.AreEqual(1, shallowSession.DisposeCount);
        Assert.AreEqual(1, successfulSession.CaptureCount);
    }

    [TestMethod]
    public async Task GetContentAsync_NavigationExceedsDeadline_RetriesOnceThenThrows()
    {
        var first = CreateHangingSession();
        var second = CreateHangingSession();
        var factory = new FakeSessionFactory(
            _ => Task.FromResult<IAgent360BrowserSession>(first),
            _ => Task.FromResult<IAgent360BrowserSession>(second));
        await using var scraper = CreateScraper(
            factory,
            TimeSpan.FromMilliseconds(30),
            TimeSpan.Zero);

        var exception = await Assert.ThrowsExactlyAsync<TimeoutException>(
            () => scraper.GetContentAsync(
                new Uri("https://source.test/article"),
                CancellationToken.None));

        StringAssert.Contains(exception.Message, "navigation exceeded");
        Assert.AreEqual(2, factory.CreateCount);
        Assert.AreEqual(1, first.DisposeCount);
        Assert.AreEqual(1, second.DisposeCount);
    }

    [TestMethod]
    public async Task GetContentAsync_CallerCancels_ClearsSessionWithoutRetry()
    {
        var navigationStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var session = new FakeSession(
            async (_, cancellationToken) =>
            {
                navigationStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return new JsonObject();
            },
            (_, _) => throw new AssertFailedException("Capture was unexpected."));
        var factory = new FakeSessionFactory(
            _ => Task.FromResult<IAgent360BrowserSession>(session));
        await using var scraper = CreateScraper(
            factory,
            TimeSpan.FromSeconds(1),
            TimeSpan.Zero);
        using var cancellation = new CancellationTokenSource();
        var operation = scraper.GetContentAsync(
            new Uri("https://source.test/article"),
            cancellation.Token);
        await navigationStarted.Task;

        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => operation);
        Assert.AreEqual(1, factory.CreateCount);
        Assert.AreEqual(2, session.CloseCount);
        Assert.AreEqual(1, session.DisposeCount);
    }

    [TestMethod]
    public async Task GetContentAsync_FailedCleanupHangs_StillReconnectsOnce()
    {
        var warnings = new List<string>();
        var neverClosed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var neverDisposed = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var failedSession = new FakeSession(
            (_, _) => Task.FromResult(new JsonObject
            {
                ["ok"] = false,
                ["error"] = "navigation failed"
            }),
            (_, _) => throw new AssertFailedException("Capture was unexpected."),
            _ => neverClosed.Task,
            () => neverDisposed.Task);
        var successfulSession = CreateSuccessfulSession();
        var factory = new FakeSessionFactory(
            _ => Task.FromResult<IAgent360BrowserSession>(failedSession),
            _ => Task.FromResult<IAgent360BrowserSession>(successfulSession));
        await using var scraper = CreateScraper(
            factory,
            TimeSpan.FromMilliseconds(30),
            TimeSpan.Zero,
            warnings.Add);

        var html = await scraper.GetContentAsync(
                new Uri("https://source.test/article"),
                CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(1));

        Assert.AreEqual("<html>Article</html>", html);
        Assert.AreEqual(2, factory.CreateCount);
        Assert.AreEqual(2, failedSession.CloseCount);
        Assert.AreEqual(1, failedSession.DisposeCount);
        Assert.HasCount(3, warnings);
        Assert.AreEqual("Browser tab cleanup exceeded 0.03 seconds.", warnings[0]);
        Assert.AreEqual("Browser tab cleanup exceeded 0.03 seconds.", warnings[1]);
        Assert.StartsWith("Browser session shutdown failed:", warnings[2]);
    }

    [TestMethod]
    public async Task RunWithCleanupAsync_PreviousSession_ClosesBeforeRunAndAfterRun()
    {
        var previous = CreateSuccessfulSession();
        var current = CreateSuccessfulSession();
        var factory = new FakeSessionFactory(
            _ => Task.FromResult<IAgent360BrowserSession>(previous),
            _ => Task.FromResult<IAgent360BrowserSession>(current));
        await using var scraper = CreateScraper(
            factory,
            TimeSpan.FromSeconds(1),
            TimeSpan.Zero);
        await scraper.StartAsync(CancellationToken.None);

        await scraper.RunWithCleanupAsync(async () =>
        {
            Assert.AreEqual(2, previous.CloseCount);
            Assert.AreEqual(1, previous.DisposeCount);
            await scraper.StartAsync(CancellationToken.None);
            Assert.AreEqual(1, current.CloseCount);
            Assert.AreEqual(0, current.DisposeCount);
        });

        Assert.AreEqual(2, current.CloseCount);
        Assert.AreEqual(1, current.DisposeCount);
        Assert.AreEqual(2, factory.CreateCount);
    }

    [TestMethod]
    public async Task RunWithCleanupAsync_RepeatedRuns_CleansEachSession()
    {
        var first = CreateSuccessfulSession();
        var second = CreateSuccessfulSession();
        var factory = new FakeSessionFactory(
            _ => Task.FromResult<IAgent360BrowserSession>(first),
            _ => Task.FromResult<IAgent360BrowserSession>(second));
        await using var scraper = CreateScraper(
            factory,
            TimeSpan.FromSeconds(1),
            TimeSpan.Zero);

        for (var run = 0; run < 2; run++)
            await scraper.RunWithCleanupAsync(
                () => scraper.StartAsync(CancellationToken.None));

        Assert.AreEqual(2, factory.CreateCount);
        Assert.AreEqual(2, first.CloseCount);
        Assert.AreEqual(1, first.DisposeCount);
        Assert.AreEqual(2, second.CloseCount);
        Assert.AreEqual(1, second.DisposeCount);
    }

    [TestMethod]
    [DataRow(false, false, DisplayName = "Run failure still closes session")]
    [DataRow(true, false, DisplayName = "Run cancellation still closes session")]
    [DataRow(false, true, DisplayName = "Cleanup failure preserves run failure")]
    [DataRow(true, true, DisplayName = "Cleanup failure preserves run cancellation")]
    public async Task RunWithCleanupAsync_RunThrows_CleansAndPreservesException(
        bool cancelled,
        bool cleanupFails)
    {
        var warnings = new List<string>();
        var session = new FakeSession(
            (_, _) => throw new AssertFailedException("Unexpected navigation."),
            (_, _) => throw new AssertFailedException("Unexpected capture."),
            _ => cleanupFails
                ? throw new IOException("tabs unavailable")
                : Task.CompletedTask);
        var factory = new FakeSessionFactory(
            _ => Task.FromResult<IAgent360BrowserSession>(session));
        await using var scraper = CreateScraper(
            factory,
            TimeSpan.FromSeconds(1),
            TimeSpan.Zero,
            warnings.Add);
        Exception failure = cancelled
            ? new OperationCanceledException(new CancellationToken(true))
            : new IOException("run failed");

        var exception = await Assert.ThrowsAsync<Exception>(
            () => scraper.RunWithCleanupAsync(async () =>
            {
                await scraper.StartAsync(CancellationToken.None);
                throw failure;
            }));

        Assert.AreSame(failure, exception);
        Assert.AreEqual(2, session.CloseCount);
        Assert.AreEqual(1, session.DisposeCount);
        Assert.HasCount(cleanupFails ? 2 : 0, warnings);
    }

    [TestMethod]
    public async Task RunWithCleanupAsync_NoBrowserWork_DoesNotConnect()
    {
        var factory = new FakeSessionFactory(
            _ => throw new AssertFailedException("Unexpected browser access."));
        await using var scraper = CreateScraper(
            factory,
            TimeSpan.FromSeconds(1),
            TimeSpan.Zero);
        var ran = false;

        await scraper.RunWithCleanupAsync(() =>
        {
            ran = true;
            return Task.CompletedTask;
        });

        Assert.IsTrue(ran);
        Assert.AreEqual(0, factory.CreateCount);
    }

    [TestMethod]
    public async Task RunWithCleanupAsync_CleanupFails_WarnsAndContinues()
    {
        var warnings = new List<string>();
        var session = new FakeSession(
            (_, _) => Task.FromResult(new JsonObject { ["ok"] = true }),
            (_, _) => Task.FromResult(new JsonObject { ["content"] = "<html>Article</html>" }),
            _ => throw new IOException("tabs unavailable"),
            () => throw new IOException("transport unavailable"));
        var factory = new FakeSessionFactory(
            _ => Task.FromResult<IAgent360BrowserSession>(session));
        await using var scraper = CreateScraper(
            factory,
            TimeSpan.FromSeconds(1),
            TimeSpan.Zero,
            warnings.Add);
        string? html = null;

        await scraper.RunWithCleanupAsync(async () =>
            html = await scraper.GetContentAsync(
                new Uri("https://source.test/article"),
                CancellationToken.None));

        Assert.AreEqual("<html>Article</html>", html);
        CollectionAssert.AreEqual(new[]
        {
            "Browser tab cleanup failed: tabs unavailable",
            "Browser tab cleanup failed: tabs unavailable",
            "Browser session shutdown failed: transport unavailable"
        }, warnings);
        Assert.AreEqual(1, factory.CreateCount);
        Assert.AreEqual(1, session.NavigateCount);
        Assert.AreEqual(1, session.DisposeCount);
    }

    private static FakeSession CreateSuccessfulSession()
    {
        return new FakeSession(
            (_, _) => Task.FromResult(new JsonObject
            {
                ["ok"] = true
            }),
            (_, _) => Task.FromResult(new JsonObject
            {
                ["content"] = "<html>Article</html>",
                ["afkortet"] = false
            }));
    }

    private static FakeSession CreateHangingSession()
    {
        var never = new TaskCompletionSource<JsonObject>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        return new FakeSession(
            (_, _) => never.Task,
            (_, _) => throw new AssertFailedException("Capture was unexpected."));
    }

    private sealed class FakeSessionFactory(
        params Func<CancellationToken, Task<IAgent360BrowserSession>>[] factories)
        : IAgent360BrowserSessionFactory
    {
        public int CreateCount { get; private set; }

        public Task<IAgent360BrowserSession> CreateAsync(
            CancellationToken cancellationToken)
        {
            var factory = factories[Math.Min(
                CreateCount,
                factories.Length - 1)];
            CreateCount++;
            return factory(cancellationToken);
        }
    }

    private sealed class FakeSession(
        Func<Uri, CancellationToken, Task<JsonObject>> navigate,
        Func<int, CancellationToken, Task<JsonObject>> capture,
        Func<CancellationToken, Task>? close = null,
        Func<Task>? dispose = null)
        : IAgent360BrowserSession
    {
        public int NavigateCount { get; private set; }
        public int CaptureCount { get; private set; }
        public int CloseCount { get; private set; }
        public int DisposeCount { get; private set; }

        public Task<JsonObject> NavigateAsync(
            Uri url,
            CancellationToken cancellationToken)
        {
            NavigateCount++;
            return navigate(url, cancellationToken);
        }

        public Task<JsonObject> GetPageContentAsync(
            int maximumCharacters,
            CancellationToken cancellationToken)
        {
            CaptureCount++;
            return capture(maximumCharacters, cancellationToken);
        }

        public Task CloseAsync(CancellationToken cancellationToken)
        {
            CloseCount++;
            return close?.Invoke(cancellationToken) ?? Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return dispose is null
                ? ValueTask.CompletedTask
                : new ValueTask(dispose());
        }
    }
}
