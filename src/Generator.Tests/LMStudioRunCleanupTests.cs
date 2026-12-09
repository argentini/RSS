using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Generator.Tests;

[TestClass]
public sealed class LMStudioRunCleanupTests
{
    [TestMethod]
    [DataRow("rss-worker", DisplayName = "Configured loaded instance")]
    [DataRow("publisher/selected", DisplayName = "Configured model key")]
    public async Task RunAsync_Success_UnloadsOnlyTargetAfterRun(string configuredModel)
    {
        var events = new List<string>();
        var runFinished = new TaskCompletionSource<RunSummary>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (request, cancellationToken) =>
        {
            events.Add(request.Method.Method);

            if (request.Method == HttpMethod.Get)
            {
                Assert.AreEqual("/api/v1/models", request.RequestUri?.AbsolutePath);
                return Models(("publisher/other", ["other-worker"]),
                    ("publisher/selected", ["rss-worker"]));
            }

            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual("/api/v1/models/unload", request.RequestUri?.AbsolutePath);
            Assert.IsNotNull(request.Content);
            var body = await request.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            Assert.AreEqual("rss-worker", body.GetProperty("instance_id").GetString());
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var client = CreateClient(handler);
        var console = new RecordingGeneratorConsole();
        var cleanup = CreateCleanup(client, console, configuredModel);
        var expected = new RunSummary(2, 4, 1, 0);

        var operation = cleanup.RunAsync(async () =>
        {
            events.Add("run-start");
            var summary = await runFinished.Task;
            events.Add("run-end");
            return summary;
        });
        CollectionAssert.AreEqual(new[] { "run-start" }, events);
        runFinished.SetResult(expected);
        var actual = await operation;

        Assert.AreSame(expected, actual);
        CollectionAssert.AreEqual(new[] { "run-start", "run-end", "GET", "POST" }, events);
        Assert.IsEmpty(console.Warnings);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Run failure with successful cleanup")]
    [DataRow(true, DisplayName = "Run failure with failed cleanup")]
    public async Task RunAsync_Failure_AttemptsUnloadAndPreservesError(bool unloadFails)
    {
        var unloaded = false;
        var handler = new DelegateHandler((request, _) =>
        {
            if (request.Method == HttpMethod.Get)
                return Task.FromResult(Models(("publisher/selected", ["rss-worker"])));

            unloaded = true;
            return Task.FromResult(new HttpResponseMessage(unloadFails
                ? HttpStatusCode.InternalServerError
                : HttpStatusCode.OK));
        });
        using var client = CreateClient(handler);
        var console = new RecordingGeneratorConsole();
        var cleanup = CreateCleanup(client, console);
        var expected = new InvalidOperationException("Feed run failed.");

        var actual = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            cleanup.RunAsync(() => Task.FromException<RunSummary>(expected)));

        Assert.AreSame(expected, actual);
        Assert.IsTrue(unloaded);
        Assert.HasCount(unloadFails ? 1 : 0, console.Warnings);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Stopped run with successful cleanup")]
    [DataRow(true, DisplayName = "Stopped run with failed cleanup")]
    public async Task RunAsync_CancelledRun_UsesFreshTokenAndPreservesCancellation(bool unloadFails)
    {
        using var cancellation = new CancellationTokenSource();
        var methods = new List<HttpMethod>();
        var handler = new DelegateHandler((request, cancellationToken) =>
        {
            methods.Add(request.Method);
            Assert.IsFalse(cancellationToken.IsCancellationRequested);
            Assert.IsTrue(cancellationToken.CanBeCanceled);

            if (request.Method == HttpMethod.Get)
                return Task.FromResult(Models(("publisher/selected", ["rss-worker"])));

            return Task.FromResult(new HttpResponseMessage(unloadFails
                ? HttpStatusCode.InternalServerError
                : HttpStatusCode.OK));
        });
        using var client = CreateClient(handler);
        var console = new RecordingGeneratorConsole();
        var cleanup = CreateCleanup(client, console);

        var actual = await Assert.ThrowsAsync<OperationCanceledException>(() =>
            cleanup.RunAsync(() =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<RunSummary>(cancellation.Token);
            }));

        Assert.AreEqual(cancellation.Token, actual.CancellationToken);
        CollectionAssert.AreEqual(new[] { HttpMethod.Get, HttpMethod.Post }, methods);
        Assert.HasCount(unloadFails ? 1 : 0, console.Warnings);
    }

    [TestMethod]
    public async Task RunAsync_ConfiguredInstanceId_UnloadsOnlyThatInstance()
    {
        var unloaded = new List<string>();
        var handler = new DelegateHandler(async (request, cancellationToken) =>
        {
            if (request.Method == HttpMethod.Get)
                return Models(("publisher/selected", ["rss-worker", "second-worker"]));

            Assert.IsNotNull(request.Content);
            var body = await request.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            unloaded.Add(body.GetProperty("instance_id").GetString() ?? "");
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var client = CreateClient(handler);
        var console = new RecordingGeneratorConsole();
        var cleanup = CreateCleanup(client, console);

        await cleanup.RunAsync(() => Task.FromResult(0));

        CollectionAssert.AreEqual(new[] { "rss-worker" }, unloaded);
        Assert.IsEmpty(console.Warnings);
    }

    [TestMethod]
    public async Task RunAsync_AmbiguousModelKey_WarnsWithoutUnloading()
    {
        var methods = new List<HttpMethod>();
        var handler = new DelegateHandler((request, _) =>
        {
            methods.Add(request.Method);
            return Task.FromResult(Models(
                ("publisher/selected", ["first-worker", "second-worker"])));
        });
        using var client = CreateClient(handler);
        var console = new RecordingGeneratorConsole();
        var cleanup = CreateCleanup(client, console, "publisher/selected");

        var result = await cleanup.RunAsync(() => Task.FromResult(42));

        Assert.AreEqual(42, result);
        CollectionAssert.AreEqual(new[] { HttpMethod.Get }, methods);
        Assert.Contains("Multiple instances", Assert.ContainsSingle(console.Warnings));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Configured model already unloaded")]
    [DataRow(true, DisplayName = "Configured model absent")]
    public async Task RunAsync_NoLoadedTarget_SkipsUnload(bool modelAbsent)
    {
        var methods = new List<HttpMethod>();
        var handler = new DelegateHandler((request, _) =>
        {
            methods.Add(request.Method);
            return Task.FromResult(modelAbsent
                ? Models(("publisher/other", ["other-worker"]))
                : Models(("publisher/selected", [])));
        });
        using var client = CreateClient(handler);
        var console = new RecordingGeneratorConsole();
        var cleanup = CreateCleanup(client, console, "publisher/selected");

        var result = await cleanup.RunAsync(() => Task.FromResult(42));

        Assert.AreEqual(42, result);
        CollectionAssert.AreEqual(new[] { HttpMethod.Get }, methods);
        Assert.IsEmpty(console.Warnings);
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Model list server error")]
    [DataRow(true, DisplayName = "Model unload server error")]
    public async Task RunAsync_CleanupHttpError_WarnsAndPreservesResult(bool unloadFails)
    {
        var methods = new List<HttpMethod>();
        var handler = new DelegateHandler((request, _) =>
        {
            methods.Add(request.Method);
            return Task.FromResult(unloadFails && request.Method == HttpMethod.Get
                ? Models(("publisher/selected", ["rss-worker"]))
                : new HttpResponseMessage(HttpStatusCode.InternalServerError));
        });
        using var client = CreateClient(handler);
        var console = new RecordingGeneratorConsole();
        var cleanup = CreateCleanup(client, console);

        var result = await cleanup.RunAsync(() => Task.FromResult(42));

        Assert.AreEqual(42, result);
        CollectionAssert.AreEqual(unloadFails
            ? new[] { HttpMethod.Get, HttpMethod.Post }
            : new[] { HttpMethod.Get }, methods);
        Assert.Contains("500", Assert.ContainsSingle(console.Warnings));
    }

    [TestMethod]
    public async Task RunAsync_InvalidModelResponse_WarnsAndPreservesResult()
    {
        var handler = new DelegateHandler((_, _) => Task.FromResult(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("invalid JSON")
            }));
        using var client = CreateClient(handler);
        var console = new RecordingGeneratorConsole();
        var cleanup = CreateCleanup(client, console);

        var result = await cleanup.RunAsync(() => Task.FromResult(42));

        Assert.AreEqual(42, result);
        Assert.StartsWith("LM Studio model unload failed:", Assert.ContainsSingle(console.Warnings));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Model list deadline")]
    [DataRow(true, DisplayName = "Model unload deadline")]
    public async Task RunAsync_CleanupDeadline_CancelsRequestAndPreservesResult(bool unloadHangs)
    {
        var clock = new ManualTimeProvider();
        var requestStarted = new TaskCompletionSource<CancellationToken>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new DelegateHandler(async (request, cancellationToken) =>
        {
            if (unloadHangs && request.Method == HttpMethod.Get)
                return Models(("publisher/selected", ["rss-worker"]));

            requestStarted.SetResult(cancellationToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        using var client = CreateClient(handler);
        var console = new RecordingGeneratorConsole();
        var cleanup = CreateCleanup(client, console, timeProvider: clock);

        var operation = cleanup.RunAsync(() => Task.FromResult(42));
        var requestToken = await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(TimeSpan.FromSeconds(15), clock.DueTime);
        Assert.AreEqual(1, clock.TimerCount);
        Assert.IsFalse(requestToken.IsCancellationRequested);
        clock.Expire();
        var result = await operation.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(42, result);
        Assert.IsTrue(requestToken.IsCancellationRequested);
        Assert.AreEqual("LM Studio model unload exceeded 15 seconds.",
            Assert.ContainsSingle(console.Warnings));
    }

    private static HttpClient CreateClient(HttpMessageHandler handler)
    {
        return new HttpClient(handler)
        {
            BaseAddress = new Uri("http://127.0.0.1:1235/"),
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    private static LMStudioRunCleanup CreateCleanup(
        HttpClient client,
        IGeneratorConsole console,
        string model = "rss-worker",
        TimeProvider? timeProvider = null)
    {
        return new LMStudioRunCleanup(client, new GeneratorSettings
        {
            BaseUrl = client.BaseAddress ?? throw new InvalidOperationException(),
            Model = model,
            TimeoutMinutes = 1,
            Schedule = []
        }, console, timeProvider ?? TimeProvider.System);
    }

    private static HttpResponseMessage Models(params (string Key, string[] Instances)[] models)
    {
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                models = models.Select(model => new
                {
                    key = model.Key,
                    loaded_instances = model.Instances.Select(id => new { id })
                })
            })
        };
    }

    private sealed class DelegateHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return send(request, cancellationToken);
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private ManualTimer? timer;

        public TimeSpan DueTime { get; private set; }
        public int TimerCount { get; private set; }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            DueTime = dueTime;
            TimerCount++;
            timer = new ManualTimer(() => callback(state));
            return timer;
        }

        public void Expire()
        {
            Assert.IsNotNull(timer);
            timer.Fire();
        }

        private sealed class ManualTimer(Action callback) : ITimer
        {
            private bool disposed;

            public void Fire()
            {
                if (disposed == false)
                    callback();
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => disposed == false;

            public void Dispose() => disposed = true;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
