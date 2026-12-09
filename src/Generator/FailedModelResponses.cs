using System.Text.Json;

namespace Generator;

internal static class FailedModelResponses
{
    internal static async Task SaveAsync(
        ArticleHydrationContext? context,
        Uri sourceUrl,
        string mode,
        string response,
        JsonException error,
        CancellationToken cancellationToken)
    {
        if (context is null)
            return;

        var prefix = $"{context.FailurePathPrefix}-attempt{context.Attempt}-{mode}";
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(prefix))!);
        await File.WriteAllTextAsync(prefix + ".response.txt", response, cancellationToken);
        await File.WriteAllTextAsync(prefix + ".error.json", JsonSerializer.Serialize(new
        {
            source_url = sourceUrl.AbsoluteUri,
            attempt = context.Attempt,
            mode,
            error = error.Message
        }, JsonFeedFiles.SerializerOptions), cancellationToken);
    }
}
