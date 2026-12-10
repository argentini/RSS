using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace Generator;

internal static class ArticleMetadata
{
    internal static JsonObject ReadSource(string html, Uri sourceUrl)
    {
        var item = new JsonObject();
        ApplyFallbacks(item, html);
        var document = new HtmlDocument();
        document.LoadHtml(html);
        var root = document.DocumentNode;
        var article = root.SelectSingleNode(".//article[.//h1]") ?? root.SelectSingleNode(".//main") ?? root;

        if (root.SelectSingleNode(".//article[.//h1] | .//main[.//h1]") is null)
        {
            var headline = Text(root.SelectSingleNode(".//*[@itemprop='headline']"))
                ?? Meta(root, "og:title") ?? Meta(root, "generator:feed-title");

            if (headline is null)
                item.Remove("title");
            else
                item["title"] = headline;

            if (Meta(root, "article:published_time") is null && Meta(root, "datePublished") is null &&
                Meta(root, "pubdate") is null && Meta(root, "generator:feed-published") is null &&
                root.SelectSingleNode(".//*[@itemprop='datePublished']") is null)
                item.Remove("date_published");
        }

        var modified = Meta(root, "article:modified_time") ?? Meta(root, "og:article:modified_time")
            ?? article.SelectSingleNode(".//time[@itemprop='dateModified']")?.GetAttributeValue("datetime", "");

        if (JsonFeedValidator.TryParseDate(modified, out var date))
            item["date_modified"] = date.ToString("O", CultureInfo.InvariantCulture);

        var authors = ReadAuthors(article, sourceUrl, Meta(root, "og:site_name"));

        if (authors.Count == 0 && Meta(root, "generator:article-authors") is { } structured &&
            ReadStructuredAuthors(structured) is JsonArray sourceAuthors)
            for (var index = 0; index < sourceAuthors.Count; index++)
            {
                var author = sourceAuthors[index];
                var name = author is JsonObject person
                    ? ArticleStructuredMetadata.Text(person["name"]) : ArticleStructuredMetadata.Text(author);

                if (string.IsNullOrWhiteSpace(name))
                    continue;

                var entry = new JsonObject { ["name"] = name };

                if (author is JsonObject details)
                {
                    if (ArticleStructuredMetadata.Text(details["url"]) is { } address &&
                        HtmlPromptContent.TryResolveUrl(sourceUrl, address, out var authorUrl))
                        entry["url"] = authorUrl;

                    if (ArticleStructuredMetadata.Image(details["image"]) is { } picture &&
                        HtmlPromptContent.TryResolveUrl(sourceUrl, picture, out var avatar))
                        entry["avatar"] = avatar;
                }

                authors.Add(entry);
            }

        if (authors.Count == 0 && Meta(root, "author") is { } namedAuthor)
            authors.Add(new JsonObject { ["name"] = namedAuthor });

        if (authors.Count > 0)
            item["authors"] = authors;

        return item;
    }

    private static JsonArray? ReadStructuredAuthors(string json)
    {
        try
        {
            return JsonNode.Parse(json) as JsonArray;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static void ApplySource(JsonObject item, string html, Uri sourceUrl)
    {
        var metadata = ReadSource(html, sourceUrl);

        foreach (var field in metadata)
            item[field.Key] = field.Value?.DeepClone();

        CleanTags(item);
    }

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

        CleanTags(item);
    }

    private static void CleanTags(JsonObject item)
    {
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

        var times = article.SelectNodes(".//time | .//*[@itemprop='datePublished']");

        if (times is not null)
        {
            for (var index = 0; index < times.Count; index++)
                if (IsModified(times[index]) == false &&
                    JsonFeedValidator.TryParseDate(times[index].GetAttributeValue("datetime", times[index].GetAttributeValue("content", "")), out var date))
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
                if (nodes[index].GetAttributeValue("itemprop", "").Equals(name, StringComparison.OrdinalIgnoreCase) ||
                    nodes[index].GetAttributeValue("property", "").Equals(name, StringComparison.OrdinalIgnoreCase) ||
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
    private static JsonArray ReadAuthors(HtmlNode article, Uri sourceUrl, string? publisher)
    {
        var authors = new JsonArray();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nodes = article.SelectNodes(".//*")?.Where(HtmlSemantics.IsAuthor).ToArray();

        if (nodes is not null)
            for (var index = 0; index < nodes.Length; index++)
            {
                var node = nodes[index];
                var links = node.Name == "a" ? new[] { node } : node.SelectNodes(".//a")?.ToArray() ?? [];

                if (links.Length == 0)
                    AddAuthor(Text(node), null, null);
                else
                    for (var link = 0; link < links.Length; link++)
                        AddAuthor(Text(links[link]), links[link].GetAttributeValue("href", ""),
                            links[link].SelectSingleNode(".//img")?.GetAttributeValue("src", ""));
            }

        var credits = article.SelectNodes(".//*")?.Where(HtmlSemantics.IsCredits).ToArray();

        if (credits is not null)
            for (var index = 0; index < credits.Length; index++)
                foreach (Match match in Regex.Matches(Text(credits[index]) ?? "",
                    @"(?:Reporting|Writing|Reported|Written) by\s+(.+?)(?=;|\b(?:Editing|Reporting|Writing|Reported|Written) by\b|$)", RegexOptions.IgnoreCase))
                    foreach (var group in Regex.Split(match.Groups[1].Value, @"\s+and\s+"))
                        foreach (var name in Regex.Split(Regex.Replace(group, @"\s+in\s+.+$", "", RegexOptions.IgnoreCase), @",\s*"))
                            AddAuthor(name, null, null);

        if (authors.Count > 1)
            for (var index = authors.Count - 1; index >= 0; index--)
                if (GetString(authors[index]?["name"]) is { } name && name.Equals(publisher, StringComparison.OrdinalIgnoreCase))
                    authors.RemoveAt(index);

        return authors;

        void AddAuthor(string? name, string? href, string? avatar)
        {
            name = Regex.Replace(name ?? "", @"^By\s+", "", RegexOptions.IgnoreCase)
                .Replace("\u200b", "").Replace("\u2060", "").Trim(' ', ';', '.');

            if (name.Length == 0 || names.Add(name) == false)
                return;

            var author = new JsonObject { ["name"] = name };

            if (href is not null && HtmlPromptContent.TryResolveUrl(sourceUrl, href, out var url))
                author["url"] = url;

            if (avatar is not null && HtmlPromptContent.TryResolveUrl(sourceUrl, avatar, out var image))
                author["avatar"] = image;

            authors.Add(author);
        }
    }

}
