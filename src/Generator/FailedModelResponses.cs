using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Generator;

internal static class FailedModelResponses
{
    internal static async Task SaveAsync(ArticleHydrationContext? context, Uri sourceUrl, string mode,
        string response, Exception error, CancellationToken cancellationToken, string? html = null,
        GeneratorSettings? settings = null, string? finishReason = null)
    {
        if (context is null)
            return;

        var prefix = $"{context.FailurePathPrefix}-attempt{context.Attempt}-{mode}";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(prefix))!);
        await File.WriteAllTextAsync(prefix + ".response.txt", response, cancellationToken);
        await JsonFeedFiles.WriteAsync(prefix + ".error.json", new JsonObject
        {
            ["source_url"] = sourceUrl.AbsoluteUri,
            ["attempt"] = context.Attempt,
            ["mode"] = mode,
            ["error"] = error.Message,
            ["finish_reason"] = finishReason,
            ["source_hash"] = Hash(html),
            ["source_file"] = html is null ? null : Path.GetFileName(context.FailurePathPrefix + ".source.html"),
            ["raw_source_file"] = context.RawHtmlPath is { } raw && File.Exists(raw)
                ? Path.GetFileName(context.FailurePathPrefix + ".raw.html") : null,
            ["settings"] = SerializeSettings(settings)
        }, cancellationToken);
        await SaveSourceAsync(context, html, cancellationToken);
    }

    internal static async Task SaveSourceAsync(ArticleHydrationContext context, string? html, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(context.FailurePathPrefix))!);

        if (html is not null)
            await File.WriteAllTextAsync(context.FailurePathPrefix + ".source.html", html, cancellationToken);

        if (context.RawHtmlPath is { } rawPath && File.Exists(rawPath))
            await File.WriteAllTextAsync(context.FailurePathPrefix + ".raw.html",
                await File.ReadAllTextAsync(rawPath, cancellationToken), cancellationToken);
    }

    internal static async Task RecordOutcomeAsync(ArticleHydrationContext context, Uri sourceUrl, string status,
        CancellationToken cancellationToken, string? html = null, string? error = null,
        GeneratorSettings? settings = null, string? mode = null, string? finishReason = null,
        IReadOnlyList<int>? blockIds = null)
    {
        var path = context.FailurePathPrefix + ".outcome.json";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var outcome = File.Exists(path)
            ? JsonNode.Parse(await File.ReadAllTextAsync(path, cancellationToken)) as JsonObject ?? new JsonObject()
            : new JsonObject();
        outcome["source_url"] = sourceUrl.AbsoluteUri;
        outcome["status"] = status;
        outcome["source_hash"] = Hash(html);
        outcome["error"] = error;

        if (settings is not null)
            outcome["settings"] = SerializeSettings(settings);

        if (mode is not null)
            outcome["mode"] = mode;

        if (finishReason is not null)
            outcome["finish_reason"] = finishReason;

        if (blockIds is not null)
            outcome["block_ids"] = JsonSerializer.SerializeToNode(blockIds);

        await JsonFeedFiles.WriteAsync(path, outcome, cancellationToken);
    }

    private static JsonNode? SerializeSettings(GeneratorSettings? settings) => settings is null ? null :
        JsonSerializer.SerializeToNode(new
        {
            settings.Model, settings.UseReasoning, settings.ReasoningEffort,
            settings.UseArticleSchema, settings.UseCavemanPrompt, settings.MaxOutputTokens, settings.TimeoutMinutes
        });

    internal static string? Hash(string? html) => html is null ? null :
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(html))).ToLowerInvariant();
}
