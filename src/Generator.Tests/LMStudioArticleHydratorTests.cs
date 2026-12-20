using System.Text.Json;
using System.Text.Json.Nodes;

namespace Generator.Tests;

[TestClass]
public sealed class LMStudioArticleHydratorTests
{
    private const string Selection = "{\"block_ids\":[0,1,2,3]}";

    [TestMethod]
    [DoNotParallelize]
    public async Task HydrateAsync_MixedStream_BuffersTokensSilently()
    {
        var handler = new ModelTestHandler(ModelTestHandler.Event("Checking source blocks", "reasoning") +
            ModelTestHandler.Event("{\"block_ids\":[0,") + ModelTestHandler.Event("1,2,3]}") + ModelTestHandler.Finish("stop"));
        using var client = CreateClient(handler);
        using var output = new StringWriter();
        var original = Console.Out;
        JsonObject item;

        try
        {
            Console.SetOut(output);
            item = await new LMStudioArticleHydrator(client, ModelTestHandler.Settings()).HydrateAsync(
                ArticleSourceContentTests.SourceHtml, ArticleSourceContentTests.SourceUrl, CancellationToken.None);
        }
        finally
        {
            Console.SetOut(original);
        }

        Assert.AreEqual("", output.ToString());
        Assert.AreEqual("Source report", item["title"]!.GetValue<string>());
        Assert.Contains("Second fact with a genuine... pause.", item["content_html"]!.GetValue<string>());
        Assert.HasCount(1, handler.Requests);
    }

    [TestMethod]
    public async Task HydrateAsync_CancelledInFlight_DoesNotRetryOrRecover()
    {
        using var handler = new WaitingModelHandler();
        using var client = new HttpClient(handler) { BaseAddress = ModelTestHandler.Settings().BaseUrl };
        using var cancellation = new CancellationTokenSource();
        var hydration = new LMStudioArticleHydrator(client, ModelTestHandler.Settings()).HydrateAsync(
            ArticleSourceContentTests.SourceHtml, ArticleSourceContentTests.SourceUrl, cancellation.Token);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await hydration);
        Assert.AreEqual(1, handler.CallCount);
    }

    [TestMethod]
    public async Task HydrateAsync_UnreadableSource_SkipsWithoutCallingModel()
    {
        var handler = new ModelTestHandler();
        using var client = CreateClient(handler);

        await Assert.ThrowsExactlyAsync<ArticleHydrationException>(() =>
            new LMStudioArticleHydrator(client, ModelTestHandler.Settings()).HydrateAsync(
                "<article><figure><img src='/photo.jpg'><figcaption>Only a caption.</figcaption></figure></article>",
                ArticleSourceContentTests.SourceUrl, CancellationToken.None));

        Assert.IsEmpty(handler.Requests);
    }

    [TestMethod]
    public async Task HydrateAsync_BlockSelection_ReturnsSourceTextAndWriters()
    {
        var handler = new ModelTestHandler(ModelTestHandler.Complete(Selection));
        using var client = CreateClient(handler);
        var item = await new LMStudioArticleHydrator(client, ModelTestHandler.Settings()).HydrateAsync(
            ArticleSourceContentTests.SourceHtml, ArticleSourceContentTests.SourceUrl, CancellationToken.None);

        Assert.AreEqual("Source report", item["title"]!.GetValue<string>());
        Assert.AreEqual("Ada Gray", item["authors"]![0]!["name"]!.GetValue<string>());
        Assert.Contains("Second fact with a genuine... pause.", item["content_html"]!.GetValue<string>());
        Assert.HasCount(1, handler.Requests);
    }

    [TestMethod]
    [DataRow("<p class='x9'>Copyright &copy;2026 Lantern Media &amp; Co., Inc. All Rights Reserved. 0123456789abcdef0123456789abcdef</p>",
        DisplayName = "Copyright paragraph with document identifier")]
    [DataRow("<div><small>&copy; 2020–2026 <a href='/about'>Morning Journal</a> · All rights reserved</small></div>",
        DisplayName = "Linked copyright holder with year range")]
    public async Task HydrateAsync_PreviewWithCopyrightNotice_KeepsCapturedReporting(string notice)
    {
        const string reporting = "<figure><img src=\"https://source.test/photo.jpg\"><figcaption>The council chambers.</figcaption></figure>" +
            "<p>The council approved a new evening bus route on Tuesday after hearing from workers who could not get home on existing services.</p>" +
            "<p>The transit agency said the route would run every half hour until midnight, and that it would publish a review after the first three months.</p>";
        var html = "<article><h1>Evening bus service</h1><time datetime='2026-12-10T14:00:00Z'></time>" +
            "<section>" + reporting + "</section>" + notice + "</article>";
        var handler = new ModelTestHandler(ModelTestHandler.Complete("{\"block_ids\":[0,1,2]}"));
        using var client = CreateClient(handler);

        var item = await new LMStudioArticleHydrator(client, ModelTestHandler.Settings()).HydrateAsync(
            html, ArticleSourceContentTests.SourceUrl, CancellationToken.None);

        Assert.AreEqual(reporting, item["content_html"]?.GetValue<string>());
        Assert.AreEqual("https://source.test/photo.jpg", item["image"]?.GetValue<string>());
        Assert.HasCount(1, handler.Requests);
        Assert.DoesNotContain("rights reserved", handler.Requests[0], StringComparison.OrdinalIgnoreCase);
    }

    [TestMethod]
    [DataRow(true, DisplayName = "Schema first")]
    [DataRow(false, DisplayName = "Plain JSON first")]
    public async Task HydrateAsync_FailedSelection_ChangesModeAndRecordsRecovery(bool schema)
    {
        using var workspace = new TestWorkspace();
        var prefix = Path.Combine(workspace.TempRoot, "failures", "01");
        const string failed = "{\"block_ids\":[0]}";
        var handler = new ModelTestHandler(ModelTestHandler.Complete(failed), ModelTestHandler.Complete(Selection));
        using var client = CreateClient(handler);
        var raw = Path.Combine(workspace.Root, "raw.html");
        File.WriteAllText(raw, "<html>Original capture</html>");
        var item = await new LMStudioArticleHydrator(client, ModelTestHandler.Settings(schema)).HydrateAsync(
            ArticleSourceContentTests.SourceHtml, ArticleSourceContentTests.SourceUrl,
            new ArticleHydrationContext(prefix, 1, raw), CancellationToken.None);

        Assert.HasCount(2, handler.Requests);
        using var first = JsonDocument.Parse(handler.Requests[0]);
        using var second = JsonDocument.Parse(handler.Requests[1]);
        Assert.AreEqual(schema, first.RootElement.TryGetProperty("response_format", out _));
        Assert.AreEqual(schema == false, second.RootElement.TryGetProperty("response_format", out _));
        Assert.AreNotEqual(first.RootElement.GetProperty("messages").GetRawText(), second.RootElement.GetProperty("messages").GetRawText());
        var mode = schema ? "schema" : "fallback";
        Assert.AreEqual(failed, File.ReadAllText(prefix + "-attempt1-" + mode + ".response.txt"));
        Assert.AreEqual(ArticleSourceContentTests.SourceHtml, File.ReadAllText(prefix + ".source.html"));
        Assert.AreEqual("<html>Original capture</html>", File.ReadAllText(prefix + ".raw.html"));
        var error = JsonNode.Parse(File.ReadAllText(prefix + "-attempt1-" + mode + ".error.json"));
        Assert.AreEqual("stop", error!["finish_reason"]!.GetValue<string>());
        Assert.AreEqual("test-model", error["settings"]!["Model"]!.GetValue<string>());
        Assert.AreEqual(FailedModelResponses.Hash(ArticleSourceContentTests.SourceHtml), error["source_hash"]!.GetValue<string>());
        var outcome = JsonNode.Parse(File.ReadAllText(prefix + ".outcome.json"));
        Assert.AreEqual("recovered", outcome!["status"]!.GetValue<string>());
        Assert.AreEqual("Ada Gray", item["authors"]![0]!["name"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task HydrateAsync_RepeatedBrokenReplies_RecoversRecognizedSourceBody()
    {
        using var workspace = new TestWorkspace();
        var broken = "{\"title\":\"Old placeholder\",\"content_html\":\"<figure><img src=...\"}";
        var handler = new ModelTestHandler(ModelTestHandler.Complete(broken),
            ModelTestHandler.Event("{\"block_ids\":[" + new string('\u200c', 129)));
        using var client = CreateClient(handler);
        var prefix = Path.Combine(workspace.TempRoot, "failures", "06");
        var item = await new LMStudioArticleHydrator(client, ModelTestHandler.Settings()).HydrateAsync(
            ArticleSourceContentTests.SourceHtml, ArticleSourceContentTests.SourceUrl,
            new ArticleHydrationContext(prefix, 1), CancellationToken.None);

        Assert.HasCount(2, handler.Requests);
        Assert.Contains("Original caption.", item["content_html"]!.GetValue<string>());
        var error = JsonNode.Parse(File.ReadAllText(prefix + "-attempt1-schema.error.json"));
        Assert.AreEqual("repetition", error!["finish_reason"]!.GetValue<string>());
        Assert.AreEqual("recovered", JsonNode.Parse(File.ReadAllText(prefix + ".outcome.json"))!["status"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task HydrateAsync_UnidentifiedSourceAndBadReplies_StopsAfterTwoCalls()
    {
        using var workspace = new TestWorkspace();
        var handler = new ModelTestHandler(ModelTestHandler.Complete("{}"), ModelTestHandler.Complete("{}"));
        using var client = CreateClient(handler);
        var prefix = Path.Combine(workspace.TempRoot, "failures", "01");

        await Assert.ThrowsExactlyAsync<ArticleHydrationException>(() =>
            new LMStudioArticleHydrator(client, ModelTestHandler.Settings()).HydrateAsync(
                "<article><p>Reporting.</p></article>", ArticleSourceContentTests.SourceUrl,
                new ArticleHydrationContext(prefix, 1), CancellationToken.None));

        Assert.HasCount(2, handler.Requests);
        Assert.AreEqual("skipped", JsonNode.Parse(File.ReadAllText(prefix + ".outcome.json"))!["status"]!.GetValue<string>());
    }

    [TestMethod]
    [DataRow(true, DisplayName = "Caveman prompt enabled")]
    [DataRow(false, DisplayName = "Caveman prompt disabled")]
    public async Task HydrateAsync_PromptStyleSetting_ChangesOnlySystemPrefix(bool caveman)
    {
        var handler = new ModelTestHandler(ModelTestHandler.Complete(Selection));
        using var client = CreateClient(handler);
        await new LMStudioArticleHydrator(client, ModelTestHandler.Settings(caveman: caveman)).HydrateAsync(
            ArticleSourceContentTests.SourceHtml, ArticleSourceContentTests.SourceUrl, CancellationToken.None);
        using var request = JsonDocument.Parse(handler.Requests[0]);
        var system = request.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
        Assert.AreEqual(caveman, system.StartsWith("/caveman\n", StringComparison.Ordinal));
        Assert.Contains("never rewrite source text", system);
    }

    [TestMethod]
    public async Task HydrateAsync_SchemaSetting_RequestsBlockIdsWithoutArticleBody()
    {
        var handler = new ModelTestHandler(ModelTestHandler.Complete(Selection));
        using var client = CreateClient(handler);
        await new LMStudioArticleHydrator(client, ModelTestHandler.Settings(schema: true)).HydrateAsync(
            ArticleSourceContentTests.SourceHtml, ArticleSourceContentTests.SourceUrl, CancellationToken.None);
        using var request = JsonDocument.Parse(handler.Requests[0]);
        var schema = request.RootElement.GetProperty("response_format").GetProperty("json_schema").GetProperty("schema");
        CollectionAssert.AreEqual(new[] { "block_ids" }, schema.GetProperty("required").EnumerateArray().Select(x => x.GetString()).ToArray());
        Assert.IsTrue(schema.GetProperty("properties").TryGetProperty("block_ids", out _));
        Assert.IsFalse(schema.GetProperty("properties").TryGetProperty("content_html", out _));
    }

    [TestMethod]
    [DataRow(true, "low", "low", DisplayName = "Low reasoning")]
    [DataRow(true, "medium", "medium", DisplayName = "Medium reasoning")]
    [DataRow(true, "xhigh", "xhigh", DisplayName = "High reasoning")]
    [DataRow(true, "auto", null, DisplayName = "Default model reasoning")]
    [DataRow(false, "auto", "none", DisplayName = "Disabled reasoning")]
    public async Task HydrateAsync_ReasoningSettings_PreservesConfiguredEffort(bool reasoning, string effort, string? expected)
    {
        var handler = new ModelTestHandler(ModelTestHandler.Complete(Selection));
        using var client = CreateClient(handler);
        var settings = new GeneratorSettings
        {
            BaseUrl = client.BaseAddress!, Model = "test-model", TimeoutMinutes = 1, Schedule = [],
            UseReasoning = reasoning, ReasoningEffort = effort
        };
        await new LMStudioArticleHydrator(client, settings).HydrateAsync(
            ArticleSourceContentTests.SourceHtml, ArticleSourceContentTests.SourceUrl, CancellationToken.None);
        using var request = JsonDocument.Parse(handler.Requests[0]);

        if (expected is null)
            Assert.IsFalse(request.RootElement.TryGetProperty("reasoning_effort", out _));
        else
            Assert.AreEqual(expected, request.RootElement.GetProperty("reasoning_effort").GetString());
    }

    private static HttpClient CreateClient(ModelTestHandler handler) => new(handler) { BaseAddress = ModelTestHandler.Settings().BaseUrl };

    private sealed class WaitingModelHandler : HttpMessageHandler
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int CallCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            Started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new AssertFailedException("Cancelled requests must not complete.");
        }
    }
}
