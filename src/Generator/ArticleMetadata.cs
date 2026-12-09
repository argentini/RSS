using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using HtmlAgilityPack;

namespace Generator;

internal static class ArticleMetadata
{
    internal static string IncludeFeed(string html, FeedArticle? source)
    {
        if (source is null)
            return html;

        if (string.IsNullOrWhiteSpace(source.Title) == false)
            html += $"<meta name=\"generator:feed-title\" content=\"{WebUtility.HtmlEncode(source.Title)}\">";

        if (source.Published is { } published)
            html += $"<meta name=\"generator:feed-published\" content=\"{published:O}\">";

        return html;
    }

    internal static void ApplyFallbacks(JsonObject item, string? html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html ?? "");
        var root = document.DocumentNode;
        var article = root.SelectSingleNode(".//article[.//h1]")
            ?? root.SelectSingleNode(".//main") ?? root;

        if (GetString(item["title"]) is null)
        {
            var title = Text(article.SelectSingleNode(".//h1"))
                ?? Meta(root, "og:title")
                ?? Text(root.SelectSingleNode(".//title"))
                ?? Meta(root, "generator:feed-title");

            if (title is not null)
                item["title"] = title;
        }

        if (JsonFeedValidator.TryParseDate(GetString(item["date_published"]), out _) == false &&
            ReadPublished(root, article) is { } published)
            item["date_published"] = published.ToString("O", CultureInfo.InvariantCulture);

        if (item["tags"] is JsonArray tags)
        {
            for (var index = tags.Count - 1; index >= 0; index--)
                if (tags[index] is not JsonValue value || value.TryGetValue<string>(out _) == false)
                    tags.RemoveAt(index);
        }
        else
            item.Remove("tags");
    }

    private static DateTimeOffset? ReadPublished(HtmlNode root, HtmlNode article)
    {
        foreach (var name in new[] { "article:published_time", "datePublished", "pubdate" })
            if (JsonFeedValidator.TryParseDate(Meta(root, name), out var metadataDate))
                return metadataDate;

        var times = article.SelectNodes(".//time");

        if (times is not null)
        {
            for (var index = 0; index < times.Count; index++)
                if (IsModified(times[index]) == false &&
                    JsonFeedValidator.TryParseDate(times[index].GetAttributeValue("datetime", ""), out var date))
                    return date;

            for (var index = 0; index < times.Count; index++)
                if (IsModified(times[index]) == false && TryReadVisibleDate(Text(times[index]), out var date))
                    return date;
        }

        return JsonFeedValidator.TryParseDate(Meta(root, "generator:feed-published"), out var feedDate)
            ? feedDate
            : null;
    }

    private static bool IsModified(HtmlNode time) =>
        time.GetAttributeValue("itemprop", "").Contains("dateModified", StringComparison.OrdinalIgnoreCase);

    private static bool TryReadVisibleDate(string? text, out DateTimeOffset date)
    {
        date = default;

        if (text is null)
            return false;

        var separator = text.LastIndexOf(' ');

        if (separator < 0)
            return false;

        var zone = text[(separator + 1)..].ToUpperInvariant();
        var offset = zone switch
        {
            "EST" => "-05:00",
            "EDT" => "-04:00",
            "UTC" or "GMT" => "+00:00",
            _ => zone
        };

        return DateTimeOffset.TryParseExact(
            text[..separator] + " " + offset,
            ["ddd MMM dd yyyy, hh:mm tt zzz", "ddd MMM d yyyy, h:mm tt zzz", "yyyy-MM-dd HH:mm:ss zzz"],
            CultureInfo.InvariantCulture,
            DateTimeStyles.AllowWhiteSpaces,
            out date);
    }

    private static string? Meta(HtmlNode root, string name)
    {
        var nodes = root.SelectNodes(".//meta");

        if (nodes is not null)
            for (var index = 0; index < nodes.Count; index++)
                if (nodes[index].GetAttributeValue("property", "").Equals(name, StringComparison.OrdinalIgnoreCase) ||
                    nodes[index].GetAttributeValue("name", "").Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    var value = HtmlEntity.DeEntitize(nodes[index].GetAttributeValue("content", "")).Trim();

                    if (value.Length > 0)
                        return value;
                }

        return null;
    }

    private static string? Text(HtmlNode? node)
    {
        var value = node is null ? "" : string.Join(" ",
            HtmlEntity.DeEntitize(node.InnerText).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return value.Length > 0 ? value : null;
    }

    private static string? GetString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) &&
        string.IsNullOrWhiteSpace(text) == false ? text : null;
}
