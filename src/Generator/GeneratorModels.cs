using System.Text.Json.Nodes;

namespace Generator;

public enum GenerationMode
{
    Full,
    HtmlPrep,
    FeedBuild
}

public sealed record GeneratorContext(
    string GeneratorRoot,
    string ProjectRoot,
    string ConfigurationRoot,
    string TempRoot);

public sealed record ConfigurationFile(
    string Name,
    string Path,
    FeedConfiguration Settings,
    string DestinationPath);

public sealed class FeedConfiguration
{
    public string GoogleNewsUrl { get; init; } = "";
    public string BasePageUrl { get; init; } = "";
    public bool UseIndexPage { get; init; }
    public int LatestCount { get; init; }
    public string[]? ExcludedHosts { get; init; }
    public string[]? ExcludedPathPrefixes { get; init; }
    public string DestinationRssFilePath { get; init; } = "";
    public string FeedName { get; init; } = "";
    public string FeedHomePageUrl { get; init; } = "";
    public string FeedUrl { get; init; } = "";
    public string FeedIconUrl { get; init; } = "";
    public string FeedFaviconUrl { get; init; } = "";

    internal bool ExcludesUrl(Uri url) =>
        ExcludesHost(url) || ExcludedPathPrefixes is { Length: > 0 } prefixes &&
        Array.Exists(prefixes, prefix => string.IsNullOrWhiteSpace(prefix) == false &&
            (url.AbsolutePath.Equals(prefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase) ||
             url.AbsolutePath.StartsWith(prefix.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase)));

    internal bool ExcludesHost(Uri url)
    {
        if (ExcludedHosts is not { Length: > 0 } hosts)
            return false;

        var urlHost = url.IdnHost.TrimEnd('.');
        return Array.Exists(hosts, host => string.Equals(
            host?.TrimEnd('.'),
            urlHost,
            StringComparison.OrdinalIgnoreCase));
    }
}

public sealed record ConfigurationLoadResult(
    IReadOnlyList<ConfigurationFile> Configurations,
    int Failures);

public sealed record NumberedArticle(
    string Number,
    Uri Url,
    FeedArticle? Source = null);

public sealed record FeedArticle(Uri Url, string? Title = null, DateTimeOffset? Published = null);

public sealed record ArticleHydrationContext(string FailurePathPrefix, int Attempt, string? RawHtmlPath = null);

public sealed record RunSummary(
    int FeedCount,
    int ItemCount,
    int SkippedArticles,
    int ConfigurationFailures);

public interface IFeedClient
{
    Task<string> DownloadAsync(
        Uri url,
        CancellationToken cancellationToken);

    Task<Uri> ResolveAsync(
        Uri url,
        CancellationToken cancellationToken);
}

public interface IPageScraper
{
    Task<string> GetContentAsync(
        Uri url,
        CancellationToken cancellationToken);

    Task CleanupAsync() => Task.CompletedTask;
}

public interface IArticleHydrator
{
    Task<JsonObject> HydrateAsync(
        string html,
        Uri sourceUrl,
        CancellationToken cancellationToken);

    Task<JsonObject> HydrateAsync(
        string html,
        Uri sourceUrl,
        ArticleHydrationContext context,
        CancellationToken cancellationToken) =>
        HydrateAsync(html, sourceUrl, cancellationToken);
}

public interface IIndexPageParser
{
    Task<IReadOnlyList<Uri>> ParseAsync(
        string html,
        FeedConfiguration configuration,
        CancellationToken cancellationToken);
}

public interface IGitPublisher
{
    Task RestorePendingAsync(
        string projectRoot,
        IReadOnlyList<string> destinationPaths,
        CancellationToken cancellationToken);

    Task<bool> PublishAsync(
        string projectRoot,
        IReadOnlyList<string> destinationPaths,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken);
}
