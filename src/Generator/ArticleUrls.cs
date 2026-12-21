using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace Generator;

internal static class ArticleUrls
{
    // Browser query-stripping lists distinguish tracking identifiers from general keys such as "ref".
    private static readonly HashSet<string> TrackingParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "__hsfp", "__hssc", "__hstc", "__s", "_branch_match_id", "_branch_referrer",
        "_ga", "_gl", "_hsenc", "_hsmi", "_kx", "_openstat", "at_recipient_id",
        "bsft_clkid", "bsft_uid", "dclid", "epik", "fbclid", "gad_campaignid", "gad_source",
        "gbraid", "gclid", "gclsrc", "hsCtaTracking", "igshid", "irclickid", "li_fat_id",
        "mc_cid", "mc_eid", "mkt_tok", "msclkid", "obclid", "oly_anon_id", "oly_enc_id",
        "pk_campaign", "pk_cid", "pk_content", "pk_kwd", "pk_medium", "pk_source",
        "rb_clickid", "rdt_cid", "s_cid", "s_kwcid", "sfmc_activityid", "sfmc_id", "srsltid",
        "ss_email_id", "syclid", "tblci", "ttclid", "twclid", "vero_conv", "vero_id",
        "wbraid", "wickedid", "yclid", "ymclid", "ysclid"
    };

    private static readonly Regex HomepagePlacement = new(
        @"^(?:[a-z0-9]+_)*(?:hp|home|homepage)_(?:[a-z0-9]+_)*pos_?[0-9]+$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static bool IsCanonicalLink(HtmlNode node) =>
        node.Name == "link" && node.GetAttributeValue("rel", "")
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Contains("canonical", StringComparer.OrdinalIgnoreCase);

    internal static Uri Preferred(HtmlNode root, Uri sourceUrl, bool rejectInvalid = false)
    {
        var head = MetadataRoot(root);
        var linkBase = DocumentBase(root, sourceUrl);
        return ReadDeclaredUrl(head, linkBase, null, rejectInvalid) ??
            ReadDeclaredUrl(head, linkBase, "canonical", rejectInvalid) ??
            ReadDeclaredUrl(head, linkBase, "og:url", rejectInvalid) ??
            WithoutTracking(sourceUrl);
    }

    internal static Uri? CanonicalLink(string? html, Uri sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(html))
            return null;

        var document = new HtmlDocument();
        document.LoadHtml(html);
        var root = document.DocumentNode;
        return ReadDeclaredUrl(MetadataRoot(root), DocumentBase(root, sourceUrl), null, false);
    }

    internal static Uri Preferred(string? html, Uri sourceUrl)
    {
        if (string.IsNullOrWhiteSpace(html))
            return WithoutTracking(sourceUrl);

        var document = new HtmlDocument();
        document.LoadHtml(html);
        return Preferred(document.DocumentNode, sourceUrl);
    }

    internal static Uri WithoutTracking(Uri url)
    {
        if (url.IsAbsoluteUri == false || url.Scheme is not ("http" or "https") || url.Query.Length <= 1)
            return url;

        var parameters = url.Query[1..].Split('&');
        var retained = Array.FindAll(parameters, parameter => IsTracking(parameter) == false);
        return retained.Length == parameters.Length
            ? url
            : new UriBuilder(url) { Query = string.Join('&', retained) }.Uri;
    }

    internal static string MatchKey(string address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var url) && url.Scheme is "http" or "https"
            ? WithoutTracking(url).AbsoluteUri
            : address;

    internal static void NormalizeMetadata(HtmlNode root, Uri sourceUrl)
    {
        var linkBase = DocumentBase(root, sourceUrl);
        var nodes = MetadataRoot(root).SelectNodes("./link[@rel][@href] | ./meta[@content]");

        if (nodes is null)
            return;

        for (var index = 0; index < nodes.Count; index++)
        {
            var node = nodes[index];
            var attribute = IsCanonicalLink(node) ? "href" :
                IsMetaUrl(node, "canonical") || IsMetaUrl(node, "og:url") ? "content" : null;

            if (attribute is null)
                continue;

            if (Resolve(linkBase, node.GetAttributeValue(attribute, "")) is { } url)
                node.SetAttributeValue(attribute, url.AbsoluteUri);
            else
                node.Attributes.Remove(attribute);
        }
    }

    private static HtmlNode MetadataRoot(HtmlNode root) =>
        root.SelectSingleNode("./html/head | ./head") ?? root;

    private static Uri DocumentBase(HtmlNode root, Uri sourceUrl) =>
        Resolve(sourceUrl, MetadataRoot(root).SelectSingleNode("./base[@href]")
            ?.GetAttributeValue("href", "")) ?? sourceUrl;

    private static Uri? ReadDeclaredUrl(HtmlNode head, Uri linkBase, string? metaName, bool rejectInvalid)
    {
        var nodes = head.SelectNodes(metaName is null ? "./link[@rel]" : "./meta");
        Uri? canonical = null;

        if (nodes is not null)
            for (var index = 0; index < nodes.Count; index++)
            {
                var node = nodes[index];

                if ((metaName is null ? IsCanonicalLink(node) : IsMetaUrl(node, metaName)) == false)
                    continue;

                var candidate = Resolve(linkBase, node.GetAttributeValue(metaName is null ? "href" : "content", ""));

                if (candidate is null)
                {
                    if (rejectInvalid)
                        throw new InvalidOperationException("Invalid canonical URL.");

                    continue;
                }

                if (canonical is not null && canonical.AbsoluteUri != candidate.AbsoluteUri)
                {
                    if (rejectInvalid)
                        throw new InvalidOperationException("Conflicting canonical URLs.");

                    return null;
                }

                canonical = candidate;
            }

        return canonical;
    }

    private static bool IsMetaUrl(HtmlNode node, string name) =>
        node.Name == "meta" &&
        (node.GetAttributeValue("property", "").Equals(name, StringComparison.OrdinalIgnoreCase) ||
         node.GetAttributeValue("name", "").Equals(name, StringComparison.OrdinalIgnoreCase));

    private static Uri? Resolve(Uri linkBase, string? address)
    {
        var value = HtmlEntity.DeEntitize(address ?? "").Trim();
        return value.Length > 0 && value[0] != '#' &&
            Uri.TryCreate(linkBase, value, out var url) &&
            url.Scheme is "http" or "https" && url.UserInfo.Length == 0
            ? url
            : null;
    }

    private static bool IsTracking(string parameter)
    {
        var separator = parameter.IndexOf('=');
        var name = Uri.UnescapeDataString(separator < 0 ? parameter : parameter[..separator]);
        return TrackingParameters.Contains(name) ||
            name.StartsWith("utm_", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("mtm_", StringComparison.OrdinalIgnoreCase) ||
            separator >= 0 && name.Equals("mod", StringComparison.OrdinalIgnoreCase) &&
            HomepagePlacement.IsMatch(Uri.UnescapeDataString(parameter[(separator + 1)..]));
    }
}
