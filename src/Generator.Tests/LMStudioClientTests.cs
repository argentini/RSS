using System.Net;
using System.Text.Json;

namespace Generator.Tests;

[TestClass]
public sealed class LMStudioClientTests
{
    private const string NoModelsLoaded = """
        {"error":{"message":"No models loaded. Please load a model in the developer page or use the 'lms load' command.","type":"invalid_request_error","param":"model","code":null}}
        """;

    [TestMethod]
    public async Task ParseAsync_NoModelsLoaded_LoadsConfiguredModelAndRetries()
    {
        var handler = new ModelApiHandler(
            (HttpStatusCode.BadRequest, NoModelsLoaded),
            (HttpStatusCode.OK, """{"instance_id":"test-model-1","status":"loaded"}"""),
            (HttpStatusCode.OK, ModelTestHandler.Complete("""{"article_link_ids":[0]}""")));
        var settings = ModelTestHandler.Settings();
        using var http = new HttpClient(handler) { BaseAddress = settings.BaseUrl };
        var parser = new LMStudioIndexPageParser(http, settings);

        var links = await parser.ParseAsync("""<main><a href="/news/story">Article</a></main>""",
            new FeedConfiguration { BasePageUrl = "https://source.test/", UseIndexPage = true, LatestCount = 1 },
            CancellationToken.None);

        CollectionAssert.AreEqual(new[] { new Uri("https://source.test/news/story") }, links.ToArray());
        CollectionAssert.AreEqual(new[] { "/v1/chat/completions", "/api/v1/models/load", "/v1/chat/completions" },
            handler.Paths);
        using var firstRequest = JsonDocument.Parse(handler.Bodies[0]);
        using var loadRequest = JsonDocument.Parse(handler.Bodies[1]);
        using var retryRequest = JsonDocument.Parse(handler.Bodies[2]);
        Assert.AreEqual(settings.Model, firstRequest.RootElement.GetProperty("model").GetString());
        Assert.AreEqual(settings.Model, loadRequest.RootElement.GetProperty("model").GetString());
        Assert.AreEqual("test-model-1", retryRequest.RootElement.GetProperty("model").GetString());

        foreach (var property in firstRequest.RootElement.EnumerateObject())
            if (property.NameEquals("model") == false)
                Assert.IsTrue(JsonElement.DeepEquals(property.Value, retryRequest.RootElement.GetProperty(property.Name)));
    }

    [TestMethod]
    public async Task CompleteAsync_StillUnloadedAfterRetry_ReportsErrorWithoutLoadingAgain()
    {
        var handler = new ModelApiHandler(
            (HttpStatusCode.BadRequest, NoModelsLoaded),
            (HttpStatusCode.OK, """{"instance_id":"test-model","status":"loaded"}"""),
            (HttpStatusCode.BadRequest, NoModelsLoaded));
        var settings = ModelTestHandler.Settings();
        using var http = new HttpClient(handler) { BaseAddress = settings.BaseUrl };

        var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
            new LMStudioClient(http, settings).CompleteAsync("system", "prompt", null, CancellationToken.None));

        Assert.AreEqual("LM Studio returned 400: " + NoModelsLoaded, error.Message);
        CollectionAssert.AreEqual(new[] { "/v1/chat/completions", "/api/v1/models/load", "/v1/chat/completions" },
            handler.Paths);
    }

    [TestMethod]
    public async Task CompleteAsync_ModelLoadRejected_ReportsLoadErrorWithoutRetry()
    {
        var handler = new ModelApiHandler(
            (HttpStatusCode.BadRequest, NoModelsLoaded),
            (HttpStatusCode.NotFound, """{"error":{"message":"Model not found."}}"""));
        var settings = ModelTestHandler.Settings();
        using var http = new HttpClient(handler) { BaseAddress = settings.BaseUrl };

        var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
            new LMStudioClient(http, settings).CompleteAsync("system", "prompt", null, CancellationToken.None));

        Assert.AreEqual(HttpStatusCode.NotFound, error.StatusCode);
        StringAssert.Contains(error.Message, "Model not found.");
        CollectionAssert.AreEqual(new[] { "/v1/chat/completions", "/api/v1/models/load" }, handler.Paths);
    }

    [TestMethod]
    [DataRow("""{"error":{"message":"Invalid request.","detail":"No models loaded."}}""", DisplayName = "Different JSON error")]
    [DataRow("Bad request", DisplayName = "Plain text error")]
    public async Task CompleteAsync_OtherBadRequest_ReportsErrorWithoutModelLoad(string response)
    {
        var handler = new ModelApiHandler((HttpStatusCode.BadRequest, response));
        var settings = ModelTestHandler.Settings();
        using var http = new HttpClient(handler) { BaseAddress = settings.BaseUrl };

        var error = await Assert.ThrowsExactlyAsync<HttpRequestException>(() =>
            new LMStudioClient(http, settings).CompleteAsync("system", "prompt", null, CancellationToken.None));

        Assert.AreEqual("LM Studio returned 400: " + response, error.Message);
        CollectionAssert.AreEqual(new[] { "/v1/chat/completions" }, handler.Paths);
    }

    [TestMethod]
    [DataRow(127, false, DisplayName = "Below repeat limit")]
    [DataRow(128, false, DisplayName = "At repeat limit")]
    [DataRow(129, true, DisplayName = "Above repeat limit")]
    public async Task CompleteAsync_RepeatedCharactersAcrossChunks_EnforcesLimit(int count, bool rejects)
    {
        var handler = new ModelTestHandler(ModelTestHandler.Event(new string('\u200c', 64)) +
            ModelTestHandler.Event(new string('\u200c', count - 64)) + ModelTestHandler.Finish("stop"));
        using var http = new HttpClient(handler) { BaseAddress = ModelTestHandler.Settings().BaseUrl };
        var client = new LMStudioClient(http, ModelTestHandler.Settings());

        if (rejects)
        {
            var error = await Assert.ThrowsExactlyAsync<ModelResponseException>(() =>
                client.CompleteAsync("system", "prompt", null, CancellationToken.None));
            Assert.AreEqual("repetition", error.FinishReason);
            Assert.AreEqual(count, error.Response.Length);
        }
        else
            Assert.AreEqual(new string('\u200c', count), await client.CompleteAsync("system", "prompt", null, CancellationToken.None));
    }

    [TestMethod]
    [DataRow("length", DisplayName = "Token limit")]
    [DataRow("content_filter", DisplayName = "Filtered content")]
    public async Task CompleteAsync_UnsuccessfulFinish_PreservesPartialReply(string reason)
    {
        var handler = new ModelTestHandler(ModelTestHandler.Event("{\"block_ids\":[") + ModelTestHandler.Finish(reason));
        using var http = new HttpClient(handler) { BaseAddress = ModelTestHandler.Settings().BaseUrl };
        var error = await Assert.ThrowsExactlyAsync<ModelResponseException>(() =>
            new LMStudioClient(http, ModelTestHandler.Settings()).CompleteAsync("system", "prompt", null, CancellationToken.None));

        Assert.AreEqual(reason, error.FinishReason);
        Assert.AreEqual("{\"block_ids\":[", error.Response);
    }

    [TestMethod]
    public async Task CompleteAsync_EofWithoutTerminalEvent_RejectsCompleteLookingJson()
    {
        var handler = new ModelTestHandler(ModelTestHandler.Event("{\"block_ids\":[0]}"));
        using var http = new HttpClient(handler) { BaseAddress = ModelTestHandler.Settings().BaseUrl };
        var error = await Assert.ThrowsExactlyAsync<ModelResponseException>(() =>
            new LMStudioClient(http, ModelTestHandler.Settings()).CompleteAsync("system", "prompt", null, CancellationToken.None));
        Assert.AreEqual("eof", error.FinishReason);
    }

    [TestMethod]
    [DataRow("reasoning", "done", DisplayName = "Reasoning is not article content")]
    [DataRow("refusal", "refusal", DisplayName = "Refusal is not article content")]
    public async Task CompleteAsync_NonContentDelta_RejectsReply(string property, string reason)
    {
        var handler = new ModelTestHandler(ModelTestHandler.Event("{\"block_ids\":[0]}", property) + "data: [DONE]\n\n");
        using var http = new HttpClient(handler) { BaseAddress = ModelTestHandler.Settings().BaseUrl };
        var error = await Assert.ThrowsExactlyAsync<ModelResponseException>(() =>
            new LMStudioClient(http, ModelTestHandler.Settings()).CompleteAsync("system", "prompt", null, CancellationToken.None));
        Assert.AreEqual(reason == "done" ? null : reason, error.FinishReason);
        Assert.AreEqual("", error.Response);
    }

    [TestMethod]
    public async Task CompleteAsync_StoppedStreamWithoutDone_AcceptsContentAndSetsBudget()
    {
        var handler = new ModelTestHandler(ModelTestHandler.Event("{\"block_ids\":[0]}") + ModelTestHandler.Finish("stop"));
        using var http = new HttpClient(handler) { BaseAddress = ModelTestHandler.Settings().BaseUrl };
        var result = await new LMStudioClient(http, ModelTestHandler.Settings()).CompleteWithDetailsAsync("system", "prompt", null, CancellationToken.None);

        Assert.AreEqual("{\"block_ids\":[0]}", result.Content);
        Assert.AreEqual("stop", result.FinishReason);
        using var request = JsonDocument.Parse(handler.Requests[0]);
        Assert.AreEqual(4096, request.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [TestMethod]
    public async Task CompleteAsync_CallerCancellation_PropagatesCancellation()
    {
        var handler = new ModelTestHandler(ModelTestHandler.Complete("{}"));
        using var http = new HttpClient(handler) { BaseAddress = ModelTestHandler.Settings().BaseUrl };
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            new LMStudioClient(http, ModelTestHandler.Settings()).CompleteAsync("system", "prompt", null, cancellation.Token));
    }

    private sealed class ModelApiHandler(params (HttpStatusCode Status, string Body)[] replies) : HttpMessageHandler
    {
        internal List<string> Paths { get; } = [];
        internal List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.IsNotNull(request.RequestUri);
            Assert.IsNotNull(request.Content);
            Assert.IsLessThan(replies.Length, Paths.Count);
            var reply = replies[Paths.Count];
            Paths.Add(request.RequestUri.AbsolutePath);
            Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(reply.Status) { Content = new StringContent(reply.Body) };
        }
    }
}
