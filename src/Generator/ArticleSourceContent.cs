using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using HtmlAgilityPack;

namespace Generator;

internal sealed record ArticleSourceBlock(int Id, string Html, string Text, bool Required, string Context, bool Reporting);

internal sealed class ArticleSourceContent
{
    private const string BlockTags = ".//p | .//div | .//header | .//h1 | .//time | .//h2 | .//h3 | .//h4 | .//h5 | .//h6 | .//ul | .//ol | .//table | .//figure | .//blockquote | .//pre";
    private static readonly HashSet<string> AtomicTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "h2", "h3", "h4", "h5", "h6", "ul", "ol", "table", "figure", "blockquote", "pre", "img"
    };
    internal string Html { get; }
    internal Uri SourceUrl { get; }
    internal Uri ArticleUrl { get; }
    internal JsonObject Metadata { get; }
    internal IReadOnlyList<ArticleSourceBlock> Blocks { get; }
    internal bool HasArticleBody { get; }
    internal string SourceHash { get; }
    private readonly string _contextHtml;
    internal IReadOnlyList<int>? SelectedBlockIds { get; private set; }

    private ArticleSourceContent(string html, Uri sourceUrl, Uri articleUrl, JsonObject metadata,
        IReadOnlyList<ArticleSourceBlock> blocks, bool hasArticleBody, string sourceHash, string contextHtml)
    {
        Html = html;
        SourceUrl = sourceUrl;
        ArticleUrl = articleUrl;
        Metadata = metadata;
        Blocks = blocks;
        HasArticleBody = hasArticleBody;
        SourceHash = sourceHash;
        _contextHtml = contextHtml;
    }

    internal static ArticleSourceContent Create(string html, Uri sourceUrl)
    {
        var cleaned = HtmlPromptContent.Prepare(html, sourceUrl);
        var metadata = ArticleMetadata.ReadSource(cleaned, sourceUrl);
        var document = new HtmlDocument();
        document.LoadHtml(cleaned);
        var root = document.DocumentNode;
        var article = root.SelectSingleNode(".//article") ?? root.SelectSingleNode(".//main")
            ?? root.SelectSingleNode(".//body") ?? root;
        var (body, explicitBody) = HtmlSemantics.FindBody(article);
        var blocks = new List<ArticleSourceBlock>();
        var sourceNodes = new List<HtmlNode>();
        var hasReporting = false;
        var content = body ?? article;
        var leadImage = article.SelectNodes(".//img[@src]")?.FirstOrDefault(image =>
            HtmlSemantics.IsPortrait(image) == false && image.Ancestors().Any(parent =>
                HtmlSemantics.IsAuthor(parent) || HtmlSemantics.IsPortrait(parent)) == false);

        if (leadImage is null &&
            root.SelectSingleNode(".//meta[@property='og:image' or @name='og:image']") is { } imageMetadata &&
            HtmlPromptContent.TryResolveUrl(sourceUrl, imageMetadata.GetAttributeValue("content", ""), out var metadataImage))
        {
            var alt = HtmlEntity.DeEntitize(root.SelectSingleNode(".//meta[@property='og:image:alt' or @name='og:image:alt']")
                ?.GetAttributeValue("content", "") ?? "");
            Add(HtmlNode.CreateNode($"<img src=\"{WebUtility.HtmlEncode(metadataImage)}\" alt=\"{WebUtility.HtmlEncode(alt)}\">"));
        }

        // Some publishers keep the lead image in the article header.
        if (body is not null && leadImage is not null && leadImage.Ancestors().Contains(body) == false)
            Add(leadImage.Ancestors("figure").FirstOrDefault() ?? leadImage);

        Visit(content);

        if (hasReporting == false)
            throw new JsonException("Source requires readable article paragraphs.");

        var context = article.CloneNode(true);

        for (var index = sourceNodes.Count - 1; index >= 0; index--)
        {
            var path = sourceNodes[index].XPath;

            if (path.StartsWith(article.XPath + "/", StringComparison.Ordinal))
                context.SelectSingleNode("." + path[article.XPath.Length..])?.Remove();
        }

        return new ArticleSourceContent(cleaned, sourceUrl, ArticleUrls.Preferred(root, sourceUrl), metadata, blocks,
            explicitBody && blocks.TrueForAll(block => block.Required),
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(html))).ToLowerInvariant(), context.OuterHtml);

        void Visit(HtmlNode node)
        {
            if (node.NodeType == HtmlNodeType.Text)
            {
                if (Normalize(node.InnerText).Length > 0)
                    Add(HtmlNode.CreateNode("<p>" + node.OuterHtml + "</p>"));
                return;
            }

            if (node.NodeType != HtmlNodeType.Element && node != content)
                return;

            if (node.Name is "head" or "h1" or "time" or "meta" or "title" ||
                HtmlSemantics.IsAuthor(node) || HtmlSemantics.IsCredits(node) || HtmlSemantics.IsPortrait(node))
                return;

            if (AtomicTags.Contains(node.Name) || node.Name == "div" && node.SelectSingleNode(BlockTags) is null)
            {
                Add(node);
                return;
            }

            for (var index = 0; index < node.ChildNodes.Count; index++)
                Visit(node.ChildNodes[index]);
        }

        void Add(HtmlNode node)
        {
            var text = Normalize(node.InnerText);

            if (text.Length == 0 && node.SelectSingleNode(".//img[@src]") is null &&
                (node.Name != "img" || node.Attributes["src"] is null))
                return;

            var copy = node.CloneNode(true);
            var nodes = copy.SelectNodes(". | .//*");

            if (nodes is not null)
                for (var index = 0; index < nodes.Count; index++)
                    for (var attribute = nodes[index].Attributes.Count - 1; attribute >= 0; attribute--)
                        if (nodes[index].Attributes[attribute].Name is not ("src" or "href" or "alt" or "title" or "colspan" or "rowspan" or "lang"))
                            nodes[index].Attributes.RemoveAt(attribute);

            if (copy.Name == "div")
                copy.Name = "p";

            var reporting = text.Length > 0 && copy.Name is "p" or "ul" or "ol" or "table" or "blockquote" or "pre" &&
                (explicitBody || HtmlSemantics.LinkDensity(node) < 0.7);
            hasReporting |= reporting;
            var auxiliary = HtmlSemantics.HasAuxiliaryHints(node) || node.Ancestors().TakeWhile(parent => parent != content)
                .Any(HtmlSemantics.HasAuxiliaryHints);
            var required = (auxiliary == false || HtmlSemantics.IsEditorialSummary(node)) && (explicitBody ||
                body is not null && reporting && text.Length >= 80 && HtmlSemantics.LinkDensity(node) < 0.3);
            blocks.Add(new ArticleSourceBlock(blocks.Count, copy.OuterHtml, text, required, HtmlSemantics.Context(node), reporting));
            sourceNodes.Add(node);
        }
    }

    internal string CreatePromptHtml()
    {
        var prompt = new StringBuilder();
        prompt.Append("<source_metadata>").Append(Metadata.ToJsonString()).Append("</source_metadata>\n")
            .Append("<page_context>").Append(_contextHtml).Append("</page_context>\n");

        for (var index = 0; index < Blocks.Count; index++)
            prompt.Append("<source_block id=\"").Append(index.ToString(CultureInfo.InvariantCulture))
                .Append("\" required=\"").Append(Blocks[index].Required ? "true" : "false")
                .Append("\" context=\"").Append(WebUtility.HtmlEncode(Blocks[index].Context)).Append("\">").Append(Blocks[index].Html).Append("</source_block>\n");

        return prompt.ToString();
    }

    internal JsonObject ParseSelection(string response)
    {
        var item = ArticleItemParser.ParseObject(response);

        if (item["block_ids"] is not JsonArray ids || ids.Count == 0)
            throw new JsonException("Model response requires nonempty block_ids.");

        var selected = ValidateSelection(ids.Select(value =>
            value is JsonValue id && id.TryGetValue<int>(out var number) ? number : -1).ToArray());

        return Assemble(item, selected);
    }

    private HashSet<int> ValidateSelection(IReadOnlyList<int> ids)
    {
        var selected = new HashSet<int>();

        for (var index = 0; index < ids.Count; index++)
            if (ids[index] < 0 || ids[index] >= Blocks.Count || selected.Add(ids[index]) == false)
                throw new JsonException("Model selected an unknown or duplicate source block.");

        for (var index = 0; index < Blocks.Count; index++)
            if (Blocks[index].Required && selected.Contains(index) == false)
                throw new JsonException("Model omitted a required source paragraph.");

        if (selected.Any(id => Blocks[id].Reporting) == false)
            throw new JsonException("Selection requires written article reporting.");

        return selected;
    }

    internal JsonObject RecoverFromSource()
    {
        if (HasArticleBody == false)
            throw new JsonException("Source recovery requires an identified article body.");

        return Assemble(new JsonObject(), null);
    }

    private JsonObject Assemble(JsonObject item, HashSet<int>? selected)
    {
        foreach (var name in item.Select(field => field.Key).ToArray())
            if (name is not ("title" or "date_published" or "date_modified" or "authors" or "tags"))
                item.Remove(name);

        SelectedBlockIds = Blocks.Where(block => selected is null || selected.Contains(block.Id)).Select(block => block.Id).ToArray();
        var sourceBlocks = string.Concat(SelectedBlockIds.Select(id => Blocks[id].Html));
        item["content_html"] = sourceBlocks;
        ArticleMetadata.ApplySource(item, Html, SourceUrl);
        return ArticleItemParser.Parse(item.ToJsonString(), SourceUrl, sourceBlocks, ArticleUrl);
    }

    internal void ValidateCached(JsonObject item, IReadOnlyList<int>? blockIds = null)
    {
        var cachedId = item["id"]?.GetValue<string>();
        var cachedUrl = item["url"]?.GetValue<string>();

        if (cachedId != cachedUrl || cachedUrl != ArticleUrl.AbsoluteUri && cachedUrl != SourceUrl.AbsoluteUri)
            throw new JsonException("Saved article URL differs from its source.");

        blockIds ??= SelectedBlockIds;

        if (blockIds is null && HasArticleBody == false)
            throw new JsonException("Saved article requires source block selection metadata.");

        var selected = ValidateSelection(blockIds ?? Blocks.Select(block => block.Id).ToArray());
        SelectedBlockIds = Blocks.Where(block => selected.Contains(block.Id)).Select(block => block.Id).ToArray();
        var sourceBlocks = string.Concat(SelectedBlockIds.Select(id => Blocks[id].Html));
        var parsed = ArticleItemParser.Parse(item.ToJsonString(), SourceUrl, sourceBlocks, ArticleUrl);
        var document = new HtmlDocument();
        document.LoadHtml(parsed["content_html"]!.GetValue<string>());
        var text = Normalize(document.DocumentNode.InnerText);
        var position = 0;

        for (var index = 0; index < Blocks.Count; index++)
        {
            var block = Blocks[index];

            if (selected.Contains(index) == false)
                continue;

            var match = text.IndexOf(block.Text, position, StringComparison.Ordinal);

            if (match < 0)
                throw new JsonException("Saved article omits or reorders source paragraphs.");

            position = match + block.Text.Length;
        }

        var expected = new HtmlDocument();
        expected.LoadHtml(sourceBlocks);

        if (text != Normalize(expected.DocumentNode.InnerText))
            throw new JsonException("Saved article contains text outside its source blocks.");

        foreach (var field in new[] { "date_published", "date_modified" })
            if (Metadata[field] is JsonValue knownDate && knownDate.TryGetValue<string>(out var expectedDate) &&
                (JsonFeedValidator.TryParseDate(item[field]?.GetValue<string>(), out var actualDate) == false ||
                    actualDate != DateTimeOffset.Parse(expectedDate, CultureInfo.InvariantCulture)))
                throw new JsonException("Saved article date differs from its source.");

        if (Metadata["authors"] is JsonArray sourceAuthors &&
            (item["authors"] is not JsonArray cachedAuthors || cachedAuthors.Count != sourceAuthors.Count))
            throw new JsonException("Saved article writers differ from its source.");

        if (Metadata["authors"] is JsonArray knownAuthors)
            for (var index = 0; index < knownAuthors.Count; index++)
            {
                var name = knownAuthors[index]?["name"]?.GetValue<string>();
                var found = item["authors"] is JsonArray authors && authors.Any(author =>
                    Normalize(author?["name"]?.GetValue<string>() ?? "") == Normalize(name ?? ""));

                if (found == false)
                    throw new JsonException("Saved article omits a known source writer.");
            }

        var sourceImages = expected.DocumentNode.SelectNodes(".//img[@src]");
        var allowedImages = new HashSet<string>(StringComparer.Ordinal);

        if (sourceImages is not null)
            for (var index = 0; index < sourceImages.Count; index++)
                allowedImages.Add(HtmlEntity.DeEntitize(sourceImages[index].GetAttributeValue("src", "")));

        if (allowedImages.Count > 0 && item["image"] is not JsonValue)
            throw new JsonException("Saved article omits its source preview image.");

        if (item["image"] is JsonValue preview && preview.TryGetValue<string>(out var previewUrl) &&
            allowedImages.Contains(previewUrl) == false)
            throw new JsonException("Saved article preview image differs from its source.");

        var images = document.DocumentNode.SelectNodes(".//img[@src]");

        if (images is not null)
            for (var index = 0; index < images.Count; index++)
                if (allowedImages.Contains(HtmlEntity.DeEntitize(images[index].GetAttributeValue("src", ""))) == false)
                    throw new JsonException("Saved article contains an image absent from its source.");

        var links = document.DocumentNode.SelectNodes(".//a[@href]");

        if (links is not null)
            for (var index = 0; index < links.Count; index++)
                if (HtmlPromptContent.TryResolveUrl(SourceUrl, links[index].GetAttributeValue("href", ""), out _) == false)
                    throw new JsonException("Saved article contains an invalid link.");
    }

    internal static string Normalize(string htmlText)
    {
        var text = HtmlEntity.DeEntitize(htmlText);
        var result = new StringBuilder();
        var space = false;

        for (var index = 0; index < text.Length; index++)
        {
            var character = text[index];

            if (char.GetUnicodeCategory(character) == UnicodeCategory.Format)
                continue;

            if (char.IsLetterOrDigit(character))
            {
                if (space && result.Length > 0)
                    result.Append(' ');

                result.Append(char.ToLowerInvariant(character));
                space = false;
            }
            else
                space = true;
        }

        return result.ToString();
    }
}
