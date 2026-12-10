using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using HtmlAgilityPack;

namespace Generator;

internal static class ArticleStructuredMetadata
{
    internal static void Preserve(HtmlDocument document, Uri? sourceUrl)
    {
        var root = document.DocumentNode;
        var scripts = root.SelectNodes(".//script");
        JsonObject? selected = null;
        var graph = new List<JsonObject>();
        var bestScore = -1;
        var headline = HtmlEntity.DeEntitize(root.SelectSingleNode(".//h1")?.InnerText ?? "").Trim();

        if (scripts is null)
            return;

        for (var index = 0; index < scripts.Count; index++)
        {
            if (scripts[index].GetAttributeValue("type", "").Split(';')[0].Trim()
                .Equals("application/ld+json", StringComparison.OrdinalIgnoreCase) == false)
                continue;

            JsonNode? data;

            try
            {
                data = JsonNode.Parse(scripts[index].InnerHtml);
            }
            catch (JsonException)
            {
                continue;
            }

            foreach (var candidate in Objects(data))
            {
                graph.Add(candidate);

                if (IsArticleType(candidate["@type"]) == false)
                    continue;

                var title = Text(candidate["headline"]);
                var address = Text(candidate["url"]) ?? Text(candidate["mainEntityOfPage"]) ??
                    (candidate["mainEntityOfPage"] is JsonObject page ? Text(page["@id"]) : null);
                var score = string.Equals(title, headline, StringComparison.OrdinalIgnoreCase) ? 4 : 0;

                if (sourceUrl is not null && address is not null &&
                    Uri.TryCreate(sourceUrl, address, out var canonical) && canonical == sourceUrl)
                    score += 8;

                if (score > bestScore)
                {
                    selected = candidate;
                    bestScore = score;
                }
            }
        }

        if (selected is null)
            return;

        Append("og:title", Text(selected["headline"]));
        Append("article:published_time", Text(selected["datePublished"]), true);
        Append("article:modified_time", Text(selected["dateModified"]), true);
        Append("og:image", Image(selected["image"]));
        var sources = selected["author"] is JsonArray array ? array : new JsonArray(selected["author"]?.DeepClone());
        var authors = new JsonArray();

        for (var index = 0; index < sources.Count; index++)
        {
            var author = sources[index];
            var reference = author is JsonObject entry ? Text(entry["@id"]) : null;

            if (reference is not null && author is JsonObject person && Text(person["name"]) is null)
                author = graph.Find(candidate => Text(candidate["@id"]) == reference && Text(candidate["name"]) is not null) ?? author;

            authors.Add(author?.DeepClone());
        }

        Append("generator:article-authors", authors.ToJsonString());

        void Append(string name, string? value, bool date = false)
        {
            if (string.IsNullOrWhiteSpace(value) || date && JsonFeedValidator.TryParseDate(value, out _) == false)
                return;

            var existing = root.SelectSingleNode($".//meta[@name='{name}' or @property='{name}']");

            if (existing is not null)
            {
                if (date && JsonFeedValidator.TryParseDate(HtmlEntity.DeEntitize(existing.GetAttributeValue("content", "")), out _) == false)
                    existing.SetAttributeValue("content", WebUtility.HtmlEncode(value));
                return;
            }

            root.AppendChild(HtmlNode.CreateNode($"<meta name=\"{name}\" content=\"{WebUtility.HtmlEncode(value)}\">"));
        }
    }

    internal static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool IsArticleType(JsonNode? node) => node is JsonArray types
        ? types.Any(IsArticleType)
        : Text(node) is { } type && (type.EndsWith("Article", StringComparison.OrdinalIgnoreCase) ||
            type.EndsWith("BlogPosting", StringComparison.OrdinalIgnoreCase));

    internal static string? Image(JsonNode? node) => node switch
    {
        JsonArray array => array.Count > 0 ? Image(array[0]) : null,
        JsonObject image => Text(image["url"]) ?? Text(image["contentUrl"]),
        _ => Text(node)
    };

    private static IEnumerable<JsonObject> Objects(JsonNode? node)
    {
        if (node is JsonObject item)
        {
            yield return item;

            foreach (var child in item)
                foreach (var nested in Objects(child.Value))
                    yield return nested;
        }
        else if (node is JsonArray array)
            for (var index = 0; index < array.Count; index++)
                foreach (var nested in Objects(array[index]))
                    yield return nested;
    }
}
