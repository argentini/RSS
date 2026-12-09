using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Generator.Tests;

[TestClass]
public sealed class LMStudioArticleHydratorTests
{
    [TestMethod]
    public async Task HydrateAsync_FallbackSuccess_KeepsFailedSchemaReply()
    {
        using var workspace = new TestWorkspace();
        const string reply = "{\"title\":\"Report\",\"date_published\":\"2026-12-09T15:55:00Z\",\"content_html\":\"<div>Unclosed\"}";
        var handler = new SequenceResponseHandler(CreateEvent("content", reply) + "data: [DONE]\n\n",
            CreateArticleResponse("<p>Complete reporting.</p>"));
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:1235/") };
        var hydrator = new LMStudioArticleHydrator(client, new GeneratorSettings
        {
            BaseUrl = client.BaseAddress, Model = "test-model", TimeoutMinutes = 1, Schedule = []
        });
        var prefix = Path.Combine(workspace.TempRoot, "failures", "01");

        var item = await hydrator.HydrateAsync("<article>Source reporting.</article>",
            new Uri("https://source.test/report"), new ArticleHydrationContext(prefix, 1), CancellationToken.None);

        Assert.HasCount(2, handler.Requests);
        Assert.AreEqual("<p>Complete reporting.</p>", item["content_html"]?.GetValue<string>());
        Assert.AreEqual(reply, File.ReadAllText(prefix + "-attempt1-schema.response.txt"));
        Assert.HasCount(2, Directory.GetFiles(Path.GetDirectoryName(prefix)!));
    }

    [TestMethod]
    public async Task HydrateAsync_RepairedReply_SavesOriginalFailureBeforeReturning()
    {
        using var workspace = new TestWorkspace();
        const string reply = "{\"title\":null,\"content_html\":\"<p>Full reporting.</p>\"}";
        var handler = new SequenceResponseHandler(CreateEvent("content", reply) + "data: [DONE]\n\n");
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:1235/") };
        var hydrator = new LMStudioArticleHydrator(client, new GeneratorSettings { BaseUrl = client.BaseAddress, Model = "test-model", TimeoutMinutes = 1, Schedule = [] });
        var prefix = Path.Combine(workspace.TempRoot, "failures", "Feed", "run", "01");
        var source = new Uri("https://source.test/report");

        var item = await hydrator.HydrateAsync(
            "<article><h1>Source headline</h1><time>Wed Dec 09 2026, 10:55 AM EST</time></article>",
            source, new ArticleHydrationContext(prefix, 1), CancellationToken.None);

        Assert.HasCount(1, handler.Requests);
        Assert.AreEqual("Source headline", item["title"]?.GetValue<string>());
        Assert.AreEqual("2026-12-09T10:55:00.0000000-05:00", item["date_published"]?.GetValue<string>());
        Assert.AreEqual(reply, File.ReadAllText(prefix + "-attempt1-schema.response.txt"));
        var details = JsonNode.Parse(File.ReadAllText(prefix + "-attempt1-schema.error.json"));
        Assert.AreEqual(source.AbsoluteUri, details?["source_url"]?.GetValue<string>());
        Assert.AreEqual(1, details?["attempt"]?.GetValue<int>());
        Assert.AreEqual("schema", details?["mode"]?.GetValue<string>());
        Assert.AreEqual("Model response requires title.", details?["error"]?.GetValue<string>());
        Assert.HasCount(2, Directory.GetFiles(Path.GetDirectoryName(prefix)!));
    }

    [TestMethod]
    [DataRow("<p><img src=... /></p>...", DisplayName = "Placeholder triggers fallback")]
    [DataRow("<div>The council approved the", DisplayName = "Truncation triggers fallback")]
    public async Task HydrateAsync_InvalidContent_RetriesWithoutSchemaAndRecoversPreview(string invalidContent)
    {
        const string body = "<p>The council approved the plan.</p><p>\"We agreed... after debate,\" the mayor said.</p>";
        var handler = new SequenceResponseHandler(
            CreateArticleResponse(invalidContent),
            CreateArticleResponse(body));
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:1235/") };
        var hydrator = new LMStudioArticleHydrator(client, new GeneratorSettings { BaseUrl = new Uri("http://127.0.0.1:1235/"), Model = "test-model", TimeoutMinutes = 1, Schedule = [] });
        var source = "<article><img src=\"/photo.jpg?a=1&amp;b=2\">" + body + "</article>";

        var item = await hydrator.HydrateAsync(source, new Uri("https://source.test/article"), CancellationToken.None);

        Assert.HasCount(2, handler.Requests);
        using var first = JsonDocument.Parse(handler.Requests[0]);
        using var second = JsonDocument.Parse(handler.Requests[1]);
        Assert.AreEqual("json_schema", first.RootElement.GetProperty("response_format").GetProperty("type").GetString());
        Assert.IsFalse(second.RootElement.TryGetProperty("response_format", out _));
        Assert.AreEqual(first.RootElement.GetProperty("messages").GetRawText(), second.RootElement.GetProperty("messages").GetRawText());
        Assert.AreEqual("https://source.test/photo.jpg?a=1&b=2", item["image"]?.GetValue<string>());
        Assert.EndsWith(body, item["content_html"]?.GetValue<string>());
        Assert.StartsWith("<img src=\"https://source.test/photo.jpg?a=1&amp;b=2\"", item["content_html"]?.GetValue<string>());
        Assert.AreEqual("https://source.test/article", item["id"]?.GetValue<string>());
    }

    [TestMethod]
    public async Task HydrateAsync_InvalidFallback_RejectsBothResponses()
    {
        var handler = new SequenceResponseHandler(CreateArticleResponse("..."), CreateArticleResponse("<p><img src=...></p>"));
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:1235/") };
        var hydrator = new LMStudioArticleHydrator(client, new GeneratorSettings { BaseUrl = new Uri("http://127.0.0.1:1235/"), Model = "test-model", TimeoutMinutes = 1, Schedule = [] });

        await Assert.ThrowsExactlyAsync<JsonException>(() => hydrator.HydrateAsync(
            "<article><p>The council approved the plan.</p></article>",
            new Uri("https://source.test/article"),
            CancellationToken.None));

        Assert.HasCount(2, handler.Requests);
    }

    [TestMethod]
    public async Task HydrateAsync_CancelledRequest_DoesNotRetry()
    {
        using var cancellation = new CancellationTokenSource();
        var handler = new CancelledResponseHandler(cancellation);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:1235/") };
        var hydrator = new LMStudioArticleHydrator(client, new GeneratorSettings { BaseUrl = new Uri("http://127.0.0.1:1235/"), Model = "test-model", TimeoutMinutes = 1, Schedule = [] });

        await Assert.ThrowsAsync<OperationCanceledException>(() => hydrator.HydrateAsync(
            "<article><p>Reporting.</p></article>",
            new Uri("https://source.test/article"),
            cancellation.Token));

        Assert.AreEqual(1, handler.RequestCount);
    }

    [TestMethod]
    [DataRow(true, "low", "low", DisplayName = "Low reasoning")]
    [DataRow(true, "medium", "medium", DisplayName = "Medium reasoning")]
    [DataRow(true, "xhigh", "xhigh", DisplayName = "Xhigh reasoning")]
    [DataRow(true, "auto", null, DisplayName = "Article auto effort omitted")]
    [DataRow(false, "low", "none", DisplayName = "Reasoning disabled")]
    [DataRow(false, "auto", "none", DisplayName = "Disabled reasoning overrides auto")]
    public async Task HydrateAsync_Request_MapsReasoningSettingsToEffort(
        bool useReasoning,
        string reasoningEffort,
        string? expectedEffort)
    {
        var stream = CreateEvent(
            "content",
            "{\"title\":\"Article\",\"date_published\":" +
            "\"2026-10-30T11:53:47Z\",\"content_html\":\"<p>Body</p>\"}") +
            "data: [DONE]\n\n";
        var handler = new StaticResponseHandler(stream);
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://127.0.0.1:1235/")
        };
        var hydrator = new LMStudioArticleHydrator(
            client,
            new GeneratorSettings
            {
                BaseUrl = client.BaseAddress,
                Model = "test-model",
                UseReasoning = useReasoning,
                ReasoningEffort = reasoningEffort,
                TimeoutMinutes = 1,
                Schedule = []
            });

        await hydrator.HydrateAsync(
            "<html><body>Body</body></html>",
            new Uri("https://source.test/article"),
            CancellationToken.None);

        Assert.IsNotNull(handler.RequestContent);
        using var payload = JsonDocument.Parse(handler.RequestContent);
        if (expectedEffort is null)
            Assert.IsFalse(payload.RootElement.TryGetProperty("reasoning_effort", out _));
        else
            Assert.AreEqual(
                expectedEffort,
                payload.RootElement.GetProperty("reasoning_effort").GetString());
    }

    [TestMethod]
    public async Task HydrateAsync_Request_PrefixesSystemPromptWithCavemanSkill()
    {
        var stream = CreateEvent(
            "content",
            "{\"title\":\"Article\",\"date_published\":" +
            "\"2026-10-30T11:53:47Z\",\"content_html\":\"<p>Body</p>\"}") +
            "data: [DONE]\n\n";
        var handler = new StaticResponseHandler(stream);
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://127.0.0.1:1235/")
        };
        var hydrator = new LMStudioArticleHydrator(
            client,
            new GeneratorSettings
            {
                BaseUrl = client.BaseAddress,
                Model = "test-model",
                TimeoutMinutes = 1,
                Schedule = []
            });

        await hydrator.HydrateAsync(
            "<html><body>Body</body></html>",
            new Uri("https://source.test/article"),
            CancellationToken.None);

        Assert.IsNotNull(handler.RequestContent);
        using var payload = JsonDocument.Parse(handler.RequestContent);
        var systemPrompt = payload.RootElement
            .GetProperty("messages")[0]
            .GetProperty("content")
            .GetString();

        Assert.IsNotNull(systemPrompt);
        Assert.StartsWith("/caveman\n", systemPrompt);
        Assert.DoesNotContain("id, url, and external_url", systemPrompt);
    }

    [TestMethod]
    public async Task HydrateAsync_Request_IncludesStrictJsonFeedSchema()
    {
        var stream = CreateEvent(
            "content",
            "{\"title\":\"Article\",\"date_published\":" +
            "\"2026-10-30T11:53:47Z\",\"content_html\":\"<p>Body</p>\"}") +
            "data: [DONE]\n\n";
        var handler = new StaticResponseHandler(stream);
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://127.0.0.1:1235/")
        };
        var hydrator = new LMStudioArticleHydrator(
            client,
            new GeneratorSettings
            {
                BaseUrl = client.BaseAddress,
                Model = "test-model",
                TimeoutMinutes = 1,
                Schedule = []
            });

        await hydrator.HydrateAsync(
            "<html><body>Body</body></html>",
            new Uri("https://source.test/article"),
            CancellationToken.None);

        Assert.IsNotNull(handler.RequestContent);
        using var payload = JsonDocument.Parse(handler.RequestContent);
        var responseFormat = payload.RootElement.GetProperty("response_format");
        Assert.AreEqual(
            "json_schema",
            responseFormat.GetProperty("type").GetString());
        var jsonSchema = responseFormat.GetProperty("json_schema");
        Assert.AreEqual(
            "json_feed_item",
            jsonSchema.GetProperty("name").GetString());
        Assert.IsTrue(jsonSchema.GetProperty("strict").GetBoolean());
        var schema = jsonSchema.GetProperty("schema");
        Assert.IsFalse(schema.GetProperty("additionalProperties").GetBoolean());
        var required = schema.GetProperty("required")
            .EnumerateArray()
            .Select(property => property.GetString())
            .ToArray();
        CollectionAssert.AreEqual(
            new[] { "title", "date_published", "content_html" },
            required);
        var properties = schema.GetProperty("properties");
        Assert.AreEqual(
            "string",
            properties.GetProperty("image").GetProperty("type").GetString());
        var author = properties.GetProperty("authors").GetProperty("items");
        Assert.AreEqual(1, author.GetProperty("minProperties").GetInt32());
        Assert.IsFalse(
            author.GetProperty("additionalProperties").GetBoolean());
        var authorProperties = author.GetProperty("properties")
            .EnumerateObject()
            .Select(property => property.Name)
            .ToArray();
        CollectionAssert.AreEqual(
            new[] { "name", "url", "avatar" },
            authorProperties);
        Assert.IsFalse(properties.TryGetProperty("id", out _));
        Assert.IsFalse(properties.TryGetProperty("url", out _));
        Assert.IsFalse(properties.TryGetProperty("external_url", out _));
    }

    [TestMethod]
    [DoNotParallelize]
    public async Task HydrateAsync_StreamedResponse_BuffersTokensSilently()
    {
        const string firstContent =
            "{\"title\":\"Streamed article\",\"date_published\":" +
            "\"2026-10-30T11:53:47Z\",";
        const string secondContent =
            "\"content_html\":\"<p>Body</p>\"}";
        var stream = CreateEvent("reasoning", "Thinking ") +
            CreateEvent("content", firstContent) +
            CreateEvent("content", secondContent) +
            "data: [DONE]\n\n";
        using var client = new HttpClient(
            new StaticResponseHandler(stream))
        {
            BaseAddress = new Uri("http://127.0.0.1:1235/")
        };
        var originalOutput = Console.Out;
        using var output = new StringWriter();
        Console.SetOut(output);
        var hydrator = new LMStudioArticleHydrator(
            client,
            new GeneratorSettings
            {
                BaseUrl = client.BaseAddress,
                Model = "test-model",
                TimeoutMinutes = 1,
                Schedule = []
            });
        var sourceUrl = new Uri("https://source.test/article");
        JsonObject item;

        try
        {
            item = await hydrator.HydrateAsync(
                "<html><body>Body</body></html>",
                sourceUrl,
                CancellationToken.None);
        }
        finally
        {
            Console.SetOut(originalOutput);
        }

        Assert.AreEqual(
            "Streamed article",
            item["title"]?.GetValue<string>());
        Assert.AreEqual(sourceUrl.ToString(), item["url"]?.GetValue<string>());
        Assert.AreEqual(
            "<p>Body</p>",
            item["content_html"]?.GetValue<string>());
        Assert.AreEqual("", output.ToString());
    }

    private static string CreateArticleResponse(string content)
    {
        return CreateEvent("content", JsonSerializer.Serialize(new
        {
            title = "Council decision",
            date_published = "2026-12-06T12:00:00Z",
            content_html = content
        })) + "data: [DONE]\n\n";
    }

    private sealed class SequenceResponseHandler(params string[] responses) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.IsNotNull(request.Content);
            Requests.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responses[Requests.Count - 1], Encoding.UTF8, "text/event-stream")
            };
        }
    }

    private sealed class CancelledResponseHandler(CancellationTokenSource cancellation) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            cancellation.Cancel();
            return Task.FromCanceled<HttpResponseMessage>(cancellation.Token);
        }
    }

    private static string CreateEvent(string property, string value)
    {
        var payload = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    delta = new Dictionary<string, string>
                    {
                        [property] = value
                    }
                }
            }
        });

        return "data: " + payload + "\n\n";
    }

    private sealed class StaticResponseHandler(string content)
        : HttpMessageHandler
    {
        public string? RequestContent { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestContent = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    content,
                    Encoding.UTF8,
                    "text/event-stream")
            };
        }
    }
}
