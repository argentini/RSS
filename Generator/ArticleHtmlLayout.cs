using System.Text;
using System.Text.Json.Nodes;
using HtmlAgilityPack;

namespace Generator;

public static class ArticleHtmlLayout
{
    private const string BlockGap = "1.25em";
    private const string BlockDescendants =
        ".//address | .//article | .//aside | .//blockquote | .//div | .//dl | " +
        ".//figure | .//footer | .//form | .//h1 | .//h2 | .//h3 | .//h4 | " +
        ".//h5 | .//h6 | .//header | .//hr | .//main | .//nav | .//ol | " +
        ".//p | .//pre | .//section | .//table | .//ul";

    public static void Apply(JsonObject item)
    {
        if (item["content_html"] is JsonValue value &&
            value.TryGetValue<string>(out var html) &&
            string.IsNullOrWhiteSpace(html) == false)
            item["content_html"] = Format(html);
    }

    public static string Format(string html)
    {
        var document = new HtmlDocument();
        document.LoadHtml(html);
        var nodes = document.DocumentNode.SelectNodes(".//p | .//div | .//figure | .//img");

        if (nodes is null)
            return html;

        for (var index = 0; index < nodes.Count; index++)
        {
            var node = nodes[index];

            if (node.SelectSingleNode("ancestor::figcaption") is not null ||
                node.Name == "div" && node.SelectSingleNode(BlockDescendants) is not null ||
                node.Name == "img" && node.SelectSingleNode("ancestor::figure | ancestor::p") is not null)
                continue;

            if (node.Name == "div")
                node.Name = "p";

            SetSpacing(node);
        }

        return document.DocumentNode.InnerHtml;
    }

    private static void SetSpacing(HtmlNode node)
    {
        var declarations = node.GetAttributeValue("style", "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var style = new StringBuilder();

        for (var index = 0; index < declarations.Length; index++)
        {
            var declaration = declarations[index];
            var separator = declaration.IndexOf(':');
            var property = separator >= 0 ? declaration[..separator].Trim() : declaration;

            if (property.Equals("margin-top", StringComparison.OrdinalIgnoreCase) ||
                property.Equals("margin-bottom", StringComparison.OrdinalIgnoreCase) ||
                node.Name == "img" && property.Equals("display", StringComparison.OrdinalIgnoreCase))
                continue;

            style.Append(declaration).Append(';');
        }

        if (node.Name == "img")
            style.Append("display:block;");

        style.Append("margin-top:0;margin-bottom:").Append(BlockGap).Append(';');
        node.SetAttributeValue("style", style.ToString());
    }
}
