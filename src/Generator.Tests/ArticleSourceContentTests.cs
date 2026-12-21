using System.Text.Json;
using System.Text.Json.Nodes;

namespace Generator.Tests;

[TestClass]
public sealed class ArticleSourceContentTests
{
    [TestMethod]
    [DataRow("<div class='author-avatar'><img src='/avatar.jpg'></div>", true, DisplayName = "Avatar container")]
    [DataRow("<img class='author-avatar' src='/avatar.jpg'>", true, DisplayName = "Avatar image")]
    [DataRow("<a rel='author'><img src='/avatar.jpg'></a>", true, DisplayName = "Author link image")]
    [DataRow("<a rel='author'><img src='/avatar.jpg'></a>", false, DisplayName = "Generic body excludes author image")]
    public void RecoverFromSource_AuthorAvatarOnly_OmitsPreview(string avatar, bool knownBody)
    {
        var bodyAttribute = knownBody ? "itemprop='articleBody'" : "";
        var source = ArticleSourceContent.Create($$"""
            <meta property="article:published_time" content="2026-12-10T14:00:00Z">
            <article><h1>Report</h1><header>{{avatar}}</header>
            <div {{bodyAttribute}}><p>Full reporting.</p></div></article>
            """, SourceUrl);
        var item = knownBody ? source.RecoverFromSource() : source.ParseSelection("{\"block_ids\":[0]}");

        Assert.IsFalse(item.ContainsKey("image"));
        Assert.DoesNotContain("avatar.jpg", item["content_html"]!.GetValue<string>());
        source.ValidateCached(item);
    }

    [TestMethod]
    public void RecoverFromSource_MetadataOnlyImage_EmbedsSourcePreviewAndAlt()
    {
        var source = ArticleSourceContent.Create("""
            <meta property="article:published_time" content="2026-12-10T14:00:00Z">
            <meta property="og:image" content="/photo.jpg?a=1&amp;b=2">
            <meta property="og:image:alt" content="A &quot;quoted&quot; caption">
            <article><h1>Report</h1><div itemprop="articleBody"><p>Full reporting.</p></div></article>
            """, SourceUrl);
        var item = source.RecoverFromSource();

        Assert.AreEqual("https://source.test/photo.jpg?a=1&b=2", item["image"]!.GetValue<string>());
        Assert.Contains("alt=\"A &quot;quoted&quot; caption\"", item["content_html"]!.GetValue<string>());
        Assert.Contains("<p>Full reporting.</p>", item["content_html"]!.GetValue<string>());
        source.ValidateCached(item);
    }

    internal const string SourceHtml = """
        <meta property="article:published_time" content="2026-12-10T14:00:00Z">
        <article><h1>Source report</h1><a class="byline" href="/writers/ada">Ada Gray</a>
        <div itemprop="articleBody"><p>First <a href="/facts">fact</a>.</p>
        <h2>Next section</h2><p>Second fact with a genuine... pause.</p>
        <figure><img src="/photo.jpg" alt="Source photo"><figcaption>Original caption.</figcaption></figure>
        </div></article>
        """;
    internal static readonly Uri SourceUrl = new("https://source.test/report");

    [TestMethod]
    [DataRow("<link rel='alternate CANONICAL' href='permalink?edition=us&amp;page=2'><meta property='og:url' content='/social'>",
        "https://source.test/news/permalink?edition=us&page=2", DisplayName = "Canonical link wins")]
    [DataRow("<link rel='canonical' href='javascript:void(0)'><meta property='og:url' content='social'>",
        "https://source.test/news/social", DisplayName = "Open Graph supplies the article URL")]
    [DataRow("<link rel='canonical' href='/first'><link rel='canonical' href='/second'>",
        "https://source.test/report?edition=uk&mod=compact", DisplayName = "Conflicting canonicals fall back")]
    [DataRow("", "https://source.test/report?edition=uk&mod=compact", DisplayName = "Trackers stripped from source URL")]
    public void RecoverFromSource_UsesPreferredUrlAfterHtmlPreparation(string metadata, string expected)
    {
        var sourceUrl = new Uri("https://source.test/report?%75tm_source=email&edition=uk&fbclid=click&mod=compact&mod=hp_lead_pos7");
        var raw = "<html><head><base href='/news/'>" + metadata + "</head><body>" + SourceHtml + "</body></html>";
        var prepared = HtmlPromptContent.Prepare(raw, sourceUrl);
        var source = ArticleSourceContent.Create(prepared, sourceUrl);
        var item = source.RecoverFromSource();

        Assert.AreEqual(expected, item["id"]?.GetValue<string>());
        Assert.AreEqual(expected, item["url"]?.GetValue<string>());
        Assert.AreEqual(expected, item["external_url"]?.GetValue<string>());
        source.ValidateCached(item);
    }

    [TestMethod]
    public void ParseSelection_ReversedIds_CopiesSourceInOrder()
    {
        var source = ArticleSourceContent.Create(SourceHtml, SourceUrl);
        var item = source.ParseSelection("""
            {"block_ids":[3,2,1,0],"title":"Invented headline","content_html":"<p>Fake text</p>","image":"https://fake.test/photo.jpg"}
            """);
        var html = item["content_html"]!.GetValue<string>();

        Assert.AreEqual("Source report", item["title"]!.GetValue<string>());
        Assert.AreEqual("2026-12-10T14:00:00.0000000+00:00", item["date_published"]!.GetValue<string>());
        Assert.AreEqual("Ada Gray", item["authors"]![0]!["name"]!.GetValue<string>());
        Assert.Contains("<p>First <a href=\"https://source.test/facts\">fact</a>.</p><h2>Next section</h2><p>Second fact with a genuine... pause.</p>", html);
        Assert.Contains("<figcaption>Original caption.</figcaption>", html);
        Assert.AreEqual("https://source.test/photo.jpg", item["image"]!.GetValue<string>());
        Assert.DoesNotContain("Fake text", html);
        Assert.DoesNotContain("fake.test", html);
        source.ValidateCached(item);
    }

    [TestMethod]
    [DataRow("[]", DisplayName = "Empty selection")]
    [DataRow("[0,1,2,99]", DisplayName = "Unknown block")]
    [DataRow("[0,1,2,3,3]", DisplayName = "Duplicate block")]
    [DataRow("[0,1,3]", DisplayName = "Missing paragraph")]
    [DataRow("[0,1,2]", DisplayName = "Missing caption")]
    [DataRow("[0,1,2,\"3\"]", DisplayName = "String block ID")]
    public void ParseSelection_InvalidIds_RejectsSelection(string ids)
    {
        var source = ArticleSourceContent.Create(SourceHtml, SourceUrl);
        Assert.ThrowsExactly<JsonException>(() => source.ParseSelection("{\"block_ids\":" + ids + "}"));
    }

    [TestMethod]
    public void RecoverFromSource_KnownBody_RecoversAllTextAndByline()
    {
        var source = ArticleSourceContent.Create(SourceHtml, SourceUrl);
        var item = source.RecoverFromSource();

        Assert.HasCount(4, source.Blocks);
        Assert.Contains("Second fact with a genuine... pause.", item["content_html"]!.GetValue<string>());
        Assert.AreEqual("Ada Gray", item["authors"]![0]!["name"]!.GetValue<string>());
        source.ValidateCached(item);
    }

    [TestMethod]
    public void RecoverFromSource_UnidentifiedBody_RequiresModelSelection()
    {
        var source = ArticleSourceContent.Create("<article><p>Reporting.</p></article>", SourceUrl);
        Assert.ThrowsExactly<JsonException>(() => source.RecoverFromSource());
    }

    [TestMethod]
    public void Create_NestedListsQuotesAndParagraphDivs_PreservesEachBlockOnce()
    {
        var source = ArticleSourceContent.Create("""
            <article><div itemprop="articleBody"><div>Opening text.</div>
            <ul><li>First point.</li><li>Second point.</li></ul>
            <blockquote><p>Quoted text.</p></blockquote></div></article>
            """, SourceUrl);

        Assert.HasCount(3, source.Blocks);
        Assert.AreEqual("<p>Opening text.</p>", source.Blocks[0].Html);
        Assert.AreEqual("<ul><li>First point.</li><li>Second point.</li></ul>", source.Blocks[1].Html);
        Assert.AreEqual("<blockquote><p>Quoted text.</p></blockquote>", source.Blocks[2].Html);
    }

    [TestMethod]
    [DataRow("missing", DisplayName = "Missing source text")]
    [DataRow("order", DisplayName = "Wrong paragraph order")]
    [DataRow("writer", DisplayName = "Missing source writer")]
    [DataRow("url", DisplayName = "Wrong source URL")]
    [DataRow("image", DisplayName = "Broken embedded image")]
    [DataRow("foreign-image", DisplayName = "Invented valid image URL")]
    [DataRow("link", DisplayName = "Invalid article link")]
    [DataRow("extra-text", DisplayName = "Invented article text")]
    public void ValidateCached_IncompleteOrWrongItem_RejectsCache(string change)
    {
        var source = ArticleSourceContent.Create(SourceHtml, SourceUrl);
        var item = source.RecoverFromSource();

        if (change == "missing")
            item["content_html"] = "<p>First fact.</p>";
        else if (change == "order")
            item["content_html"] = "<p>Second fact with a genuine... pause.</p><h2>Next section</h2><p>First fact.</p>";
        else if (change == "writer")
            item.Remove("authors");
        else if (change == "url")
            item["url"] = "https://wrong.test/report";
        else if (change == "foreign-image")
            item["content_html"] = item["content_html"]!.GetValue<string>() + "<img src='https://wrong.test/image.jpg'>";
        else if (change == "link")
            item["content_html"] = item["content_html"]!.GetValue<string>().Replace("https://source.test/facts", "javascript:void(0)");
        else if (change == "extra-text")
            item["content_html"] = item["content_html"]!.GetValue<string>() + "<p>Invented reporting.</p>";
        else
            item["content_html"] = item["content_html"]!.GetValue<string>() + "<img src=...>";

        Assert.ThrowsExactly<JsonException>(() => source.ValidateCached(item));
    }
}
