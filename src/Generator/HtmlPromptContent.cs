using System.Text;
using HtmlAgilityPack;

namespace Generator;

public static class HtmlPromptContent
{
    private static readonly HashSet<string> RemovedElements = new(
        StringComparer.OrdinalIgnoreCase)
    {
        "script",
        "style",
        "noscript",
        "template",
        "nav",
        "aside",
        "footer",
        "dialog",
        "form",
        "input",
        "select",
        "textarea",
        "button",
        "fieldset",
        "legend",
        "option",
        "optgroup",
        "datalist",
        "output",
        "iframe",
        "canvas",
        "svg",
        "object",
        "embed",
        "video",
        "audio"
    };

    private static readonly HashSet<string> RemovedRoles = new(
        StringComparer.OrdinalIgnoreCase)
    {
        "navigation",
        "complementary",
        "contentinfo",
        "dialog",
        "alertdialog"
    };

    private static readonly HashSet<string> KeptAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "href", "src", "alt", "title", "class", "id", "role", "datetime",
        "itemprop", "itemtype", "rel", "name", "property", "content", "data-testid",
        "colspan", "rowspan", "lang", "data-component", "aria-label"
    };

    public static string Prepare(string html) => Prepare(html, null);

    public static string Prepare(string html, Uri? sourceUrl) => Prepare(ParseDocument(html), sourceUrl);

    internal static (string Html, Uri ArticleUrl) PrepareArticle(string html, Uri sourceUrl)
    {
        var document = ParseDocument(html);
        var articleUrl = ArticleUrls.Preferred(document.DocumentNode, sourceUrl, rejectInvalid: true);
        return (Prepare(document, sourceUrl), articleUrl);
    }

    private static HtmlDocument ParseDocument(string html)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(html);
        var document = new HtmlDocument();
        document.LoadHtml(html);
        return document;
    }

    private static string Prepare(HtmlDocument document, Uri? sourceUrl)
    {
        ArticleStructuredMetadata.Preserve(document, sourceUrl);
        Clean(document.DocumentNode);

        if (sourceUrl is not null)
            ArticleUrls.NormalizeMetadata(document.DocumentNode, sourceUrl);

        NormalizeAttributes(document.DocumentNode, sourceUrl);
        var article = FindLargest(document.DocumentNode, "article");
        var main = article is null
            ? FindLargest(document.DocumentNode, "main")
            : null;
        var content = article ?? main ?? document.DocumentNode;
        var visibleContent = article
            ?? main
            ?? document.DocumentNode.SelectSingleNode(".//body")
            ?? document.DocumentNode;

        if (ContainsVisibleText(visibleContent) == false)
            throw new InvalidOperationException(
                "HTML contains no visible content.");

        var prepared = new StringBuilder(content.OuterHtml.Length);

        if (ReferenceEquals(content, document.DocumentNode) == false)
            AppendMetadata(document.DocumentNode, prepared);

        prepared.Append(content.OuterHtml);
        return prepared.ToString().Trim();
    }

    internal static bool HasVisibleContent(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return false;

        var document = new HtmlDocument();
        document.LoadHtml(html);
        Clean(document.DocumentNode);
        var content = FindLargest(document.DocumentNode, "article")
            ?? FindLargest(document.DocumentNode, "main")
            ?? document.DocumentNode.SelectSingleNode(".//body")
            ?? document.DocumentNode;
        return ContainsVisibleText(content);
    }

    private static void AppendMetadata(HtmlNode root, StringBuilder content)
    {
        var nodes = root.SelectNodes(".//title | .//meta | ./link[@rel] | .//head/link[@rel]");

        if (nodes is null)
            return;

        for (var index = 0; index < nodes.Count; index++)
            if (nodes[index].Name != "link" || ArticleUrls.IsCanonicalLink(nodes[index]))
                content.Append(nodes[index].OuterHtml);
    }

    private static void Clean(HtmlNode root)
    {
        var nodes = root.SelectNodes(".//* | .//comment()");

        if (nodes is null)
            return;

        for (var index = nodes.Count - 1; index >= 0; index--)
            if (ShouldRemove(nodes[index]))
                nodes[index].Remove();
    }

    private static bool ShouldRemove(HtmlNode node)
    {
        if (node.NodeType == HtmlNodeType.Comment)
            return true;

        if (RemovedElements.Contains(node.Name))
            return true;

        if (HasRemovedRole(node))
            return true;

        return node.Attributes["hidden"] is not null ||
            IsVisuallyHidden(node) ||
            node.GetAttributeValue("aria-hidden", "").Equals("true", StringComparison.OrdinalIgnoreCase) &&
                node.Name != "img" && node.SelectSingleNode(".//img[@src or @data-src]") is null ||
            HtmlSemantics.IsNoise(node);
    }

    private static bool HasRemovedRole(HtmlNode node)
    {
        var roles = node
            .GetAttributeValue("role", string.Empty)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

        for (var index = 0; index < roles.Length; index++)
            if (RemovedRoles.Contains(roles[index]))
                return true;

        return false;
    }

    private static bool IsVisuallyHidden(HtmlNode node)
    {
        var style = node.GetAttributeValue("style", "").Replace(" ", "");
        return style.Contains("display:none", StringComparison.OrdinalIgnoreCase) ||
            style.Contains("visibility:hidden", StringComparison.OrdinalIgnoreCase) ||
            style.Contains("clip:rect(", StringComparison.OrdinalIgnoreCase) ||
            style.Contains("clip-path:inset(", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsVisibleText(HtmlNode root)
    {
        var nodes = root.SelectNodes(".//text()");

        if (nodes is null)
            return false;

        for (var nodeIndex = 0; nodeIndex < nodes.Count; nodeIndex++)
        {
            var text = HtmlEntity.DeEntitize(nodes[nodeIndex].InnerText);

            for (var characterIndex = 0;
                characterIndex < text.Length;
                characterIndex++)
                if (char.IsWhiteSpace(text[characterIndex]) == false)
                    return true;
        }

        return false;
    }

    private static HtmlNode? FindLargest(HtmlNode root, string name)
    {
        var nodes = root.SelectNodes(".//" + name);

        if (nodes is null)
            return null;

        HtmlNode? result = null;
        var largestLength = 0.0;

        for (var index = 0; index < nodes.Count; index++)
        {
            var length = HtmlEntity.DeEntitize(nodes[index].InnerText).Length * (1 - HtmlSemantics.LinkDensity(nodes[index]));

            if (length <= largestLength)
                continue;

            result = nodes[index];
            largestLength = length;
        }

        return result;
    }
    private static void NormalizeAttributes(HtmlNode root, Uri? sourceUrl)
    {
        var nodes = root.SelectNodes(".//*");

        if (nodes is null)
            return;

        for (var index = 0; index < nodes.Count; index++)
        {
            var node = nodes[index];

            if (node.Name is not ("article" or "main" or "body" or "figure") &&
                HtmlSemantics.HasAny(node, "gallery", "carousel", "media", "figure") &&
                node.SelectSingleNode(".//img") is not null && node.SelectSingleNode(".//h1 | .//h2 | .//h3") is null &&
                (node.SelectNodes(".//p")?.Count ?? 0) <= 1)
                node.Name = "figure";
            else if (HtmlSemantics.HasAny(node, "caption") && node.Name is not ("figure" or "img" or "figcaption") &&
                node.Ancestors("figure").Any())
                node.Name = "figcaption";

            if (node.Name == "img" && string.IsNullOrWhiteSpace(node.GetAttributeValue("src", "")))
                node.SetAttributeValue("src", node.GetAttributeValue("data-src", ""));

            for (var attribute = node.Attributes.Count - 1; attribute >= 0; attribute--)
                if (KeptAttributes.Contains(node.Attributes[attribute].Name) == false)
                    node.Attributes.RemoveAt(attribute);

            if (sourceUrl is null)
                continue;

            foreach (var name in new[] { "href", "src" })
            {
                if (node.Attributes[name] is not { } value)
                    continue;

                if (TryResolveUrl(sourceUrl, value.Value ?? "", out var url))
                    value.Value = url;
                else
                    node.Attributes.Remove(name);
            }
        }
    }

    internal static bool TryResolveUrl(Uri sourceUrl, string value, out string url)
    {
        value = HtmlEntity.DeEntitize(value).Trim();
        url = "";

        if (value.Length == 0 || value == "..." || value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return false;

        if (value.StartsWith(sourceUrl.Host + "/", StringComparison.OrdinalIgnoreCase))
            value = sourceUrl.Scheme + "://" + value;

        if (Uri.TryCreate(sourceUrl, value, out var resolved) == false ||
            resolved.Scheme is not ("http" or "https") || resolved.UserInfo.Length > 0)
            return false;

        url = resolved.AbsoluteUri;
        return true;
    }

}
