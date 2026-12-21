using System.Text.Json;
using System.Text.Json.Nodes;

namespace Generator.Tests;

[TestClass]
public sealed class GeneratorRunnerTests
{
    [TestMethod]
    [DataRow(false, DisplayName = "Successful article capture delays the next article")]
    [DataRow(true, DisplayName = "Failed article capture delays the next article")]
    public async Task PrepareHtmlAsync_ArticleCaptures_WaitsFiveSecondsAfterCompletion(bool failFirst)
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("FeedOne");
        var clock = new FixedTimeProvider(DateTimeOffset.UnixEpoch, autoAdvance: false);
        var captured = new List<string>();
        var runner = CreateRunner(CreateFeedClient("first", "second"), new DelegatePageScraper(url =>
        {
            captured.Add(url.AbsolutePath);

            if (captured.Count == 1)
            {
                Assert.IsEmpty(clock.Delays);
                clock.Advance(TimeSpan.FromSeconds(10));

                if (failFirst)
                    throw new HttpRequestException("blocked");
            }

            return "<article>Full reporting.</article>";
        }), new RecordingGitPublisher(), new RecordingGeneratorConsole(), timeProvider: clock);

        var operation = runner.PrepareHtmlAsync(workspace.Context, [configuration], CancellationToken.None);
        await clock.DelayStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        CollectionAssert.AreEqual(new[] { "/first" }, captured);
        CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(5) }, clock.Delays);
        clock.Advance(TimeSpan.FromSeconds(4));
        CollectionAssert.AreEqual(new[] { "/first" }, captured);
        Assert.IsFalse(operation.IsCompleted);

        clock.Advance(TimeSpan.FromSeconds(1));
        var summary = await operation.WaitAsync(TimeSpan.FromSeconds(5));

        CollectionAssert.AreEqual(new[] { "/first", "/second" }, captured);
        Assert.AreEqual(new RunSummary(1, failFirst ? 1 : 2, failFirst ? 1 : 0, 0), summary);
        Assert.HasCount(1, clock.Delays);
    }

    [TestMethod]
    [DataRow(0, 5, DisplayName = "No elapsed gap waits five seconds across feeds")]
    [DataRow(3, 2, DisplayName = "Partial elapsed gap waits only the remainder")]
    [DataRow(5, 0, DisplayName = "Exact elapsed gap needs no extra wait")]
    [DataRow(8, 0, DisplayName = "Long elapsed gap needs no extra wait")]
    public async Task PrepareHtmlAsync_MultipleConfigurations_DelaysOnlyArticleCaptures(
        int elapsedSeconds, int remainingSeconds)
    {
        using var workspace = new TestWorkspace();
        var first = workspace.CreateConfiguration("First", "first.json", 1);
        var second = CreateIndexConfiguration(workspace, 1);
        var clock = new FixedTimeProvider(DateTimeOffset.UnixEpoch);
        var captured = new List<string>();
        var runner = CreateRunner(CreateFeedClient("first"), new DelegatePageScraper(url =>
        {
            captured.Add(url.AbsolutePath);

            if (url.AbsolutePath == "/news/")
            {
                Assert.IsEmpty(clock.Delays);
                clock.Advance(TimeSpan.FromSeconds(elapsedSeconds));
            }

            return "<article>Full reporting.</article>";
        }), new RecordingGitPublisher(), new RecordingGeneratorConsole(),
            indexPageParser: new DelegateIndexPageParser((_, _) => [new Uri("https://source.test/second")]),
            timeProvider: clock);

        var summary = await runner.PrepareHtmlAsync(workspace.Context, [first, second], CancellationToken.None);

        Assert.AreEqual(new RunSummary(2, 2, 0, 0), summary);
        CollectionAssert.AreEqual(new[] { "/first", "/news/", "/second" }, captured);
        CollectionAssert.AreEqual(remainingSeconds > 0
            ? new[] { TimeSpan.FromSeconds(remainingSeconds) }
            : Array.Empty<TimeSpan>(), clock.Delays);
    }

    [TestMethod]
    public async Task PrepareHtmlAsync_CancelledArticleDelay_StopsBeforeNextCapture()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("FeedOne");
        using var cancellation = new CancellationTokenSource();
        var clock = new FixedTimeProvider(DateTimeOffset.UnixEpoch, autoAdvance: false);
        var captured = new List<string>();
        var publisher = new RecordingGitPublisher();
        var runner = CreateRunner(CreateFeedClient("first", "second"), new DelegatePageScraper(url =>
        {
            captured.Add(url.AbsolutePath);
            return "<article>Full reporting.</article>";
        }), publisher, new RecordingGeneratorConsole(), timeProvider: clock);
        var operation = runner.PrepareHtmlAsync(workspace.Context, [configuration], cancellation.Token);
        await clock.DelayStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() => operation.WaitAsync(TimeSpan.FromSeconds(5)));
        CollectionAssert.AreEqual(new[] { "/first" }, captured);
        Assert.AreEqual(0, publisher.CallCount);
    }

    [TestMethod]
    public async Task BuildFeedsAsync_UnknownLayout_PreservesSemanticSelectionAcrossCacheReuse()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("Unknown", latestCount: 1);
        var directory = Path.Combine(workspace.TempRoot, configuration.Name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "URLs.json"), "{\"01\":\"https://source.test/report\"}");
        File.WriteAllText(Path.Combine(directory, "01.html"), HtmlSemanticsTests.AmbiguousHtml);
        var handler = new ModelTestHandler(ModelTestHandler.Complete("{\"block_ids\":[0,1]}"));
        using var client = new HttpClient(handler) { BaseAddress = ModelTestHandler.Settings().BaseUrl };
        var runner = CreateRunner(new FakeFeedClient("unused"),
            new DelegatePageScraper(_ => throw new AssertFailedException("Unexpected download.")),
            new RecordingGitPublisher(), new RecordingGeneratorConsole(),
            new LMStudioArticleHydrator(client, ModelTestHandler.Settings()));

        var first = await runner.BuildFeedsAsync(workspace.Context, [configuration], CancellationToken.None);
        var second = await runner.BuildFeedsAsync(workspace.Context, [configuration], CancellationToken.None);

        Assert.AreEqual(new RunSummary(1, 1, 0, 0), first);
        Assert.AreEqual(first, second);
        Assert.HasCount(1, handler.Requests);
        var stamp = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "01.cache.json")))!;
        CollectionAssert.AreEqual(new[] { 0, 1 }, stamp["block_ids"]!.AsArray().Select(id => id!.GetValue<int>()).ToArray());
        var item = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "01.json")))!;
        Assert.DoesNotContain("Join our updates", item["content_html"]!.GetValue<string>());
    }

    [TestMethod]
    [DataRow("writer", DisplayName = "Cache lacks known writer")]
    [DataRow("content", DisplayName = "Cache lacks source paragraphs")]
    [DataRow("hash", DisplayName = "Cache source changed")]
    [DataRow("version", DisplayName = "Cache rules changed")]
    [DataRow("stamp", DisplayName = "Cache stamp is invalid")]
    [DataRow("date", DisplayName = "Cache has guessed source date")]
    public async Task BuildFeedsAsync_StaleOrIncompleteCache_RebuildsFromSavedHtml(string defect)
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("Saved", latestCount: 1);
        var directory = Path.Combine(workspace.TempRoot, configuration.Name);
        Directory.CreateDirectory(directory);
        var source = ArticleSourceContent.Create(ArticleSourceContentTests.SourceHtml, ArticleSourceContentTests.SourceUrl);
        var item = source.RecoverFromSource();

        if (defect == "writer")
            item.Remove("authors");
        else if (defect == "content")
            item["content_html"] = "<p>First fact.</p>";
        else if (defect == "date")
            item["date_published"] = "2026-12-01T00:00:00Z";

        File.WriteAllText(Path.Combine(directory, "URLs.json"), "{\"01\":\"https://source.test/report\"}");
        File.WriteAllText(Path.Combine(directory, "01.html"), ArticleSourceContentTests.SourceHtml);
        File.WriteAllText(Path.Combine(directory, "01.json"), item.ToJsonString());

        if (defect is "hash" or "version" or "stamp")
            File.WriteAllText(Path.Combine(directory, "01.cache.json"), defect == "stamp" ? "{\"version\":null}" :
                new JsonObject
                {
                    ["source_hash"] = defect == "hash" ? "old-source" : source.SourceHash,
                    ["version"] = defect == "version" ? 2 : 3
                }.ToJsonString());

        var hydrator = new DelegateArticleHydrator((_, _) => source.RecoverFromSource());
        var console = new RecordingGeneratorConsole();
        var runner = CreateRunner(new FakeFeedClient("unused"),
            new DelegatePageScraper(_ => throw new AssertFailedException("Saved build must avoid downloads.")),
            new RecordingGitPublisher(), console, hydrator);

        var result = await runner.BuildFeedsAsync(workspace.Context, [configuration], CancellationToken.None);

        Assert.AreEqual(new RunSummary(1, 1, 0, 0), result);
        Assert.AreEqual(1, hydrator.CallCount);
        Assert.HasCount(1, console.Warnings);
        var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "01.json")))!.AsObject();
        source.ValidateCached(saved);
        var stamp = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "01.cache.json")));
        Assert.AreEqual(source.SourceHash, stamp!["source_hash"]!.GetValue<string>());
        Assert.AreEqual(3, stamp["version"]!.GetValue<int>());
        var outcomePath = Directory.GetFiles(Path.Combine(workspace.TempRoot, "failures"), "01.outcome.json", SearchOption.AllDirectories).Single();
        Assert.AreEqual("saved", JsonNode.Parse(File.ReadAllText(outcomePath))!["status"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task BuildFeedsAsync_ValidSourceCache_ReusesWithoutModelCalls()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("Saved", latestCount: 1);
        var directory = Path.Combine(workspace.TempRoot, configuration.Name);
        Directory.CreateDirectory(directory);
        var source = ArticleSourceContent.Create(ArticleSourceContentTests.SourceHtml, ArticleSourceContentTests.SourceUrl);
        var cached = source.RecoverFromSource().ToJsonString();
        File.WriteAllText(Path.Combine(directory, "URLs.json"), "{\"01\":\"https://source.test/report\"}");
        File.WriteAllText(Path.Combine(directory, "01.html"), ArticleSourceContentTests.SourceHtml);
        File.WriteAllText(Path.Combine(directory, "01.json"), cached);
        var hydrator = new DelegateArticleHydrator((_, _) => throw new AssertFailedException("Valid cache must be reused."));
        var runner = CreateRunner(new FakeFeedClient("unused"),
            new DelegatePageScraper(_ => throw new AssertFailedException("Unexpected download.")),
            new RecordingGitPublisher(), new RecordingGeneratorConsole(), hydrator);

        var result = await runner.BuildFeedsAsync(workspace.Context, [configuration], CancellationToken.None);

        Assert.AreEqual(new RunSummary(1, 1, 0, 0), result);
        Assert.AreEqual(0, hydrator.CallCount);
        Assert.AreEqual(cached, File.ReadAllText(Path.Combine(directory, "01.json")));
        Assert.IsTrue(File.Exists(Path.Combine(directory, "01.cache.json")));
        var outcomePath = Directory.GetFiles(Path.Combine(workspace.TempRoot, "failures"), "01.outcome.json", SearchOption.AllDirectories).Single();
        Assert.AreEqual("reused", JsonNode.Parse(File.ReadAllText(outcomePath))!["status"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task BuildFeedsAsync_CanonicalAliases_MergeUnderExistingId()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("News");
        var directory = Path.Combine(workspace.TempRoot, configuration.Name);
        Directory.CreateDirectory(directory);
        var existingUrl = new Uri("https://source.test/older-slug?mod=hp_lead_pos5");
        var secondEdition = new Uri("https://source.test/report?edition=uk");
        WriteExistingFeed(configuration, CreateItem(existingUrl), CreateItem(secondEdition),
            CreateItem(new Uri("https://source.test/older-slug?mod=home_feature_1_pos_3")));
        var aliases = new[]
        {
            "https://source.test/older-slug?mod=hp_lead_pos7",
            "https://source.test/mobile/report?gclid=click",
            "https://source.test/print/report"
        };
        var manifest = new JsonObject();

        for (var index = 0; index < aliases.Length; index++)
        {
            var number = NumberedFiles.Format(index + 1, aliases.Length);
            manifest[number] = aliases[index];
            var canonicalHtml = "<link rel='canonical' href='/report?edition=us'>" + ArticleSourceContentTests.SourceHtml;
            File.WriteAllText(Path.Combine(directory, number + ".html"),
                index == 0 ? ArticleSourceContentTests.SourceHtml : canonicalHtml);

            if (index == 0)
                File.WriteAllText(Path.Combine(directory, number + ".raw.html"), canonicalHtml);
        }

        File.WriteAllText(Path.Combine(directory, "URLs.json"), manifest.ToJsonString());
        var cached = ArticleSourceContent.Create(
            ArticleSourceContentTests.SourceHtml, new Uri(aliases[0])).RecoverFromSource();
        foreach (var field in new[] { "id", "url", "external_url" })
            cached[field] = aliases[0];

        File.WriteAllText(Path.Combine(directory, "01.json"), cached.ToJsonString());
        var hydrator = new DelegateArticleHydrator((html, url) => ArticleSourceContent.Create(html, url).RecoverFromSource());
        var runner = CreateRunner(new FakeFeedClient("unused"),
            new DelegatePageScraper(_ => throw new AssertFailedException("Unexpected download.")),
            new RecordingGitPublisher(), new RecordingGeneratorConsole(), hydrator);

        var summary = await runner.BuildFeedsAsync(workspace.Context, [configuration], CancellationToken.None);

        Assert.AreEqual(new RunSummary(1, 2, 0, 0), summary);
        Assert.AreEqual(2, hydrator.CallCount);
        var items = JsonNode.Parse(File.ReadAllText(configuration.DestinationPath))?["items"]?.AsArray();
        CollectionAssert.AreEqual(new[] { existingUrl.AbsoluteUri, secondEdition.AbsoluteUri },
            items?.Select(item => item?["id"]?.GetValue<string>()).ToArray());
        CollectionAssert.AreEqual(new[] { "https://source.test/report?edition=us", secondEdition.AbsoluteUri },
            items?.Select(item => item?["url"]?.GetValue<string>()).ToArray());
    }

    [TestMethod]
    public async Task RunAsync_ResolvedTrackingVariants_RefillArticleSlots()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("News");
        var feed = new FakeFeedClient("""
            <rss><channel>
            <item><link>https://news.test/one</link></item>
            <item><link>https://news.test/two</link></item>
            <item><link>https://news.test/three</link></item>
            </channel></rss>
            """, url => new Uri(url.AbsolutePath switch
            {
                "/one" => "https://source.test/report?gclid=first",
                "/two" => "https://source.test/report?utm_source=duplicate",
                _ => "https://source.test/report?edition=uk"
            }));
        var hydrator = new DelegateArticleHydrator((html, url) => ArticleSourceContent.Create(html, url).RecoverFromSource());
        var runner = CreateRunner(feed, new DelegatePageScraper(_ => ArticleSourceContentTests.SourceHtml),
            new RecordingGitPublisher(), new RecordingGeneratorConsole(), hydrator);

        var summary = await runner.RunAsync(workspace.Context, [configuration], CancellationToken.None);

        Assert.AreEqual(new RunSummary(1, 2, 0, 0), summary);
        Assert.AreEqual(3, feed.ResolveCount);
        Assert.AreEqual(2, hydrator.CallCount);
        var items = JsonNode.Parse(File.ReadAllText(configuration.DestinationPath))?["items"]?.AsArray();
        CollectionAssert.AreEqual(new[] { "https://source.test/report", "https://source.test/report?edition=uk" },
            items?.Select(item => item?["url"]?.GetValue<string>()).ToArray());
    }

    [TestMethod]
    [DataRow(true, true, DisplayName = "Index backfills rejected canonicals")]
    [DataRow(false, true, DisplayName = "RSS backfills rejected canonicals")]
    [DataRow(false, false, DisplayName = "Exhausted source saves only accepted articles")]
    public async Task PrepareHtmlAsync_RejectedCanonical_CapturesNextEligibleArticle(bool useIndex, bool hasReplacement)
    {
        using var workspace = new TestWorkspace();
        var configuration = useIndex ? CreateIndexConfiguration(workspace, 2) : workspace.CreateConfiguration("News");
        var candidates = hasReplacement
            ? new[] { "original", "alias", "invalid", "replacement", "extra" }
            : new[] { "original", "alias", "invalid" };
        var downloads = new List<string>();
        var console = new RecordingGeneratorConsole();
        var runner = CreateRunner(CreateFeedClient(candidates), new DelegatePageScraper(url =>
        {
            if (url.AbsolutePath == "/news/")
                return "<main>Index page</main>";

            downloads.Add(url.AbsolutePath[1..]);
            return (url.AbsolutePath switch
            {
                "/original" or "/alias" => "<link rel='canonical' href='/article'>",
                "/invalid" => "<link rel='canonical' href='javascript:void(0)'>",
                _ => ""
            }) + "<article>Written reporting.</article>";
        }), new RecordingGitPublisher(), console, indexPageParser: new DelegateIndexPageParser(
            (_, _) => candidates.Select(name => new Uri("https://source.test/" + name)).ToArray()));

        var summary = await runner.PrepareHtmlAsync(workspace.Context, [configuration], CancellationToken.None);

        var expectedCount = hasReplacement ? 2 : 1;
        Assert.AreEqual(new RunSummary(1, expectedCount, 2, 0), summary);
        CollectionAssert.AreEqual(candidates.Take(hasReplacement ? 4 : 3).ToArray(), downloads);
        var directory = Path.Combine(workspace.TempRoot, configuration.Name);
        var manifest = Assert.IsInstanceOfType<JsonObject>(JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "URLs.json"))));
        Assert.HasCount(expectedCount, manifest);
        Assert.AreEqual("https://source.test/original", manifest?["01"]?.GetValue<string>());
        Assert.AreEqual(hasReplacement ? "https://source.test/replacement" : null,
            manifest?["02"]?.GetValue<string>());
        Assert.HasCount(expectedCount * 2, Directory.GetFiles(directory, "0*.html"));
        Assert.AreEqual(hasReplacement == false,
            console.Warnings.Any(warning => warning.Contains("1/2", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task RunAsync_ExcludedPaths_RefillsSlotsAndRemovesPriorTopics()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("News");
        var settings = JsonNode.Parse(File.ReadAllText(configuration.Path))!.AsObject();
        settings["ExcludedPathPrefixes"] = new JsonArray("/topic/");
        File.WriteAllText(configuration.Path, settings.ToJsonString());
        configuration = ConfigurationLoader.Load(configuration.Path, workspace.Context);
        WriteExistingFeed(configuration, CreateItem(new Uri("https://source.test/topic/old")),
            CreateItem(new Uri("https://source.test/older")));
        var scraped = new List<string>();
        var runner = CreateRunner(CreateFeedClient("topic/Powermat", "first", "second"),
            new DelegatePageScraper(url =>
            {
                scraped.Add(url.AbsolutePath);
                return "<article>Full reporting.</article>";
            }), new RecordingGitPublisher(), new RecordingGeneratorConsole());

        var summary = await runner.RunAsync(workspace.Context, [configuration], CancellationToken.None);

        Assert.AreEqual(new RunSummary(1, 2, 0, 0), summary);
        CollectionAssert.AreEqual(new[] { "/first", "/second" }, scraped);
        var feed = JsonNode.Parse(File.ReadAllText(configuration.DestinationPath));
        CollectionAssert.AreEqual(new[] { "https://source.test/first", "https://source.test/second" },
            feed?["items"]?.AsArray().Select(item => item?["id"]?.GetValue<string>()).ToArray());
        var urls = JsonNode.Parse(File.ReadAllText(Path.Combine(workspace.TempRoot, "News", "URLs.json")));
        Assert.AreEqual("https://source.test/first", urls?["01"]?.GetValue<string>());
        Assert.AreEqual("https://source.test/second", urls?["02"]?.GetValue<string>());
    }

    [TestMethod]
    public async Task BuildFeedsAsync_ExcludedPaths_DoesNotReuseCachedTopic()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("News", latestCount: 1);
        var settings = JsonNode.Parse(File.ReadAllText(configuration.Path))!.AsObject();
        settings["ExcludedPathPrefixes"] = new JsonArray("/topic/");
        File.WriteAllText(configuration.Path, settings.ToJsonString());
        configuration = ConfigurationLoader.Load(configuration.Path, workspace.Context);
        var directory = Path.Combine(workspace.TempRoot, "News");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "URLs.json"), """
            {"01":"https://source.test/topic/Powermat","02":"https://source.test/report"}
            """);
        File.WriteAllText(Path.Combine(directory, "01.json"), CreateItem(new Uri("https://source.test/topic/Powermat")).ToJsonString());
        File.WriteAllText(Path.Combine(directory, "02.json"), CreateItem(new Uri("https://source.test/report")).ToJsonString());
        var hydrator = new DelegateArticleHydrator((_, _) => throw new AssertFailedException("Cached topic was processed."));
        var runner = CreateRunner(new FakeFeedClient("unused"),
            new DelegatePageScraper(_ => throw new AssertFailedException("Unexpected browser access.")),
            new RecordingGitPublisher(), new RecordingGeneratorConsole(), hydrator);

        var summary = await runner.BuildFeedsAsync(workspace.Context, [configuration], CancellationToken.None);

        Assert.AreEqual(new RunSummary(1, 1, 0, 0), summary);
        Assert.AreEqual(0, hydrator.CallCount);
        var feed = JsonNode.Parse(File.ReadAllText(configuration.DestinationPath));
        Assert.AreEqual("https://source.test/report", feed?["items"]?[0]?["id"]?.GetValue<string>());
    }

    [TestMethod]
    public async Task PrepareHtmlAsync_ThenBuildFeedsAsync_RetainsFeedMetadataBackups()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("News", latestCount: 1);
        const string xml = """
            <rss><channel><item><link>https://news.test/report</link><title>Feed &amp; headline - Publisher</title>
            <source>Publisher</source><pubDate>Wed, 09 Dec 2026 15:55:00 GMT</pubDate></item></channel></rss>
            """;
        var hydrator = new DelegateArticleHydrator((html, url) => ArticleItemParser.ParseWithFallbacks(
            "{\"content_html\":\"<p>Full reporting.</p>\"}", url, html));
        var runner = CreateRunner(new FakeFeedClient(xml),
            new DelegatePageScraper(_ => "<article><p>Full reporting.</p></article>"),
            new RecordingGitPublisher(), new RecordingGeneratorConsole(), hydrator);

        await runner.PrepareHtmlAsync(workspace.Context, [configuration], CancellationToken.None);
        var summary = await runner.BuildFeedsAsync(workspace.Context, [configuration], CancellationToken.None);

        Assert.AreEqual(new RunSummary(1, 1, 0, 0), summary);
        var feed = JsonNode.Parse(File.ReadAllText(configuration.DestinationPath));
        Assert.AreEqual("Feed & headline", feed?["items"]?[0]?["title"]?.GetValue<string>());
        Assert.AreEqual("2026-12-09T15:55:00.0000000+00:00", feed?["items"]?[0]?["date_published"]?.GetValue<string>());
    }

    [TestMethod]
    public async Task RunAsync_RepeatedFailures_PreservesEveryReplyAcrossRuns()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("News", latestCount: 1);
        WriteExistingFeed(configuration, CreateItem(new Uri("https://source.test/prior")));
        var previousFeed = File.ReadAllText(configuration.DestinationPath);
        const string reply = "{\"title\":\"Failed report\",\"date_published\":\"2026-12-09T15:55:00Z\",\"content_html\":\"<div>Unclosed\"}";
        var handler = new ReplyModelHandler(reply);
        using var client = new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:1235/") };
        var hydrator = new LMStudioArticleHydrator(client, new GeneratorSettings { BaseUrl = client.BaseAddress, Model = "test-model", TimeoutMinutes = 1, Schedule = [] });
        var runner = CreateRunner(CreateFeedClient("report"),
            new DelegatePageScraper(_ => "<article>Full reporting.</article>"),
            new RecordingGitPublisher(), new RecordingGeneratorConsole(), hydrator);

        var first = await runner.RunAsync(workspace.Context, [configuration], CancellationToken.None);
        var second = await runner.RunAsync(workspace.Context, [configuration], CancellationToken.None);

        Assert.AreEqual(new RunSummary(0, 0, 1, 1), first);
        Assert.AreEqual(first, second);
        Assert.AreEqual(previousFeed, File.ReadAllText(configuration.DestinationPath));
        Assert.AreEqual(4, handler.RequestCount);
        var failureRoot = Path.Combine(workspace.TempRoot, "failures", "News");
        var runs = Directory.GetDirectories(failureRoot);
        Assert.HasCount(2, runs);

        foreach (var run in runs)
        {
            Assert.HasCount(2, Directory.GetFiles(run, "*.error.json"));
            Assert.AreEqual("skipped", JsonNode.Parse(File.ReadAllText(Path.Combine(run, "01.outcome.json")))!["status"]!.GetValue<string>());

            for (var attempt = 1; attempt <= 1; attempt++)
                foreach (var mode in new[] { "schema", "fallback" })
                {
                    var prefix = Path.Combine(run, $"01-attempt{attempt}-{mode}");
                    Assert.AreEqual(reply, File.ReadAllText(prefix + ".response.txt"));
                    var details = JsonNode.Parse(File.ReadAllText(prefix + ".error.json"));
                    Assert.AreEqual("https://source.test/report", details?["source_url"]?.GetValue<string>());
                    Assert.AreEqual(attempt, details?["attempt"]?.GetValue<int>());
                    Assert.AreEqual(mode, details?["mode"]?.GetValue<string>());
                    Assert.AreEqual("Model response requires nonempty block_ids.", details?["error"]?.GetValue<string>());
                }
        }
    }

    private sealed class ReplyModelHandler(string reply) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            var chunk = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content = reply } } } });
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("data: " + chunk + "\n\ndata: [DONE]\n\n", System.Text.Encoding.UTF8, "text/event-stream")
            });
        }
    }

    [TestMethod]
    [DataRow(1, DisplayName = "Index exceeds requested count")]
    [DataRow(2, DisplayName = "Index matches requested count")]
    [DataRow(5, DisplayName = "Index has fewer than requested")]
    public async Task RunAsync_IndexMode_CapturesPageAndWritesArticleUrlsWithoutGoogle(int latestCount)
    {
        using var workspace = new TestWorkspace();
        var configuration = CreateIndexConfiguration(workspace, latestCount);
        WriteExistingFeed(configuration,
            CreateItem(new Uri("https://source.test/prior-one")),
            CreateItem(new Uri("https://source.test/prior-two")),
            CreateItem(new Uri("https://source.test/prior-three")),
            CreateItem(new Uri("https://source.test/prior-four")),
            CreateItem(new Uri("https://source.test/prior-five")));
        const string indexHtml = """
            <main><article><a href="/first">First report</a></article>
            <article><a href="/second">Second report</a></article></main>
            """;
        var feedClient = new FakeFeedClient("invalid Google response");
        var captured = new List<Uri>();
        var parsed = 0;
        var parser = new DelegateIndexPageParser((html, settings) =>
        {
            parsed++;
            Assert.AreEqual(indexHtml, html);
            Assert.AreSame(configuration.Settings, settings);
            return [new Uri("https://source.test/first"), new Uri("https://source.test/second")];
        });
        var runner = CreateRunner(feedClient, new DelegatePageScraper(url =>
        {
            captured.Add(url);
            return url.AbsolutePath == "/news/" ? indexHtml : "<article>Written reporting.</article>";
        }), new RecordingGitPublisher(), new RecordingGeneratorConsole(), indexPageParser: parser);

        var summary = await runner.RunAsync(workspace.Context, [configuration], CancellationToken.None);

        Assert.AreEqual(1, summary.FeedCount);
        Assert.AreEqual(0, summary.ConfigurationFailures);
        Assert.AreEqual(0, feedClient.DownloadCount);
        Assert.AreEqual(0, feedClient.ResolveCount);
        Assert.AreEqual(1, parsed);
        CollectionAssert.AreEqual(new[]
        {
            "https://source.test/news/", "https://source.test/first", "https://source.test/second"
        }.Take(Math.Min(latestCount, 2) + 1).ToArray(), captured.Select(url => url.AbsoluteUri).ToArray());
        var workingDirectory = Path.Combine(workspace.TempRoot, configuration.Name);
        Assert.AreEqual(indexHtml, File.ReadAllText(Path.Combine(workingDirectory, "Index.html")));
        Assert.IsFalse(File.Exists(Path.Combine(workingDirectory, "GoogleNews.xml")));
        using var urls = JsonDocument.Parse(File.ReadAllText(Path.Combine(workingDirectory, "URLs.json")));
        Assert.AreEqual(Math.Min(latestCount, 2), urls.RootElement.EnumerateObject().Count());
        Assert.AreEqual("https://source.test/first", urls.RootElement.GetProperty("01").GetString());
        if (latestCount >= 2)
            Assert.AreEqual("https://source.test/second", urls.RootElement.GetProperty("02").GetString());
        Assert.IsTrue(File.Exists(Path.Combine(workingDirectory, "01.json")));
    }

    [TestMethod]
    public async Task RunAsync_IndexWithoutArticles_WritesEmptyUrlsAndPreservesFeed()
    {
        using var workspace = new TestWorkspace();
        var configuration = CreateIndexConfiguration(workspace, 2);
        const string existing = "existing feed content";
        File.WriteAllText(configuration.DestinationPath, existing);
        var captured = 0;
        var hydrator = new DelegateArticleHydrator((_, url) => CreateItem(url));
        var runner = CreateRunner(new FakeFeedClient("unused"), new DelegatePageScraper(_ =>
        {
            captured++;
            return "<body>No written articles.</body>";
        }), new RecordingGitPublisher(), new RecordingGeneratorConsole(), hydrator,
            new DelegateIndexPageParser((_, _) => []));

        var summary = await runner.RunAsync(workspace.Context, [configuration], CancellationToken.None);

        Assert.AreEqual(1, captured);
        Assert.AreEqual(0, hydrator.CallCount);
        Assert.AreEqual(1, summary.ConfigurationFailures);
        Assert.AreEqual(existing, File.ReadAllText(configuration.DestinationPath));
        using var urls = JsonDocument.Parse(File.ReadAllText(Path.Combine(
            workspace.TempRoot, configuration.Name, "URLs.json")));
        Assert.AreEqual(0, urls.RootElement.EnumerateObject().Count());
    }

    [TestMethod]
    public async Task RunAsync_IndexModelFailure_PreservesFeedAndReportsFailure()
    {
        using var workspace = new TestWorkspace();
        var configuration = CreateIndexConfiguration(workspace, 2);
        const string existing = "existing feed content";
        File.WriteAllText(configuration.DestinationPath, existing);
        var console = new RecordingGeneratorConsole();
        var runner = CreateRunner(new FakeFeedClient("unused"),
            new DelegatePageScraper(_ => "<body>Index content</body>"),
            new RecordingGitPublisher(), console, indexPageParser:
            new DelegateIndexPageParser((_, _) => throw new JsonException("Invalid index selection")));

        var summary = await runner.RunAsync(workspace.Context, [configuration], CancellationToken.None);

        Assert.AreEqual(1, summary.ConfigurationFailures);
        Assert.AreEqual(existing, File.ReadAllText(configuration.DestinationPath));
        Assert.Contains("feed-failed:Index:Invalid index selection", console.Events);
        Assert.IsFalse(File.Exists(Path.Combine(workspace.TempRoot, configuration.Name, "URLs.json")));
    }

    [TestMethod]
    public async Task RunAsync_IndexCancellation_PropagatesAndSkipsPublishing()
    {
        using var workspace = new TestWorkspace();
        var configuration = CreateIndexConfiguration(workspace, 2);
        using var cancellation = new CancellationTokenSource();
        var publisher = new RecordingGitPublisher();
        var runner = CreateRunner(new FakeFeedClient("unused"),
            new DelegatePageScraper(_ => "<body>Index content</body>"),
            publisher, new RecordingGeneratorConsole(), indexPageParser:
            new DelegateIndexPageParser((_, _) =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            }));

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(async () =>
            await runner.RunAsync(workspace.Context, [configuration], cancellation.Token));

        Assert.AreEqual(0, publisher.CallCount);
    }

    private static ConfigurationFile CreateIndexConfiguration(TestWorkspace workspace, int latestCount)
    {
        var path = workspace.WriteConfiguration("Index", workspace.CreateSettings(
            latestCount: latestCount,
            useIndexPage: true,
            basePageUrl: "https://source.test/news/",
            googleNewsUrl: ""));
        return ConfigurationLoader.Load(path, workspace.Context);
    }

    [TestMethod]
    public async Task RunAsync_ArticleFailure_WritesSuccessfulArtifactsAndFeed()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("FeedOne");
        WriteExistingFeed(
            configuration,
            CreateItem(new Uri("https://source.test/prior-one")),
            CreateItem(new Uri("https://source.test/prior-two")));
        var oldWorkingDirectory = Path.Combine(
            workspace.TempRoot,
            configuration.Name);
        Directory.CreateDirectory(oldWorkingDirectory);
        var stalePath = Path.Combine(oldWorkingDirectory, "stale.txt");
        File.WriteAllText(stalePath, "stale");
        var publisher = new RecordingGitPublisher();
        var console = new RecordingGeneratorConsole();
        var runner = CreateRunner(
            CreateFeedClient("first", "second"),
            new DelegatePageScraper(url =>
                url.AbsolutePath.EndsWith(
                    "second",
                    StringComparison.Ordinal)
                    ? throw new HttpRequestException("blocked")
                    : "<html><body>First</body></html>"),
            publisher,
            console);

        var summary = await runner.RunAsync(
            workspace.Context,
            [configuration],
            CancellationToken.None);

        Assert.AreEqual(1, summary.FeedCount);
        Assert.AreEqual(2, summary.ItemCount);
        Assert.AreEqual(1, summary.SkippedArticles);
        Assert.AreEqual(0, summary.ConfigurationFailures);
        Assert.IsFalse(File.Exists(stalePath));
        var workingDirectory = Path.Combine(
            workspace.TempRoot,
            configuration.Name);
        Assert.IsTrue(File.Exists(
            Path.Combine(workingDirectory, "GoogleNews.xml")));
        Assert.IsTrue(File.Exists(
            Path.Combine(workingDirectory, "URLs.json")));
        Assert.IsTrue(File.Exists(
            Path.Combine(workingDirectory, "01.html")));
        Assert.IsFalse(File.Exists(
            Path.Combine(workingDirectory, "02.html")));
        Assert.IsTrue(File.Exists(
            Path.Combine(workingDirectory, "01.json")));
        var files = Directory.GetFiles(workingDirectory)
            .Select(Path.GetFileName)
            .Order(StringComparer.Ordinal)
            .ToArray();
        CollectionAssert.AreEqual(
            new[]
            {
                "01.cache.json",
                "01.html",
                "01.json",
                "01.raw.html",
                "GoogleNews.xml",
                "URLs.json"
            },
            files);
        using var urls = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(workingDirectory, "URLs.json")));
        Assert.AreEqual(
            "https://source.test/first",
            urls.RootElement.GetProperty("01").GetString());
        Assert.IsFalse(urls.RootElement.TryGetProperty("02", out _));
        using var feed = JsonDocument.Parse(
            File.ReadAllText(configuration.DestinationPath));
        Assert.AreEqual(
            "https://jsonfeed.org/version/1.1",
            feed.RootElement.GetProperty("version").GetString());
        Assert.AreEqual(
            configuration.Settings.FeedName,
            feed.RootElement.GetProperty("title").GetString());
        Assert.AreEqual(
            configuration.Settings.FeedHomePageUrl,
            feed.RootElement.GetProperty("home_page_url").GetString());
        Assert.AreEqual(
            configuration.Settings.FeedUrl,
            feed.RootElement.GetProperty("feed_url").GetString());
        Assert.AreEqual(
            configuration.Settings.FeedIconUrl,
            feed.RootElement.GetProperty("icon").GetString());
        Assert.AreEqual(
            configuration.Settings.FeedFaviconUrl,
            feed.RootElement.GetProperty("favicon").GetString());
        Assert.AreEqual(
            2,
            feed.RootElement.GetProperty("items").GetArrayLength());
        Assert.AreEqual(1, publisher.CallCount);
        Assert.AreEqual(1, publisher.RestoreCount);
        Assert.HasCount(1, publisher.Destinations);
        Assert.AreEqual(
            configuration.DestinationPath,
            publisher.Destinations[0]);
        CollectionAssert.AreEqual(
            new[]
            {
                GenerationPhase.Prepare,
                GenerationPhase.Download,
                GenerationPhase.Resolve,
                GenerationPhase.Render,
                GenerationPhase.Hydrate,
                GenerationPhase.Write,
                GenerationPhase.Publish
            },
            console.Phases);
        Assert.HasCount(2, console.Warnings);
        StringAssert.Contains(
            console.Warnings[0],
            "Article 02 render skipped");
        Assert.Contains("1/2 articles", console.Warnings[1]);
    }

    [TestMethod]
    public async Task RunAsync_AllArticlesFail_PreservesExistingFeed()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("FeedOne");
        const string existingFeed = "existing feed content";
        File.WriteAllText(configuration.DestinationPath, existingFeed);
        var publisher = new RecordingGitPublisher();
        var runner = CreateRunner(
            CreateFeedClient("first", "second"),
            new DelegatePageScraper(_ =>
                throw new HttpRequestException("blocked")),
            publisher,
            new RecordingGeneratorConsole());

        var summary = await runner.RunAsync(
            workspace.Context,
            [configuration],
            CancellationToken.None);

        Assert.AreEqual(0, summary.FeedCount);
        Assert.AreEqual(0, summary.ItemCount);
        Assert.AreEqual(2, summary.SkippedArticles);
        Assert.AreEqual(1, summary.ConfigurationFailures);
        Assert.AreEqual(
            existingFeed,
            File.ReadAllText(configuration.DestinationPath));
        Assert.AreEqual(1, publisher.CallCount);
        Assert.HasCount(1, publisher.Destinations);
    }

    [TestMethod]
    public async Task RunAsync_MultipleConfigurations_PublishesOnceAfterBothFeeds()
    {
        using var workspace = new TestWorkspace();
        var first = workspace.CreateConfiguration(
            "FirstFeed",
            "first.json",
            1);
        var second = workspace.CreateConfiguration(
            "SecondFeed",
            "second.json",
            1);
        var publisher = new RecordingGitPublisher
        {
            BeforePublish = paths =>
            {
                for (var index = 0; index < paths.Count; index++)
                    Assert.IsTrue(File.Exists(paths[index]));
            }
        };
        var runner = CreateRunner(
            CreateFeedClient("article"),
            new DelegatePageScraper(_ => "<html>Article</html>"),
            publisher,
            new RecordingGeneratorConsole());

        var summary = await runner.RunAsync(
            workspace.Context,
            [first, second],
            CancellationToken.None);

        Assert.AreEqual(2, summary.FeedCount);
        Assert.AreEqual(1, publisher.CallCount);
        Assert.HasCount(2, publisher.Destinations);
    }

    [TestMethod]
    public async Task RunAsync_HydrationFailure_SkipsOnlyFailedArticle()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("FeedOne");
        WriteExistingFeed(
            configuration,
            CreateItem(new Uri("https://source.test/prior-one")),
            CreateItem(new Uri("https://source.test/prior-two")));
        var publisher = new RecordingGitPublisher();
        var hydrator = new DelegateArticleHydrator((_, sourceUrl) =>
        {
            if (sourceUrl.AbsolutePath.EndsWith(
                "second",
                StringComparison.Ordinal))
                throw new JsonException("invalid model output");

            return CreateItem(sourceUrl);
        });
        var runner = CreateRunner(
            CreateFeedClient("first", "second"),
            new DelegatePageScraper(_ => "<html>Article</html>"),
            publisher,
            new RecordingGeneratorConsole(),
            hydrator);

        var summary = await runner.RunAsync(
            workspace.Context,
            [configuration],
            CancellationToken.None);

        Assert.AreEqual(2, summary.ItemCount);
        Assert.AreEqual(1, summary.SkippedArticles);
        var workingDirectory = Path.Combine(
            workspace.TempRoot,
            configuration.Name);
        Assert.IsTrue(File.Exists(
            Path.Combine(workingDirectory, "02.html")));
        Assert.IsFalse(File.Exists(
            Path.Combine(workingDirectory, "02.json")));
        Assert.AreEqual(1, publisher.CallCount);
    }

    [TestMethod]
    public async Task RunAsync_OneFreshItem_MergesPriorItemsAndPreservesDepth()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("FeedOne");
        WriteExistingFeed(
            configuration,
            CreateLegacyItem(new Uri("https://source.test/first")),
            CreateLegacyItem(new Uri("https://source.test/older-one")),
            CreateLegacyItem(new Uri("https://source.test/older-two")));
        var publisher = new RecordingGitPublisher();
        var runner = CreateRunner(
            CreateFeedClient("first", "second"),
            new DelegatePageScraper(url =>
                url.AbsolutePath.EndsWith(
                    "second",
                    StringComparison.Ordinal)
                    ? throw new HttpRequestException("blocked")
                    : "<html>Article</html>"),
            publisher,
            new RecordingGeneratorConsole());

        var summary = await runner.RunAsync(
            workspace.Context,
            [configuration],
            CancellationToken.None);

        using var feed = JsonDocument.Parse(
            File.ReadAllText(configuration.DestinationPath));
        var items = feed.RootElement.GetProperty("items");
        Assert.AreEqual(1, summary.FeedCount);
        Assert.AreEqual(3, summary.ItemCount);
        Assert.AreEqual(3, items.GetArrayLength());
        Assert.AreEqual(
            "https://source.test/first",
            items[0].GetProperty("id").GetString());
        Assert.AreEqual(
            "https://source.test/older-one",
            items[1].GetProperty("id").GetString());
        Assert.AreEqual(
            "https://source.test/older-two",
            items[2].GetProperty("id").GetString());
        Assert.AreEqual(
            JsonValueKind.Object,
            items[1].GetProperty("authors")[0].ValueKind);
        Assert.AreEqual(
            "Writer",
            items[1].GetProperty("authors")[0]
                .GetProperty("name")
                .GetString());
        Assert.AreEqual(1, publisher.CallCount);
    }

    [TestMethod]
    public async Task RunAsync_ExcludedHosts_SkipsNewAndSavedItemsAcrossRuns()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("FeedOne");
        var settings = JsonNode.Parse(File.ReadAllText(configuration.Path))?.AsObject()
            ?? throw new InvalidOperationException("Test configuration is missing.");
        settings["ExcludedHosts"] = new JsonArray("FORUMS.source.test", "community.source.test");
        File.WriteAllText(configuration.Path, settings.ToJsonString());
        configuration = ConfigurationLoader.Load(configuration.Path, workspace.Context);

        var first = new Uri("https://source.test/first");
        var second = new Uri("https://source.test/second");
        var older = new Uri("https://source.test/older");
        WriteExistingFeed(
            configuration,
            CreateItem(first),
            CreateItem(second),
            CreateItem(older),
            CreateItem(new Uri("https://forums.source.test/old-copy")),
            CreateItem(new Uri("https://community.source.test/another-copy")));

        var scraped = new List<Uri>();
        var runner = CreateRunner(
            new FakeFeedClient(
                """
                <rss><channel>
                  <item><link>https://news.test/forum</link></item>
                  <item><link>https://news.test/community</link></item>
                  <item><link>https://news.test/first</link></item>
                  <item><link>https://news.test/second</link></item>
                </channel></rss>
                """,
                url => url.AbsolutePath switch
                {
                    "/forum" => new Uri("https://forums.source.test./new-copy"),
                    "/community" => new Uri("https://community.source.test/new-copy"),
                    "/first" => first,
                    _ => second
                }),
            new DelegatePageScraper(url =>
            {
                scraped.Add(url);
                return "<html>Article</html>";
            }),
            new RecordingGitPublisher(),
            new RecordingGeneratorConsole());

        var firstRun = await runner.RunAsync(
            workspace.Context, [configuration], CancellationToken.None);
        var firstFeed = File.ReadAllText(configuration.DestinationPath);
        var secondRun = await runner.RunAsync(
            workspace.Context, [configuration], CancellationToken.None);
        var secondFeed = File.ReadAllText(configuration.DestinationPath);

        Assert.AreEqual(1, firstRun.FeedCount);
        Assert.AreEqual(firstRun, secondRun);
        Assert.AreEqual(firstFeed, secondFeed);
        CollectionAssert.AreEqual(new[] { first, second, first, second }, scraped);
        using var feed = JsonDocument.Parse(secondFeed);
        var ids = feed.RootElement.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()).ToArray();
        CollectionAssert.AreEqual(
            new[] { first.AbsoluteUri, second.AbsoluteUri, older.AbsoluteUri }, ids);
    }

    [TestMethod]
    public async Task RunAsync_ShallowCandidate_DoesNotCreateDestination()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("FeedOne");
        var publisher = new RecordingGitPublisher();
        var console = new RecordingGeneratorConsole();
        var runner = CreateRunner(
            CreateFeedClient("first"),
            new DelegatePageScraper(_ => "<html>Article</html>"),
            publisher,
            console);

        var summary = await runner.RunAsync(
            workspace.Context,
            [configuration],
            CancellationToken.None);

        Assert.AreEqual(0, summary.FeedCount);
        Assert.AreEqual(0, summary.ItemCount);
        Assert.AreEqual(1, summary.ConfigurationFailures);
        Assert.IsFalse(File.Exists(configuration.DestinationPath));
        Assert.AreEqual(1, publisher.CallCount);
        Assert.HasCount(2, console.Warnings);
        Assert.Contains("1/2 articles", console.Warnings[0]);
        StringAssert.Contains(console.Warnings[1], "2 required");
    }

    [TestMethod]
    public async Task RunAsync_InvalidExistingFeed_PreservesDestination()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("FeedOne");
        const string existingFeed = "invalid existing feed";
        File.WriteAllText(configuration.DestinationPath, existingFeed);
        var publisher = new RecordingGitPublisher();
        var runner = CreateRunner(
            CreateFeedClient("first", "second"),
            new DelegatePageScraper(_ => "<html>Article</html>"),
            publisher,
            new RecordingGeneratorConsole());

        var summary = await runner.RunAsync(
            workspace.Context,
            [configuration],
            CancellationToken.None);

        Assert.AreEqual(0, summary.FeedCount);
        Assert.AreEqual(1, summary.ConfigurationFailures);
        Assert.AreEqual(
            existingFeed,
            File.ReadAllText(configuration.DestinationPath));
        Assert.AreEqual(1, publisher.CallCount);
    }

    [TestMethod]
    public async Task RunAsync_ShallowRenderedArticle_DoesNotHydrate()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("FeedOne", latestCount: 1);
        const string existingFeed = "existing feed content";
        File.WriteAllText(configuration.DestinationPath, existingFeed);
        var publisher = new RecordingGitPublisher();
        var hydrator = new DelegateArticleHydrator(
            (_, sourceUrl) => CreateItem(sourceUrl));
        var runner = CreateRunner(
            CreateFeedClient("article"),
            new DelegatePageScraper(_ =>
                "<html><head><title>Source</title></head><body></body></html>"),
            publisher,
            new RecordingGeneratorConsole(),
            hydrator);

        var summary = await runner.RunAsync(
            workspace.Context,
            [configuration],
            CancellationToken.None);

        Assert.AreEqual(0, hydrator.CallCount);
        Assert.AreEqual(1, summary.SkippedArticles);
        var captureOutcome = Directory.GetFiles(Path.Combine(workspace.TempRoot, "failures"), "01.outcome.json", SearchOption.AllDirectories).Single();
        var capture = JsonNode.Parse(File.ReadAllText(captureOutcome));
        Assert.AreEqual("capture", capture!["mode"]!.GetValue<string>());
        Assert.AreEqual("skipped", capture["status"]!.GetValue<string>());
        Assert.IsTrue(File.Exists(captureOutcome.Replace(".outcome.json", ".raw.html")));
        Assert.AreEqual(
            existingFeed,
            File.ReadAllText(configuration.DestinationPath));
        Assert.AreEqual(1, publisher.CallCount);
    }

    [TestMethod]
    public async Task RunAsync_RenderedArticle_CleansHtmlBeforeSavingAndHydration()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("FeedOne", latestCount: 1);
        string? hydratedHtml = null;
        var hydrator = new DelegateArticleHydrator((html, sourceUrl) =>
        {
            hydratedHtml = html;
            return CreateItem(sourceUrl);
        });
        var runner = CreateRunner(
            CreateFeedClient("article"),
            new DelegatePageScraper(_ => """
                <article>
                    <p>Useful body.</p>
                    <script>script marker</script>
                </article>
                """),
            new RecordingGitPublisher(),
            new RecordingGeneratorConsole(),
            hydrator);

        await runner.RunAsync(
            workspace.Context,
            [configuration],
            CancellationToken.None);

        var savedHtml = File.ReadAllText(Path.Combine(
            workspace.TempRoot,
            configuration.Name,
            "01.html"));
        Assert.AreEqual(savedHtml, hydratedHtml);
        StringAssert.Contains(savedHtml, "Useful body.");
        Assert.IsFalse(savedHtml.Contains("script marker", StringComparison.Ordinal));
        Assert.IsFalse(savedHtml.Contains("<script", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Saved Google News run")]
    [DataRow(true, DisplayName = "Saved index page run")]
    public async Task BuildFeedsAsync_MixedSavedArticles_ReusesJsonFinishesHtmlAndPublishes(bool useIndexPage)
    {
        using var workspace = new TestWorkspace();
        var configuration = useIndexPage
            ? CreateIndexConfiguration(workspace, 2)
            : workspace.CreateConfiguration("News");
        var directory = Path.Combine(workspace.TempRoot, configuration.Name);
        Directory.CreateDirectory(directory);
        const string urls = """
            {"02":"https://source.test/pending","01":"https://source.test/cached"}
            """;
        const string html = "<article>Saved reporting awaiting extraction.</article>";
        var cached = CreateItem(new Uri("https://source.test/cached")).ToJsonString();
        File.WriteAllText(Path.Combine(directory, "URLs.json"), urls);
        File.WriteAllText(Path.Combine(directory, "01.json"), cached);
        File.WriteAllText(Path.Combine(directory, "02.html"), html);
        File.WriteAllText(Path.Combine(directory, "Index.html"), "saved index");
        var feedClient = new FakeFeedClient("unused");
        var hydrator = new DelegateArticleHydrator((content, url) =>
        {
            Assert.AreEqual(html, content);
            Assert.AreEqual("https://source.test/pending", url.AbsoluteUri);
            return CreateItem(url);
        });
        var publisher = new RecordingGitPublisher
        {
            BeforePublish = _ => Assert.IsTrue(File.Exists(configuration.DestinationPath))
        };
        var console = new RecordingGeneratorConsole();
        var runner = CreateRunner(feedClient,
            new DelegatePageScraper(_ => throw new AssertFailedException("Unexpected browser access.")),
            publisher, console, hydrator);

        var summary = await runner.BuildFeedsAsync(
            workspace.Context, [configuration], CancellationToken.None);

        Assert.AreEqual(new RunSummary(1, 2, 0, 0), summary);
        Assert.AreEqual(0, feedClient.DownloadCount);
        Assert.AreEqual(0, feedClient.ResolveCount);
        Assert.AreEqual(1, hydrator.CallCount);
        Assert.AreEqual(1, publisher.RestoreCount);
        Assert.AreEqual(1, publisher.CallCount);
        CollectionAssert.AreEqual(new[] { configuration.DestinationPath }, publisher.Destinations.ToArray());
        Assert.AreEqual(urls, File.ReadAllText(Path.Combine(directory, "URLs.json")));
        Assert.AreEqual(cached, File.ReadAllText(Path.Combine(directory, "01.json")));
        Assert.AreEqual(html, File.ReadAllText(Path.Combine(directory, "02.html")));
        Assert.AreEqual("saved index", File.ReadAllText(Path.Combine(directory, "Index.html")));
        var generated = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "02.json")));
        Assert.AreEqual("https://source.test/pending", generated?["id"]?.GetValue<string>());
        var feed = JsonNode.Parse(File.ReadAllText(configuration.DestinationPath));
        CollectionAssert.AreEqual(new[] { "https://source.test/cached", "https://source.test/pending" },
            feed?["items"]?.AsArray().Select(item => item?["id"]?.GetValue<string>()).ToArray());
        CollectionAssert.AreEqual(new[]
        {
            GenerationPhase.Prepare, GenerationPhase.Hydrate,
            GenerationPhase.Write, GenerationPhase.Publish
        }, console.Phases);
    }

    [TestMethod]
    [DataRow("{", DisplayName = "Interrupted JSON write")]
    [DataRow("[]", DisplayName = "Wrong JSON shape")]
    [DataRow("{\"id\":\"saved\"}", DisplayName = "Invalid feed item")]
    public async Task BuildFeedsAsync_InvalidSavedJson_RetriesSavedHtml(string invalidJson)
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("News", latestCount: 1);
        var directory = Path.Combine(workspace.TempRoot, configuration.Name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "URLs.json"), """
            {"01":"https://source.test/recovered"}
            """);
        File.WriteAllText(Path.Combine(directory, "01.json"), invalidJson);
        File.WriteAllText(Path.Combine(directory, "01.html"), "<article>Saved article.</article>");
        var hydrator = new DelegateArticleHydrator((_, url) => CreateItem(url));
        var console = new RecordingGeneratorConsole();
        var publisher = new RecordingGitPublisher();
        var runner = CreateRunner(new FakeFeedClient("unused"),
            new DelegatePageScraper(_ => throw new AssertFailedException("Unexpected browser access.")),
            publisher, console, hydrator);

        var summary = await runner.BuildFeedsAsync(
            workspace.Context, [configuration], CancellationToken.None);

        Assert.AreEqual(new RunSummary(1, 1, 0, 0), summary);
        Assert.AreEqual(1, hydrator.CallCount);
        Assert.AreEqual(1, publisher.CallCount);
        Assert.HasCount(1, console.Warnings);
        StringAssert.Contains(console.Warnings[0], "retrying saved HTML");
        var item = JsonNode.Parse(File.ReadAllText(Path.Combine(directory, "01.json")));
        Assert.AreEqual("https://source.test/recovered", item?["id"]?.GetValue<string>());
    }

    [TestMethod]
    [DataRow(null, DisplayName = "Missing workspace")]
    [DataRow("", DisplayName = "Missing URL manifest")]
    [DataRow("{", DisplayName = "Malformed URL manifest")]
    [DataRow("[]", DisplayName = "Non-object URL manifest")]
    [DataRow("{\"../outside\":\"https://source.test/article\"}", DisplayName = "Invalid saved filename")]
    [DataRow("{\"01\":\"file:///outside\"}", DisplayName = "Invalid article URL")]
    public async Task BuildFeedsAsync_UnusableWorkspace_PreservesFeed(string? manifest)
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("News");
        const string existing = "existing feed stays untouched";
        File.WriteAllText(configuration.DestinationPath, existing);
        var directory = Path.Combine(workspace.TempRoot, configuration.Name);
        if (manifest is not null)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "01.html"), "saved HTML");
            if (manifest.Length > 0)
                File.WriteAllText(Path.Combine(directory, "URLs.json"), manifest);
        }
        var hydrator = new DelegateArticleHydrator((_, url) => CreateItem(url));
        var console = new RecordingGeneratorConsole();
        var runner = CreateRunner(new FakeFeedClient("unused"),
            new DelegatePageScraper(_ => throw new AssertFailedException("Unexpected browser access.")),
            new RecordingGitPublisher(), console, hydrator);

        var summary = await runner.BuildFeedsAsync(
            workspace.Context, [configuration], CancellationToken.None);

        Assert.AreEqual(new RunSummary(0, 0, 0, 1), summary);
        Assert.AreEqual(0, hydrator.CallCount);
        Assert.AreEqual(existing, File.ReadAllText(configuration.DestinationPath));
        Assert.IsTrue(console.Events.Any(value => value.StartsWith("feed-failed:News:", StringComparison.Ordinal)));
        if (manifest is null)
            Assert.IsFalse(Directory.Exists(directory));
        else
            Assert.AreEqual("saved HTML", File.ReadAllText(Path.Combine(directory, "01.html")));
    }

    [TestMethod]
    public async Task BuildFeedsAsync_MissingArticle_MergesSavedItemWithPriorFeed()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("News");
        WriteExistingFeed(configuration,
            CreateItem(new Uri("https://source.test/prior-one")),
            CreateItem(new Uri("https://source.test/prior-two")));
        var directory = Path.Combine(workspace.TempRoot, configuration.Name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "URLs.json"), """
            {"01":"https://source.test/cached","02":"https://source.test/missing"}
            """);
        File.WriteAllText(Path.Combine(directory, "01.json"),
            CreateItem(new Uri("https://source.test/cached")).ToJsonString());
        var publisher = new RecordingGitPublisher();
        var hydrator = new DelegateArticleHydrator((_, url) => CreateItem(url));
        var runner = CreateRunner(new FakeFeedClient("unused"),
            new DelegatePageScraper(_ => throw new AssertFailedException("Unexpected browser access.")),
            publisher, new RecordingGeneratorConsole(), hydrator);

        var summary = await runner.BuildFeedsAsync(
            workspace.Context, [configuration], CancellationToken.None);

        Assert.AreEqual(new RunSummary(1, 2, 1, 0), summary);
        Assert.AreEqual(0, hydrator.CallCount);
        Assert.AreEqual(1, publisher.CallCount);
        var feed = JsonNode.Parse(File.ReadAllText(configuration.DestinationPath));
        CollectionAssert.AreEqual(new[] { "https://source.test/cached", "https://source.test/prior-one" },
            feed?["items"]?.AsArray().Select(item => item?["id"]?.GetValue<string>()).ToArray());
    }

    [TestMethod]
    public async Task BuildFeedsAsync_CancelledHydration_PreservesArtifactsAndSkipsPublishing()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("News", latestCount: 1);
        var directory = Path.Combine(workspace.TempRoot, configuration.Name);
        Directory.CreateDirectory(directory);
        const string urls = "{\"01\":\"https://source.test/pending\"}";
        const string html = "<article>Pending article.</article>";
        File.WriteAllText(Path.Combine(directory, "URLs.json"), urls);
        File.WriteAllText(Path.Combine(directory, "01.html"), html);
        using var cancellation = new CancellationTokenSource();
        var publisher = new RecordingGitPublisher();
        var runner = CreateRunner(new FakeFeedClient("unused"),
            new DelegatePageScraper(_ => throw new AssertFailedException("Unexpected browser access.")),
            publisher, new RecordingGeneratorConsole(), new DelegateArticleHydrator((_, _) =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            }));

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            runner.BuildFeedsAsync(workspace.Context, [configuration], cancellation.Token));

        Assert.AreEqual(0, publisher.CallCount);
        Assert.AreEqual(urls, File.ReadAllText(Path.Combine(directory, "URLs.json")));
        Assert.AreEqual(html, File.ReadAllText(Path.Combine(directory, "01.html")));
        Assert.IsFalse(File.Exists(configuration.DestinationPath));
    }

    [TestMethod]
    public async Task BuildFeedsAsync_CompletedConfigurations_PublishesOnceAfterBothFeeds()
    {
        using var workspace = new TestWorkspace();
        var configurations = new[]
        {
            workspace.CreateConfiguration("First", "first.json", 1),
            workspace.CreateConfiguration("Second", "second.json", 1)
        };
        for (var index = 0; index < configurations.Length; index++)
        {
            var directory = Path.Combine(workspace.TempRoot, configurations[index].Name);
            Directory.CreateDirectory(directory);
            var url = new Uri("https://source.test/" + configurations[index].Name);
            File.WriteAllText(Path.Combine(directory, "URLs.json"),
                new JsonObject { ["01"] = url.AbsoluteUri }.ToJsonString());
            File.WriteAllText(Path.Combine(directory, "01.json"), CreateItem(url).ToJsonString());
        }
        var publisher = new RecordingGitPublisher
        {
            BeforePublish = paths =>
            {
                Assert.HasCount(2, paths);
                for (var index = 0; index < configurations.Length; index++)
                {
                    var feed = JsonNode.Parse(File.ReadAllText(configurations[index].DestinationPath));
                    Assert.AreEqual("https://source.test/" + configurations[index].Name,
                        feed?["items"]?[0]?["id"]?.GetValue<string>());
                }
            }
        };
        var hydrator = new DelegateArticleHydrator((_, _) =>
            throw new AssertFailedException("Completed articles must be reused."));
        var runner = CreateRunner(new FakeFeedClient("unused"),
            new DelegatePageScraper(_ => throw new AssertFailedException("Unexpected browser access.")),
            publisher, new RecordingGeneratorConsole(), hydrator);

        var summary = await runner.BuildFeedsAsync(
            workspace.Context, configurations, CancellationToken.None);

        Assert.AreEqual(new RunSummary(2, 2, 0, 0), summary);
        Assert.AreEqual(0, hydrator.CallCount);
        Assert.AreEqual(1, publisher.CallCount);
    }

    [TestMethod]
    public async Task BuildFeedsAsync_EmptySavedUrls_PreservesFeed()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("News");
        const string existing = "existing feed stays untouched";
        File.WriteAllText(configuration.DestinationPath, existing);
        var directory = Path.Combine(workspace.TempRoot, configuration.Name);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "URLs.json"), "{}");
        var hydrator = new DelegateArticleHydrator((_, url) => CreateItem(url));
        var runner = CreateRunner(new FakeFeedClient("unused"),
            new DelegatePageScraper(_ => throw new AssertFailedException("Unexpected browser access.")),
            new RecordingGitPublisher(), new RecordingGeneratorConsole(), hydrator);

        var summary = await runner.BuildFeedsAsync(
            workspace.Context, [configuration], CancellationToken.None);

        Assert.AreEqual(new RunSummary(0, 0, 0, 1), summary);
        Assert.AreEqual(0, hydrator.CallCount);
        Assert.AreEqual(existing, File.ReadAllText(configuration.DestinationPath));
        Assert.AreEqual("{}", File.ReadAllText(Path.Combine(directory, "URLs.json")));
    }

    [TestMethod]
    public async Task RunAsync_MixedConfigurations_DownloadsAndCleansAllHtmlBeforeParsing()
    {
        using var workspace = new TestWorkspace();
        var first = workspace.CreateConfiguration("First", "first.json", 1);
        var second = CreateIndexConfiguration(workspace, 1);
        var events = new List<string>();
        var console = new RecordingGeneratorConsole();
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstHtml = Path.Combine(workspace.TempRoot, first.Name, "01.html");
        var secondHtml = Path.Combine(workspace.TempRoot, second.Name, "01.html");
        var publisher = new RecordingGitPublisher
        {
            BeforePublish = _ =>
            {
                events.Add("publish");
                Assert.IsTrue(File.Exists(first.DestinationPath));
                Assert.IsTrue(File.Exists(second.DestinationPath));
            }
        };
        var runner = CreateRunner(CreateFeedClient("first"), new DelegatePageScraper(url =>
        {
            events.Add("download:" + url.AbsolutePath);
            return "<html><body><nav>Ignore navigation</nav><article>Saved reporting." +
                "<script>Ignore scripts</script></article></body></html>";
        }, async () =>
        {
            events.Add("cleanup");
            cleanupStarted.SetResult();
            await finishCleanup.Task;
        }), publisher, console, new DelegateArticleHydrator((html, url) =>
        {
            events.Add("parse:" + url.AbsolutePath);
            Assert.AreEqual("<article>Saved reporting.</article>", html);
            Assert.AreEqual("<article>Saved reporting.</article>", File.ReadAllText(firstHtml));
            Assert.AreEqual("<article>Saved reporting.</article>", File.ReadAllText(secondHtml));
            return CreateItem(url);
        }), new DelegateIndexPageParser((_, _) => [new Uri("https://source.test/second")]));

        var run = runner.RunAsync(workspace.Context, [first, second], CancellationToken.None);

        try
        {
            await cleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.DoesNotContain("pass:Process", console.Events);
        }
        finally
        {
            finishCleanup.SetResult();
        }

        var summary = await run;

        Assert.AreEqual(new RunSummary(2, 2, 0, 0), summary);
        CollectionAssert.AreEqual(new[]
        {
            "download:/first", "download:/news/", "download:/second", "cleanup",
            "parse:/first", "parse:/second", "publish"
        }, events);
        CollectionAssert.AreEqual(new[]
        {
            "pass:Download", "feed:First", "html-ready:First:1", "feed:Index", "html-ready:Index:1",
            "pass:Process", "feed:First", "feed:Index"
        }, console.Events);
        Assert.AreEqual(1, publisher.CallCount);
    }

    [TestMethod]
    [DataRow(GenerationMode.Full, DisplayName = "Full run continues after download failure")]
    [DataRow(GenerationMode.HtmlPrep, DisplayName = "HTML prep continues after download failure")]
    public async Task DownloadPass_ConfigurationFails_ContinuesOtherFeeds(GenerationMode mode)
    {
        using var workspace = new TestWorkspace();
        var failed = CreateIndexConfiguration(workspace, 1);
        var ready = workspace.CreateConfiguration("Ready", "ready.json", 1);
        const string existing = "preserve failed feed";
        File.WriteAllText(failed.DestinationPath, existing);
        var events = new List<string>();
        var publisher = new RecordingGitPublisher();
        var runner = CreateRunner(CreateFeedClient("ready"), new DelegatePageScraper(url =>
        {
            events.Add("download:" + url.AbsolutePath);
            if (url.AbsolutePath == "/news/")
                throw new HttpRequestException("Index download failed");
            return "<article>Ready reporting.</article>";
        }, () =>
        {
            events.Add("cleanup");
            return Task.CompletedTask;
        }), publisher, new RecordingGeneratorConsole(), new DelegateArticleHydrator((_, url) =>
        {
            events.Add("parse:" + url.AbsolutePath);
            return CreateItem(url);
        }));

        var summary = mode == GenerationMode.HtmlPrep
            ? await runner.PrepareHtmlAsync(workspace.Context, [failed, ready], CancellationToken.None)
            : await runner.RunAsync(workspace.Context, [failed, ready], CancellationToken.None);

        Assert.AreEqual(new RunSummary(1, 1, 0, 1), summary);
        CollectionAssert.AreEqual(mode == GenerationMode.HtmlPrep
            ? new[] { "download:/news/", "download:/ready", "cleanup" }
            : new[] { "download:/news/", "download:/ready", "cleanup", "parse:/ready" }, events);
        Assert.AreEqual(existing, File.ReadAllText(failed.DestinationPath));
        if (mode == GenerationMode.HtmlPrep)
        {
            Assert.IsFalse(File.Exists(ready.DestinationPath));
            Assert.AreEqual(0, publisher.CallCount);
            Assert.AreEqual(0, publisher.RestoreCount);
        }
        else
        {
            var feed = JsonNode.Parse(File.ReadAllText(ready.DestinationPath));
            Assert.AreEqual("https://source.test/ready", feed?["items"]?[0]?["id"]?.GetValue<string>());
            Assert.AreEqual(1, publisher.CallCount);
        }
    }

    [TestMethod]
    [DataRow(GenerationMode.Full, DisplayName = "Cancelled full run leaves saved HTML")]
    [DataRow(GenerationMode.HtmlPrep, DisplayName = "Cancelled HTML prep leaves saved HTML")]
    public async Task DownloadPass_Cancelled_LeavesHtmlForBuildWithoutParsing(GenerationMode mode)
    {
        using var workspace = new TestWorkspace();
        var first = workspace.CreateConfiguration("First", "first.json", 1);
        var second = workspace.CreateConfiguration("Second", "second.json", 1);
        using var cancellation = new CancellationTokenSource();
        var downloads = 0;
        var hydrator = new DelegateArticleHydrator((_, url) => CreateItem(url));
        var publisher = new RecordingGitPublisher();
        var console = new RecordingGeneratorConsole();
        var scraper = new DelegatePageScraper(_ =>
        {
            if (++downloads == 2)
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            }
            return "<article>Saved before cancellation.</article>";
        });
        var runner = CreateRunner(CreateFeedClient("article"), scraper, publisher, console, hydrator);

        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            mode == GenerationMode.HtmlPrep
                ? runner.PrepareHtmlAsync(workspace.Context, [first, second], cancellation.Token)
                : runner.RunAsync(workspace.Context, [first, second], cancellation.Token));

        Assert.AreEqual(1, scraper.CleanupCount);
        Assert.AreEqual(0, hydrator.CallCount);
        Assert.AreEqual(0, publisher.CallCount);
        Assert.AreEqual(mode == GenerationMode.HtmlPrep ? 0 : 1, publisher.RestoreCount);
        Assert.IsFalse(File.Exists(first.DestinationPath));
        Assert.IsFalse(File.Exists(Path.Combine(workspace.TempRoot, first.Name, "01.json")));
        CollectionAssert.AreEqual(new[] { "pass:Download" },
            console.Events.Where(value => value.StartsWith("pass:", StringComparison.Ordinal)).ToArray());
        var htmlPath = Path.Combine(workspace.TempRoot, first.Name, "01.html");
        Assert.AreEqual("<article>Saved before cancellation.</article>", File.ReadAllText(htmlPath));

        var summary = await runner.BuildFeedsAsync(workspace.Context, [first, second], CancellationToken.None);

        Assert.AreEqual(new RunSummary(1, 1, 0, 1), summary);
        Assert.AreEqual(2, downloads);
        Assert.AreEqual(1, scraper.CleanupCount);
        Assert.AreEqual(1, hydrator.CallCount);
        Assert.AreEqual(1, publisher.CallCount);
        Assert.AreEqual("<article>Saved before cancellation.</article>", File.ReadAllText(htmlPath));
        CollectionAssert.AreEqual(new[] { "pass:Download", "pass:Process" },
            console.Events.Where(value => value.StartsWith("pass:", StringComparison.Ordinal)).ToArray());
    }

    [TestMethod]
    public async Task PrepareHtmlAsync_ThenBuildFeedsAsync_RunsSeparateSteps()
    {
        using var workspace = new TestWorkspace();
        var first = workspace.CreateConfiguration("First", "first.json", 1);
        var second = CreateIndexConfiguration(workspace, 1);
        WriteExistingFeed(first, CreateItem(new Uri("https://source.test/prior-first")));
        WriteExistingFeed(second, CreateItem(new Uri("https://source.test/prior-second")));
        var priorFirst = File.ReadAllText(first.DestinationPath);
        var priorSecond = File.ReadAllText(second.DestinationPath);
        var firstDirectory = Path.Combine(workspace.TempRoot, first.Name);
        var secondDirectory = Path.Combine(workspace.TempRoot, second.Name);
        Directory.CreateDirectory(firstDirectory);
        File.WriteAllText(Path.Combine(firstDirectory, "01.json"), "stale article JSON");
        var captures = 0;
        var feedClient = new FakeFeedClient("""
            <rss><channel><item><link>https://news.test/first</link></item></channel></rss>
            """);
        var hydrator = new DelegateArticleHydrator((html, url) =>
        {
            Assert.AreEqual("<article>Saved reporting.</article>", html);
            return CreateItem(url);
        });
        var publisher = new RecordingGitPublisher();
        var console = new RecordingGeneratorConsole();
        var scraper = new DelegatePageScraper(_ =>
        {
            captures++;
            return "<html><body><nav>Navigation</nav><article>Saved reporting." +
                "<script>Unneeded script</script></article></body></html>";
        });
        var runner = CreateRunner(feedClient, scraper, publisher, console, hydrator,
            new DelegateIndexPageParser((_, _) => [new Uri("https://source.test/second")]));

        var prep = await runner.PrepareHtmlAsync(workspace.Context, [first, second], CancellationToken.None);

        Assert.AreEqual(new RunSummary(2, 2, 0, 0), prep);
        Assert.AreEqual(3, captures);
        Assert.AreEqual(1, scraper.CleanupCount);
        Assert.AreEqual(0, hydrator.CallCount);
        Assert.AreEqual(0, publisher.RestoreCount);
        Assert.AreEqual(0, publisher.CallCount);
        Assert.AreEqual(priorFirst, File.ReadAllText(first.DestinationPath));
        Assert.AreEqual(priorSecond, File.ReadAllText(second.DestinationPath));
        Assert.AreEqual("<article>Saved reporting.</article>", File.ReadAllText(Path.Combine(firstDirectory, "01.html")));
        Assert.AreEqual("<article>Saved reporting.</article>", File.ReadAllText(Path.Combine(secondDirectory, "01.html")));
        Assert.IsFalse(File.Exists(Path.Combine(firstDirectory, "01.json")));
        Assert.IsFalse(File.Exists(Path.Combine(secondDirectory, "01.json")));
        var firstUrls = JsonNode.Parse(File.ReadAllText(Path.Combine(firstDirectory, "URLs.json")));
        var secondUrls = JsonNode.Parse(File.ReadAllText(Path.Combine(secondDirectory, "URLs.json")));
        Assert.AreEqual("https://source.test/first", firstUrls?["01"]?.GetValue<string>());
        Assert.AreEqual("https://source.test/second", secondUrls?["01"]?.GetValue<string>());
        CollectionAssert.AreEqual(new[] { "pass:Download" },
            console.Events.Where(value => value.StartsWith("pass:", StringComparison.Ordinal)).ToArray());

        var built = await runner.BuildFeedsAsync(workspace.Context, [first, second], CancellationToken.None);

        Assert.AreEqual(new RunSummary(2, 2, 0, 0), built);
        Assert.AreEqual(3, captures);
        Assert.AreEqual(1, scraper.CleanupCount);
        Assert.AreEqual(1, feedClient.DownloadCount);
        Assert.AreEqual(1, feedClient.ResolveCount);
        Assert.AreEqual(2, hydrator.CallCount);
        Assert.AreEqual(1, publisher.RestoreCount);
        Assert.AreEqual(1, publisher.CallCount);
        var firstFeed = JsonNode.Parse(File.ReadAllText(first.DestinationPath));
        var secondFeed = JsonNode.Parse(File.ReadAllText(second.DestinationPath));
        Assert.AreEqual("https://source.test/first", firstFeed?["items"]?[0]?["id"]?.GetValue<string>());
        Assert.AreEqual("https://source.test/second", secondFeed?["items"]?[0]?["id"]?.GetValue<string>());
        CollectionAssert.AreEqual(new[] { "pass:Download", "pass:Process" },
            console.Events.Where(value => value.StartsWith("pass:", StringComparison.Ordinal)).ToArray());
    }

    private static GeneratorRunner CreateRunner(
        IFeedClient feedClient,
        IPageScraper scraper,
        IGitPublisher publisher,
        IGeneratorConsole console,
        IArticleHydrator? articleHydrator = null,
        IIndexPageParser? indexPageParser = null,
        TimeProvider? timeProvider = null)
    {
        return new GeneratorRunner(
            feedClient,
            scraper,
            articleHydrator ?? new DelegateArticleHydrator(
                (_, sourceUrl) => CreateItem(sourceUrl)),
            indexPageParser ?? new DelegateIndexPageParser(
                (_, _) => throw new AssertFailedException("Unexpected index parsing.")),
            publisher,
            timeProvider ?? new FixedTimeProvider(
                new DateTimeOffset(
                    2026,
                    10,
                    30,
                    11,
                    53,
                    47,
                    TimeSpan.Zero)),
            console);
    }

    private static JsonObject CreateItem(Uri sourceUrl)
    {
        return new JsonObject
        {
            ["title"] = "Hydrated article",
            ["date_published"] = "2026-10-30T11:53:47Z",
            ["id"] = sourceUrl.ToString(),
            ["url"] = sourceUrl.ToString(),
            ["external_url"] = sourceUrl.ToString(),
            ["authors"] = new JsonArray
            {
                new JsonObject
                {
                    ["name"] = "Writer"
                }
            },
            ["content_html"] = "<p>Hydrated body.</p>"
        };
    }

    private static JsonObject CreateLegacyItem(Uri sourceUrl)
    {
        var item = CreateItem(sourceUrl);
        item["authors"] = new JsonArray("Writer");
        return item;
    }

    private static void WriteExistingFeed(
        ConfigurationFile configuration,
        params JsonObject[] items)
    {
        File.WriteAllText(
            configuration.DestinationPath,
            JsonFeedFiles.CreateFeed(configuration.Settings, items)
                .ToJsonString(JsonFeedFiles.SerializerOptions));
    }

    private static IFeedClient CreateFeedClient(params string[] names)
    {
        var items = new StringWriter();
        items.Write("<rss><channel>");

        for (var index = 0; index < names.Length; index++)
            items.Write(
                $"<item><link>https://news.test/{names[index]}</link></item>");

        items.Write("</channel></rss>");
        return new FakeFeedClient(items.ToString());
    }

    private sealed class FakeFeedClient(
        string feed,
        Func<Uri, Uri>? resolve = null) : IFeedClient
    {
        public int DownloadCount { get; private set; }
        public int ResolveCount { get; private set; }

        public Task<string> DownloadAsync(
            Uri url,
            CancellationToken cancellationToken)
        {
            DownloadCount++;
            return Task.FromResult(feed);
        }

        public Task<Uri> ResolveAsync(
            Uri url,
            CancellationToken cancellationToken)
        {
            ResolveCount++;
            return Task.FromResult(resolve?.Invoke(url) ??
                new Uri("https://source.test" + url.AbsolutePath));
        }
    }

    private sealed class DelegatePageScraper(
        Func<Uri, string> scrape,
        Func<Task>? cleanup = null) : IPageScraper
    {
        public int CleanupCount { get; private set; }

        public Task<string> GetContentAsync(
            Uri url,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(scrape(url));
        }

        public Task CleanupAsync()
        {
            CleanupCount++;
            return cleanup?.Invoke() ?? Task.CompletedTask;
        }
    }

    private sealed class DelegateArticleHydrator(
        Func<string, Uri, JsonObject> hydrate) : IArticleHydrator
    {
        public int CallCount { get; private set; }

        public Task<JsonObject> HydrateAsync(
            string html,
            Uri sourceUrl,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(hydrate(html, sourceUrl));
        }
    }

    private sealed class DelegateIndexPageParser(
        Func<string, FeedConfiguration, IReadOnlyList<Uri>> parse) : IIndexPageParser
    {
        public Task<IReadOnlyList<Uri>> ParseAsync(
            string html,
            FeedConfiguration configuration,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(parse(html, configuration));
        }
    }

    private sealed class RecordingGitPublisher : IGitPublisher
    {
        public int CallCount { get; private set; }
        public int RestoreCount { get; private set; }
        public IReadOnlyList<string> Destinations { get; private set; } = [];
        public Action<IReadOnlyList<string>>? BeforePublish { get; init; }

        public Task RestorePendingAsync(
            string projectRoot,
            IReadOnlyList<string> destinationPaths,
            CancellationToken cancellationToken)
        {
            RestoreCount++;
            return Task.CompletedTask;
        }

        public Task<bool> PublishAsync(
            string projectRoot,
            IReadOnlyList<string> destinationPaths,
            DateTimeOffset timestamp,
            CancellationToken cancellationToken)
        {
            CallCount++;
            Destinations = destinationPaths.ToArray();
            BeforePublish?.Invoke(Destinations);
            return Task.FromResult(true);
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset timestamp, bool autoAdvance = true)
        : TimeProvider
    {
        private long _elapsedTicks;
        private ITimer? _pendingTimer;
        private long _timerExpiresAt;

        public List<TimeSpan> Delays { get; } = [];
        public TaskCompletionSource DelayStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow()
        {
            return timestamp;
        }

        public override long GetTimestamp() => Interlocked.Read(ref _elapsedTicks);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = TimeProvider.System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
            _pendingTimer = timer;
            _timerExpiresAt = GetTimestamp() + dueTime.Ticks;
            Delays.Add(dueTime);
            DelayStarted.TrySetResult();

            if (autoAdvance)
                Advance(dueTime);

            return timer;
        }

        public void Advance(TimeSpan elapsed)
        {
            Interlocked.Add(ref _elapsedTicks, elapsed.Ticks);

            if (_pendingTimer is not null && GetTimestamp() >= _timerExpiresAt)
            {
                var timer = _pendingTimer;
                _pendingTimer = null;
                timer.Change(TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            }
        }
    }
}
