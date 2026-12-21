using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Generator;

public sealed class GeneratorRunner(
    IFeedClient feedClient,
    IPageScraper pageScraper,
    IArticleHydrator articleHydrator,
    IIndexPageParser indexPageParser,
    IGitPublisher gitPublisher,
    TimeProvider timeProvider,
    IGeneratorConsole console)
{
    private long? _lastArticleLoadCompletedTimestamp;

    public Task<RunSummary> RunAsync(
        GeneratorContext context,
        IReadOnlyList<ConfigurationFile> configurations,
        CancellationToken cancellationToken) =>
        RunAsync(context, configurations, GenerationMode.Full, cancellationToken);

    public Task<RunSummary> PrepareHtmlAsync(
        GeneratorContext context,
        IReadOnlyList<ConfigurationFile> configurations,
        CancellationToken cancellationToken) =>
        RunAsync(context, configurations, GenerationMode.HtmlPrep, cancellationToken);

    public Task<RunSummary> BuildFeedsAsync(
        GeneratorContext context,
        IReadOnlyList<ConfigurationFile> configurations,
        CancellationToken cancellationToken) =>
        RunAsync(context, configurations, GenerationMode.FeedBuild, cancellationToken);

    private async Task<RunSummary> RunAsync(
        GeneratorContext context,
        IReadOnlyList<ConfigurationFile> configurations,
        GenerationMode mode,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var destinations = new List<string>(configurations.Count);

        for (var index = 0; index < configurations.Count; index++)
            destinations.Add(configurations[index].DestinationPath);

        if (mode != GenerationMode.HtmlPrep && destinations.Count > 0)
            await gitPublisher.RestorePendingAsync(
                context.ProjectRoot,
                destinations,
                cancellationToken);

        var feedCount = 0;
        var itemCount = 0;
        var skippedArticles = 0;
        var configurationFailures = 0;
        var downloads = new DownloadedConfiguration?[configurations.Count];

        if (mode != GenerationMode.FeedBuild)
        {
            try
            {
                console.BeginPass(GenerationPass.Download);

                for (var index = 0; index < configurations.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var configuration = configurations[index];
                    console.BeginFeed(configuration.Name, index + 1, configurations.Count);

                    try
                    {
                        var download = await DownloadConfigurationAsync(
                            context,
                            configuration,
                            cancellationToken);
                        downloads[index] = download;
                        skippedArticles += download.Skipped;
                        console.FeedDownloadCompleted(configuration.Name, download.Articles.Count);

                        if (mode == GenerationMode.HtmlPrep)
                        {
                            feedCount++;
                            itemCount += download.Articles.Count;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        configurationFailures++;
                        console.FeedFailed(configuration.Name, exception.Message);
                    }
                }
            }
            finally
            {
                await pageScraper.CleanupAsync();
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (mode == GenerationMode.HtmlPrep)
            return new RunSummary(feedCount, itemCount, skippedArticles, configurationFailures);

        console.BeginPass(GenerationPass.Process);

        for (var index = 0; index < configurations.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var download = downloads[index];

            if (mode == GenerationMode.Full && download is null)
                continue;

            var configuration = configurations[index];
            console.BeginFeed(
                configuration.Name,
                index + 1,
                configurations.Count);

            try
            {
                ConfigurationResult result;

                if (mode == GenerationMode.FeedBuild)
                    result = await BuildSavedConfigurationAsync(
                        context,
                        configuration,
                        cancellationToken);
                else if (download is not null)
                    result = await CompleteConfigurationAsync(
                        configuration,
                        download.WorkingDirectory,
                        download.Articles,
                        false,
                        cancellationToken);
                else
                    throw new InvalidOperationException("Downloaded workspace is missing.");

                skippedArticles += result.Skipped;

                if (result.Success == false)
                {
                    configurationFailures++;
                    continue;
                }

                feedCount++;
                itemCount += result.Items;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                configurationFailures++;
                console.FeedFailed(
                    configuration.Name,
                    exception.Message);
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        await console.RunPhaseAsync(
            GenerationPhase.Publish,
            "",
            1,
            async progress =>
            {
                if (destinations.Count == 0)
                {
                    progress.Report(1, "nothing to publish");
                    return false;
                }

                var published = await gitPublisher.PublishAsync(
                    context.ProjectRoot,
                    destinations,
                    timeProvider.GetUtcNow(),
                    cancellationToken);
                progress.Report(
                    1,
                    published
                        ? $"published {destinations.Count} feeds"
                        : "feeds unchanged");
                return published;
            });

        return new RunSummary(
            feedCount,
            itemCount,
            skippedArticles,
            configurationFailures);
    }

    private async Task<DownloadedConfiguration> DownloadConfigurationAsync(
        GeneratorContext context,
        ConfigurationFile configuration,
        CancellationToken cancellationToken)
    {
        var workingDirectory = await console.RunPhaseAsync(
            GenerationPhase.Prepare,
            configuration.Name,
            1,
            progress =>
            {
                var directory = PrepareWorkingDirectory(
                    context.TempRoot,
                    configuration.Name);
                progress.Report(1, "workspace ready");
                return Task.FromResult(directory);
            });

        var settings = configuration.Settings;
        var latestCount = settings.LatestCount;
        var sourceContent = await console.RunPhaseAsync(
            GenerationPhase.Download,
            configuration.Name,
            1,
            async progress =>
            {
                var content = settings.UseIndexPage
                    ? await pageScraper.GetContentAsync(
                        new Uri(settings.BasePageUrl),
                        cancellationToken)
                    : await feedClient.DownloadAsync(
                        new Uri(settings.GoogleNewsUrl),
                        cancellationToken);
                var feedPath = Path.Combine(
                    workingDirectory,
                    settings.UseIndexPage ? "Index.html" : "GoogleNews.xml");
                await File.WriteAllTextAsync(
                    feedPath,
                    content,
                    cancellationToken);
                progress.Report(1, settings.UseIndexPage ? "index captured" : "feed downloaded");
                return content;
            });
        var candidates = await console.RunPhaseAsync(
            GenerationPhase.Resolve,
            configuration.Name,
            1,
            async progress =>
            {
                var articles = settings.UseIndexPage
                    ? (await indexPageParser.ParseAsync(
                        sourceContent,
                        settings,
                        cancellationToken)).Select(url => new FeedArticle(url)).ToArray()
                    : GoogleNewsParser.ParseLatestArticles(sourceContent, int.MaxValue);
                progress.Report(1, $"{articles.Count} candidates");
                return articles;
            });
        var captureFailureDirectory = GetFailureDirectory(workingDirectory, configuration.Name);
        return await console.RunPhaseAsync(
            GenerationPhase.Render,
            configuration.Name,
            latestCount,
            async progress =>
            {
                var articles = new List<NumberedArticle>(Math.Min(candidates.Count, latestCount));
                var visitedUrls = new HashSet<string>(StringComparer.Ordinal);
                var acceptedUrls = new HashSet<string>(StringComparer.Ordinal);
                var homeKey = ArticleUrls.MatchKey(settings.FeedHomePageUrl);
                var indexKey = settings.UseIndexPage ? ArticleUrls.MatchKey(settings.BasePageUrl) : null;
                var skipped = 0;
                var urls = new JsonObject();
                var manifestPath = Path.Combine(workingDirectory, "URLs.json");
                await JsonFeedFiles.WriteAtomicAsync(manifestPath, urls, cancellationToken);

                for (var index = 0; index < candidates.Count && articles.Count < latestCount; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var candidate = candidates[index];
                    var attempt = NumberedFiles.Format(index + 1, latestCount);
                    Uri url;

                    try
                    {
                        url = settings.UseIndexPage
                            ? candidate.Url
                            : await feedClient.ResolveAsync(candidate.Url, cancellationToken);

                        if (url.IsAbsoluteUri == false || url.Scheme is not ("http" or "https") || url.UserInfo.Length > 0)
                            throw new InvalidOperationException("Invalid article URL.");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        skipped++;
                        progress.Warn($"Article {attempt} URL skipped: {exception.Message}");
                        continue;
                    }

                    var sourceKey = ArticleUrls.WithoutTracking(url).AbsoluteUri;

                    if (settings.ExcludesUrl(url) || visitedUrls.Add(sourceKey) == false || acceptedUrls.Contains(sourceKey))
                        continue;

                    string? rawHtml = null;
                    string html;
                    string articleKey;

                    try
                    {
                        rawHtml = await LoadArticleAsync(url, cancellationToken);
                        var prepared = HtmlPromptContent.PrepareArticle(rawHtml, url);
                        html = prepared.Html;
                        articleKey = ArticleUrls.WithoutTracking(prepared.ArticleUrl).AbsoluteUri;

                        if (articleKey == homeKey || articleKey == indexKey || settings.ExcludesUrl(prepared.ArticleUrl))
                            throw new InvalidOperationException("Canonical URL is outside the eligible article links.");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        skipped++;
                        var prefix = Path.Combine(captureFailureDirectory, attempt);
                        var failureContext = new ArticleHydrationContext(prefix, 1);
                        await FailedModelResponses.RecordOutcomeAsync(failureContext, url, "skipped",
                            cancellationToken, error: exception.Message, mode: "capture");

                        if (rawHtml is not null)
                            await File.WriteAllTextAsync(prefix + ".raw.html", rawHtml, cancellationToken);

                        progress.Warn($"Article {attempt} render skipped: {exception.Message}");
                        continue;
                    }

                    if (acceptedUrls.Add(articleKey) == false)
                    {
                        skipped++;
                        progress.Warn($"Article {attempt} skipped: duplicate canonical URL.");
                        continue;
                    }

                    var number = NumberedFiles.Format(articles.Count + 1, latestCount);
                    await File.WriteAllTextAsync(Path.Combine(workingDirectory, number + ".raw.html"),
                        rawHtml, cancellationToken);
                    await File.WriteAllTextAsync(Path.Combine(workingDirectory, number + ".html"),
                        ArticleMetadata.IncludeFeed(html, candidate), cancellationToken);
                    // Keep the fetched URL as the base for relative links when Step 2 reopens this capture.
                    urls[number] = url.AbsoluteUri;
                    await JsonFeedFiles.WriteAtomicAsync(manifestPath, urls, cancellationToken);
                    articles.Add(new NumberedArticle(number, url, candidate));
                    progress.Report(articles.Count);
                }

                if (articles.Count < latestCount)
                    progress.Warn($"Source exhausted after saving {articles.Count}/{latestCount} articles.");

                return new DownloadedConfiguration(workingDirectory, articles, skipped);
            });
    }

    private async Task<string> LoadArticleAsync(Uri url, CancellationToken cancellationToken)
    {
        if (_lastArticleLoadCompletedTimestamp is long timestamp)
        {
            var delay = TimeSpan.FromSeconds(5) - timeProvider.GetElapsedTime(timestamp);

            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, timeProvider, cancellationToken);
        }

        try
        {
            return await pageScraper.GetContentAsync(url, cancellationToken);
        }
        finally
        {
            _lastArticleLoadCompletedTimestamp = timeProvider.GetTimestamp();
        }
    }

    private async Task<ConfigurationResult> BuildSavedConfigurationAsync(
        GeneratorContext context,
        ConfigurationFile configuration,
        CancellationToken cancellationToken)
    {
        var workingDirectory = GetWorkingDirectory(
            context.TempRoot,
            configuration.Name);
        var articles = await console.RunPhaseAsync(
            GenerationPhase.Prepare,
            configuration.Name,
            1,
            async progress =>
            {
                var urls = JsonNode.Parse(await File.ReadAllTextAsync(
                    Path.Combine(workingDirectory, "URLs.json"),
                    cancellationToken)) as JsonObject
                    ?? throw new JsonException("Saved URLs must be a JSON object.");
                var savedArticles = new List<NumberedArticle>(urls.Count);

                foreach (var entry in urls)
                {
                    if (int.TryParse(
                        entry.Key,
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out var number) == false || number <= 0 ||
                        entry.Value is not JsonValue value ||
                        value.TryGetValue<string>(out var address) == false ||
                        Uri.TryCreate(address, UriKind.Absolute, out var url) == false ||
                        url.Scheme is not ("http" or "https"))
                        throw new JsonException("Saved URLs contain an invalid article.");

                    if (configuration.Settings.ExcludesUrl(url) == false)
                        savedArticles.Add(new NumberedArticle(entry.Key, url));
                }

                savedArticles.Sort(static (left, right) =>
                    StringComparer.Ordinal.Compare(left.Number, right.Number));
                progress.Report(1, "saved workspace ready");
                return savedArticles;
            });

        return await CompleteConfigurationAsync(
            configuration,
            workingDirectory,
            articles,
            true,
            cancellationToken);
    }

    private async Task<ConfigurationResult> CompleteConfigurationAsync(
        ConfigurationFile configuration,
        string workingDirectory,
        IReadOnlyList<NumberedArticle> articles,
        bool reuseSavedItems,
        CancellationToken cancellationToken)
    {
        var failureDirectory = GetFailureDirectory(workingDirectory, configuration.Name);
        var hydrated = await console.RunPhaseAsync(
            GenerationPhase.Hydrate,
            configuration.Name,
            articles.Count,
            async progress =>
            {
                var items = new List<HydratedArticle>(articles.Count);
                var skipped = 0;

                for (var index = 0; index < articles.Count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var article = articles[index];
                    var itemPath = Path.Combine(
                        workingDirectory,
                        article.Number + ".json");
                    var rawHtmlPath = Path.Combine(workingDirectory, article.Number + ".raw.html");

                    string? html = null;
                    var hydrationContext = new ArticleHydrationContext(Path.Combine(failureDirectory, article.Number), 1,
                        rawHtmlPath);

                    try
                    {
                        var htmlPath = Path.Combine(workingDirectory, article.Number + ".html");
                        html = File.Exists(htmlPath) ? await File.ReadAllTextAsync(htmlPath, cancellationToken) : null;
                        var item = reuseSavedItems
                            ? await LoadSavedItemAsync(itemPath, article.Url, html, progress, cancellationToken)
                            : null;

                        var reused = item is not null;

                        if (item is null)
                        {
                            html ??= await File.ReadAllTextAsync(htmlPath, cancellationToken);
                            item = await HydrateWithRetryAsync(
                                article,
                                html,
                                failureDirectory,
                                workingDirectory,
                                progress,
                                index,
                                cancellationToken);
                            ArticleHtmlLayout.Apply(item);
                            await JsonFeedFiles.WriteAsync(itemPath, item, cancellationToken);
                            var extractionPath = hydrationContext.FailurePathPrefix + ".outcome.json";
                            var extraction = File.Exists(extractionPath)
                                ? JsonNode.Parse(await File.ReadAllTextAsync(extractionPath, cancellationToken)) as JsonObject : null;
                            await WriteCacheStampAsync(itemPath, html, cancellationToken, ReadBlockIds(extraction?["block_ids"]));
                        }

                        if (reuseSavedItems && File.Exists(rawHtmlPath) &&
                            ArticleUrls.CanonicalLink(html, article.Url) is null)
                            try
                            {
                                var rawHtml = await File.ReadAllTextAsync(rawHtmlPath, cancellationToken);

                                if (ArticleUrls.CanonicalLink(rawHtml, article.Url) is { } canonical)
                                    ArticleItemParser.SetArticleUrl(item, canonical);
                            }
                            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                            {
                                progress.Warn($"Article {article.Number} original HTML unavailable: {exception.Message}");
                            }

                        if (item["url"] is JsonValue address && address.TryGetValue<string>(out var value) &&
                            Uri.TryCreate(value, UriKind.Absolute, out var articleUrl) && configuration.Settings.ExcludesUrl(articleUrl))
                        {
                            progress.Report(index + 1);
                            continue;
                        }

                        var outcomePath = hydrationContext.FailurePathPrefix + ".outcome.json";
                        var recovered = File.Exists(outcomePath) &&
                            (JsonNode.Parse(await File.ReadAllTextAsync(outcomePath, cancellationToken)) as JsonObject)
                                ?["status"]?.GetValue<string>() == "recovered";
                        await FailedModelResponses.RecordOutcomeAsync(hydrationContext, article.Url,
                            reused ? "reused" : recovered ? "recovered" : "saved", cancellationToken, html);
                        items.Add(new HydratedArticle(item, article.Url));
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception exception)
                    {
                        skipped++;
                        await FailedModelResponses.SaveSourceAsync(hydrationContext, html, cancellationToken);
                        await FailedModelResponses.RecordOutcomeAsync(hydrationContext, article.Url, "skipped",
                            cancellationToken, html, exception.Message);
                        progress.Warn(
                            $"Article {article.Number} generation skipped: " +
                            exception.Message);
                    }

                    progress.Report(index + 1);
                }

                return new HydrationPhaseResult(items, skipped);
            });
        var feedResult = await console.RunPhaseAsync(
            GenerationPhase.Write,
            configuration.Name,
            1,
            async progress =>
            {
                if (hydrated.Items.Count == 0)
                {
                    progress.Warn(
                        "No articles succeeded; existing feed preserved.");
                    progress.Report(1, "existing feed preserved");
                    return new FeedBuildResult(
                        null,
                        "existing feed preserved");
                }

                var result = JsonFeedFiles.BuildFeed(
                    configuration.Settings,
                    hydrated.Items,
                    configuration.DestinationPath);

                if (result.Feed is not JsonObject feed)
                {
                    progress.Warn(result.Message);
                    progress.Report(1, "existing feed preserved");
                    return result;
                }

                await JsonFeedFiles.WriteFeedAtomicAsync(
                    configuration.DestinationPath,
                    feed,
                    cancellationToken);
                progress.Report(1, result.Message);
                return result;
            });

        return new ConfigurationResult(
            feedResult.Success,
            feedResult.ItemCount,
            hydrated.Skipped);
    }

    private const int CacheVersion = 3;

    private string GetFailureDirectory(string workingDirectory, string configurationName) => Path.Combine(
        Path.GetDirectoryName(workingDirectory) ?? throw new InvalidOperationException("Workspace has no parent."),
        "failures", configurationName, $"{timeProvider.GetUtcNow():yyyyMMddTHHmmssfffZ}-{Guid.NewGuid():N}");

    private static Task WriteCacheStampAsync(string path, string html, CancellationToken cancellationToken,
        IReadOnlyList<int>? blockIds = null) =>
        JsonFeedFiles.WriteAsync(Path.ChangeExtension(path, ".cache.json"), new JsonObject
        {
            ["source_hash"] = FailedModelResponses.Hash(html),
            ["version"] = CacheVersion,
            ["block_ids"] = blockIds is null ? null : JsonSerializer.SerializeToNode(blockIds)
        }, cancellationToken);

    private static IReadOnlyList<int>? ReadBlockIds(JsonNode? value)
    {
        if (value is null)
            return null;

        if (value is not JsonArray array)
            throw new JsonException("Saved block IDs must be an array.");

        var ids = new int[array.Count];

        for (var index = 0; index < array.Count; index++)
            if (array[index] is not JsonValue id || id.TryGetValue<int>(out ids[index]) == false)
                throw new JsonException("Saved block IDs must be integers.");

        return ids;
    }

    private static async Task<JsonObject?> LoadSavedItemAsync(
        string path,
        Uri sourceUrl,
        string? html,
        IPhaseProgress progress,
        CancellationToken cancellationToken)
    {
        if (File.Exists(path) == false)
            return null;

        try
        {
            var item = JsonNode.Parse(await File.ReadAllTextAsync(
                path,
                cancellationToken)) as JsonObject
                ?? throw new JsonException("Saved article must be a JSON object.");
            JsonFeedValidator.ValidateItem(item);

            if (html is not null)
            {
                var source = ArticleSourceContent.Create(html, sourceUrl);
                var stampPath = Path.ChangeExtension(path, ".cache.json");
                IReadOnlyList<int>? blockIds = null;

                if (File.Exists(stampPath))
                {
                    var stamp = JsonNode.Parse(await File.ReadAllTextAsync(stampPath, cancellationToken)) as JsonObject;

                    if (stamp?["source_hash"] is not JsonValue hash || hash.TryGetValue<string>(out var savedHash) == false ||
                        savedHash != source.SourceHash || stamp["version"] is not JsonValue version ||
                        version.TryGetValue<int>(out var savedVersion) == false || savedVersion != CacheVersion)
                        throw new JsonException("Saved article source or extraction version changed.");

                    blockIds = ReadBlockIds(stamp["block_ids"]);
                }

                source.ValidateCached(item, blockIds);
                await WriteCacheStampAsync(path, html, cancellationToken, source.SelectedBlockIds);
                ArticleItemParser.SetArticleUrl(item, source.ArticleUrl);
            }
            else
            {
                if (item["id"]?.GetValue<string>() == sourceUrl.AbsoluteUri &&
                    item["url"]?.GetValue<string>() == sourceUrl.AbsoluteUri)
                    ArticleItemParser.SetArticleUrl(item, ArticleUrls.WithoutTracking(sourceUrl));

                progress.Warn($"Saved article {Path.GetFileName(path)} has no source HTML; content checks unavailable.");
            }

            return item;
        }
        catch (Exception exception)
            when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            progress.Warn(
                $"Saved article {Path.GetFileName(path)} rejected; " +
                "retrying saved HTML: " + exception.Message);
            return null;
        }
    }

    private async Task<JsonObject> HydrateWithRetryAsync(
        NumberedArticle article,
        string html,
        string failureDirectory,
        string workingDirectory,
        IPhaseProgress progress,
        int completed,
        CancellationToken cancellationToken)
    {
        Exception? lastError = null;

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            progress.Report(
                completed,
                $"attempt {attempt}/2");

            try
            {
                return await articleHydrator.HydrateAsync(
                    html,
                    article.Url,
                    new ArticleHydrationContext(Path.Combine(failureDirectory, article.Number), attempt,
                        Path.Combine(workingDirectory, article.Number + ".raw.html")),
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (ArticleHydrationException)
            {
                throw;
            }
            catch (Exception exception)
            {
                lastError = exception;
            }
        }

        throw lastError
            ?? new InvalidOperationException("Article generation failed.");
    }

    private static string PrepareWorkingDirectory(
        string tempRoot,
        string configurationName)
    {
        var workingDirectory = GetWorkingDirectory(tempRoot, configurationName);

        if (Directory.Exists(workingDirectory))
            Directory.Delete(workingDirectory, true);

        Directory.CreateDirectory(workingDirectory);
        return workingDirectory;
    }

    private static string GetWorkingDirectory(
        string tempRoot,
        string configurationName)
    {
        var root = Path.GetFullPath(tempRoot);
        var workingDirectory = Path.GetFullPath(
            Path.Combine(root, configurationName));
        var prefix = Path.TrimEndingDirectorySeparator(root) +
            Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (workingDirectory.StartsWith(prefix, comparison) == false)
            throw new InvalidOperationException(
                "Working directory escaped the temporary root.");

        return workingDirectory;
    }

    private sealed record DownloadedConfiguration(
        string WorkingDirectory,
        IReadOnlyList<NumberedArticle> Articles,
        int Skipped);

    private sealed record HydrationPhaseResult(
        IReadOnlyList<HydratedArticle> Items,
        int Skipped);

    private sealed record ConfigurationResult(
        bool Success,
        int Items,
        int Skipped);
}
