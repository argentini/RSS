using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace Generator;

internal static class HtmlSemantics
{
    private static readonly Regex WordBreak = new(@"(?<=[a-z])(?=[A-Z])|[^\p{L}]+", RegexOptions.CultureInvariant);
    private static readonly Regex CopyrightNotice = new(
        @"\A(?:copyright\s*(?:©|\(c\))?|©|\(c\))\s*[0-9]{4}(?:\s*[-–—]\s*[0-9]{2,4})?\s+" +
        @"[\p{L}\p{N}][\p{L}\p{M}\p{N}\s.,&'’()/-]{0,119}?[.\s·|]+all\s+rights\s+reserved\.?(?:\s+[0-9a-f]{16,64})?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string Labels(HtmlNode node)
    {
        var labels = string.Join(" ", new[] { "class", "id", "role", "itemprop", "rel", "aria-label", "data-testid", "data-component" }
            .Select(name => node.GetAttributeValue(name, "")));
        return " " + WordBreak.Replace(labels, " ").ToLowerInvariant().Trim() + " ";
    }

    internal static bool HasAny(HtmlNode node, params string[] words)
    {
        var labels = Labels(node);
        return Array.Exists(words, word => labels.Contains(" " + word + " ", StringComparison.Ordinal));
    }

    internal static bool IsBody(HtmlNode node) =>
        node.GetAttributeValue("itemprop", "").Split(' ').Contains("articleBody") ||
        node.Name is "div" or "section" or "main" or "article" &&
        HasAny(node, "article", "story", "entry", "post", "editorial") && HasAny(node, "body", "content", "text") &&
        HasAuxiliaryHints(node) == false;

    internal static bool IsAuthor(HtmlNode node) =>
        node.Name is not ("article" or "main" or "body") && IsBody(node) == false &&
        HasAny(node, "avatar", "bio", "biography") == false &&
        (node.GetAttributeValue("rel", "").Split(' ').Contains("author") ||
         node.GetAttributeValue("itemprop", "").Split(' ').Any(value => value is "author" or "creator") ||
         node.InnerText.Length < 250 && (HasAny(node, "byline") || HasAny(node, "author") && HasAny(node, "name")));

    internal static bool IsPortrait(HtmlNode node) => HasAny(node, "avatar") ||
        HasAny(node, "profile") && (node.Name == "img" || node.SelectSingleNode(".//img") is not null);

    internal static bool IsCredits(HtmlNode node) => HasAny(node, "credits", "credit", "signoff") ||
        Labels(node).Contains(" sign off ", StringComparison.Ordinal) ||
        node.GetAttributeValue("itemprop", "") == "creditText" ||
        node.Name is "p" or "div" && node.SelectSingleNode(".//p | .//div") is null &&
        Regex.IsMatch(HtmlEntity.DeEntitize(node.InnerText).Trim(), @"^(Reporting|Writing|Reported|Written)\s+by\b", RegexOptions.IgnoreCase);

    internal static bool HasAuxiliaryHints(HtmlNode node) =>
        HasAny(node, "sidebar", "related", "recommended", "recommendations", "newsletter", "subscribe", "signup",
            "promo", "promotion", "advertisement", "sponsored", "share", "sharing", "toolbar", "pagination", "license", "licensing") ||
        HasAny(node, "author") && HasAny(node, "bio", "biography") ||
        HasAny(node, "trust") && HasAny(node, "badge") ||
        HasAny(node, "context") && HasAny(node, "widget") ||
        HasAny(node, "read") && HasAny(node, "next") ||
        HasAny(node, "story") && HasAny(node, "card");

    internal static bool IsNoise(HtmlNode node)
    {
        if (IsStandaloneCopyrightNotice(node))
            return true;

        if (node.Name is "article" or "main" or "body" || IsBody(node) || HasAuxiliaryHints(node) == false)
            return false;

        if (HasAny(node, "author") && HasAny(node, "bio", "biography") &&
            (node.Name == "address" || node.SelectSingleNode(".//address | .//a[@rel='author']") is not null))
            return true;

        // Long, low-link prose can be reporting about a labelled subject.
        // Keep ambiguous content for the model instead of deleting it by its class name.
        var text = HtmlEntity.DeEntitize(node.InnerText);
        return text.Length < 250 || LinkDensity(node) > 0.35;
    }

    private static bool IsStandaloneCopyrightNotice(HtmlNode node)
    {
        if (node.Name is not ("p" or "div" or "small"))
            return false;

        var text = HtmlEntity.DeEntitize(node.InnerText).Trim();
        return CopyrightNotice.IsMatch(text) &&
            node.SelectSingleNode("ancestor::blockquote | ancestor::q | ancestor::figure | ancestor::figcaption | " +
                "ancestor::pre | ancestor::code | .//blockquote | .//q | .//figure | .//img | .//pre | .//code") is null;
    }

    internal static bool IsEditorialSummary(HtmlNode node) => HasAny(node, "summary", "abstract") &&
        HtmlEntity.DeEntitize(node.InnerText).Length > 50 && LinkDensity(node) < 0.3;

    internal static double LinkDensity(HtmlNode node)
    {
        var length = Math.Max(1, HtmlEntity.DeEntitize(node.InnerText).Length);
        var links = node.SelectNodes(".//a");
        var linked = node.Name == "a" ? length : 0;

        if (links is not null)
            for (var index = 0; index < links.Count; index++)
                linked += HtmlEntity.DeEntitize(links[index].InnerText).Length;

        return Math.Min(1, (double)linked / length);
    }

    internal static (HtmlNode? Node, bool Explicit) FindBody(HtmlNode root)
    {
        var nodes = root.SelectNodes(". | .//*");
        HtmlNode? explicitBody = null;
        double best = 0;
        var regions = new Dictionary<HtmlNode, (double Score, int Paragraphs)>();

        if (nodes is null)
            return (null, false);

        for (var index = 0; index < nodes.Count; index++)
        {
            var node = nodes[index];
            var textLength = HtmlEntity.DeEntitize(node.InnerText).Trim().Length;

            if (IsBody(node))
            {
                var score = textLength * (1 - LinkDensity(node));

                if (score > best)
                {
                    explicitBody = node;
                    best = score;
                }
            }

            if (node.Name is not ("p" or "div") || node.SelectSingleNode(".//p | .//div") is not null ||
                textLength < 80 || LinkDensity(node) > 0.3 || HasAuxiliaryHints(node))
                continue;

            var parent = node.ParentNode;

            for (var depth = 0; parent is not null && depth < 2; depth++, parent = parent.ParentNode)
            {
                if (parent != root && parent.Ancestors().Contains(root) == false)
                    break;

                var prior = regions.GetValueOrDefault(parent);
                regions[parent] = (prior.Score + textLength / (depth + 1.0), prior.Paragraphs + 1);
            }
        }

        if (explicitBody is not null)
            return (explicitBody, true);

        HtmlNode? inferred = null;
        best = 0;

        foreach (var region in regions)
            if (region.Value.Paragraphs >= 3 && region.Value.Score >= 300 &&
                LinkDensity(region.Key) < 0.25 && region.Value.Score > best)
            {
                inferred = region.Key;
                best = region.Value.Score;
            }

        return (inferred, false);
    }

    internal static string Context(HtmlNode node)
    {
        var context = node.Name + "; " + Labels(node).Trim();
        var parent = node.ParentNode;

        for (var depth = 0; parent is not null && depth < 2; depth++, parent = parent.ParentNode)
            context += "; " + parent.Name + " " + Labels(parent).Trim();

        var heading = node.SelectSingleNode("preceding::*[self::h1 or self::h2 or self::h3][1]");

        if (heading is not null)
            context += "; heading: " + HtmlEntity.DeEntitize(heading.InnerText).Trim();

        return context;
    }
}
