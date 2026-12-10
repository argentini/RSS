using System.Text.Json;
using System.Text.Json.Nodes;

namespace Generator.Tests;

[TestClass]
public sealed class ArticleMetadataTests
{
    [TestMethod]
    public void ApplySource_ValidModelReply_UsesKnownWriterAndSourceDates()
    {
        var item = new JsonObject { ["title"] = "Model title", ["date_published"] = "2026-12-01T00:00:00Z" };
        ArticleMetadata.ApplySource(item, """
            <meta property="article:published_time" content="2026-12-10T14:00:00Z">
            <meta property="article:modified_time" content="2026-12-10T15:00:00Z">
            <article><h1>Source title</h1><a class="byline" href="/writer">Ada Gray</a></article>
            """, Source);

        Assert.AreEqual("Source title", item["title"]!.GetValue<string>());
        Assert.AreEqual("2026-12-10T14:00:00.0000000+00:00", item["date_published"]!.GetValue<string>());
        Assert.AreEqual("2026-12-10T15:00:00.0000000+00:00", item["date_modified"]!.GetValue<string>());
        Assert.AreEqual("Ada Gray", item["authors"]![0]!["name"]!.GetValue<string>());
        Assert.AreEqual("https://appleinsider.com/writer", item["authors"]![0]!["url"]!.GetValue<string>());
    }

    [TestMethod]
    public void ReadSource_ReportingCredits_ExcludesEditorsAndLocations()
    {
        var item = ArticleMetadata.ReadSource("""
            <meta property="og:site_name" content="Publisher"><meta name="article:author" content="Daniel Trotta">
            <article><div data-testid="AuthorName">By Publisher</div>
            <p data-testid="SignOff">Reporting by Daniel Trotta in Carlsbad, California; editing by Donna Bryson</p></article>
            """, Source);

        Assert.HasCount(1, item["authors"]!.AsArray());
        Assert.AreEqual("Daniel Trotta", item["authors"]![0]!["name"]!.GetValue<string>());
    }

    private static readonly Uri Source = new("https://appleinsider.com/articles/26/12/09/report");

    [TestMethod]
    public void ParseWithFallbacks_EmptyDatetime_RecoversHeadlineDateAndStringTags()
    {
        const string html = """
            <title>Browser title</title><article>
            <h1>John Ternus meets the French astronaut who took an iPhone to space</h1>
            <time datetime="">Wed Dec 09 2026, 10:55 AM EST</time>
            </article>
            """;
        const string response = """
            {"title":null,"date_published":42,"tags":[{"name":"Apple"},"France",null,3,"iPhone"],
             "content_html":"<p>Reporting remains intact.</p>"}
            """;

        var item = ArticleItemParser.ParseWithFallbacks(response, Source, html);

        Assert.AreEqual("John Ternus meets the French astronaut who took an iPhone to space", item["title"]?.GetValue<string>());
        Assert.AreEqual("2026-12-09T10:55:00.0000000-05:00", item["date_published"]?.GetValue<string>());
        CollectionAssert.AreEqual(new[] { "France", "iPhone" }, item["tags"]?.AsArray().Select(tag => tag?.GetValue<string>()).ToArray());
        Assert.AreEqual("<p>Reporting remains intact.</p>", item["content_html"]?.GetValue<string>());
    }

    [TestMethod]
    [DataRow("<main><h1>Site heading</h1><article><h1>Article &amp; headline</h1></article></main>", "Article & headline", DisplayName = "Article headline first")]
    [DataRow("<h1> </h1>", "Social headline", DisplayName = "Blank headline uses social title")]
    [DataRow("", "Social headline", DisplayName = "Missing headline uses social title")]
    public void ParseWithFallbacks_HeadlineSources_PrefersArticleThenSocial(string html, string expected)
    {
        html += "<meta property='og:title' content='Social headline'><title>Browser title</title>";
        var item = ArticleItemParser.ParseWithFallbacks(Response(title: null), Source, html);

        Assert.AreEqual(expected, item["title"]?.GetValue<string>());
    }

    [TestMethod]
    [DataRow("<title>Browser &amp; title</title>", "Browser & title", DisplayName = "Browser title backup")]
    [DataRow("<meta name='generator:feed-title' content='Feed headline'>", "Feed headline", DisplayName = "Feed title backup")]
    public void ParseWithFallbacks_NoHeadline_UsesRemainingTitleSources(string html, string expected)
    {
        var item = ArticleItemParser.ParseWithFallbacks(Response(title: " "), Source, html);

        Assert.AreEqual(expected, item["title"]?.GetValue<string>());
    }

    [TestMethod]
    [DataRow("<meta property='article:published_time' content='2026-12-09T15:55:00Z'>", "2026-12-09T15:55:00.0000000+00:00", DisplayName = "Published metadata")]
    [DataRow("<time datetime='2026-12-09T10:55:00-05:00'>Updated display</time>", "2026-12-09T10:55:00.0000000-05:00", DisplayName = "Time attribute")]
    [DataRow("<time>Wed Dec 09 2026, 10:55 AM EST</time>", "2026-12-09T10:55:00.0000000-05:00", DisplayName = "Eastern standard time")]
    [DataRow("<time>Wed Jul 08 2026, 10:55 AM EDT</time>", "2026-07-08T10:55:00.0000000-04:00", DisplayName = "Eastern daylight time")]
    [DataRow("<time>Wed Dec 09 2026, 10:55 AM +02:00</time>", "2026-12-09T10:55:00.0000000+02:00", DisplayName = "Numeric offset")]
    [DataRow("<time itemprop='dateModified' datetime='2026-12-09T16:00:00Z'></time>", "2026-12-09T15:00:00.0000000+00:00", DisplayName = "Modified date ignored")]
    [DataRow("<time>Wed Dec 09 2026, 10:55 AM XYZ</time>", "2026-12-09T15:00:00.0000000+00:00", DisplayName = "Unknown timezone uses feed")]
    public void ParseWithFallbacks_PublishedSources_PrefersArticleOverFeed(string html, string expected)
    {
        html += "<meta name='generator:feed-published' content='2026-12-09T15:00:00Z'>";

        var item = ArticleItemParser.ParseWithFallbacks(Response(published: "not-a-date"), Source, html);

        Assert.AreEqual(expected, item["date_published"]?.GetValue<string>());
    }

    [TestMethod]
    [DataRow("<h1>Headline</h1>", DisplayName = "Missing date is rejected")]
    [DataRow("<time datetime='2026-12-09T15:55:00Z'></time>", DisplayName = "Missing title is rejected")]
    [DataRow("<h1>Headline</h1><time>2026-12-09</time>", DisplayName = "URL and date alone cannot supply time")]
    [DataRow("<h1>Headline</h1><time>Wed Dec 09 2026, 10:55 AM</time>", DisplayName = "Timezone cannot be guessed")]
    public void ParseWithFallbacks_InsufficientSource_RejectsItem(string html)
    {
        Assert.ThrowsExactly<JsonException>(() => ArticleItemParser.ParseWithFallbacks(
            Response(title: null, published: null), Source, html));
    }

    [TestMethod]
    public void ParseWithFallbacks_ValidModelFields_PreservesValues()
    {
        var response = Response();
        var html = "<h1>Conflicting headline</h1><time datetime='2026-12-09T00:00:00Z'></time>";

        var item = ArticleItemParser.ParseWithFallbacks(response, Source, html);

        Assert.AreEqual("Model headline", item["title"]?.GetValue<string>());
        Assert.AreEqual("2026-12-08T10:00:00Z", item["date_published"]?.GetValue<string>());
    }

    [TestMethod]
    [DataRow("{\"name\":\"Apple\"}", DisplayName = "Object tags omitted")]
    [DataRow("null", DisplayName = "Null tags omitted")]
    [DataRow("[1,null,{}]", DisplayName = "Invalid array entries dropped")]
    public void ParseWithFallbacks_InvalidOptionalTags_RecoversItem(string tags)
    {
        var response = JsonNode.Parse(Response())!.AsObject();
        response["tags"] = JsonNode.Parse(tags);

        var item = ArticleItemParser.ParseWithFallbacks(response.ToJsonString(), Source, "");

        Assert.IsTrue(item["tags"] is null || item["tags"]?.AsArray().Count == 0);
        Assert.AreEqual("<p>Reporting remains intact.</p>", item["content_html"]?.GetValue<string>());
    }

    [TestMethod]
    public void ParseWithFallbacks_InvalidBody_StillRejectsItem()
    {
        var response = "{\"content_html\":\"<div>Unclosed article body\"}";
        var html = "<h1>Headline</h1><time datetime='2026-12-09T15:55:00Z'></time>";

        Assert.ThrowsExactly<JsonException>(() => ArticleItemParser.ParseWithFallbacks(response, Source, html));
    }

    [TestMethod]
    public void IncludeFeed_CleanedSavedHtml_PreservesEscapedBackups()
    {
        var html = ArticleMetadata.IncludeFeed("<article><p>Reporting.</p></article>", new FeedArticle(
            Source, "R&D <report> \"quoted\"", new DateTimeOffset(2026, 12, 9, 15, 55, 0, TimeSpan.Zero)));

        var item = ArticleItemParser.ParseWithFallbacks(Response(title: null, published: null),
            Source, HtmlPromptContent.Prepare(html));

        Assert.AreEqual("R&D <report> \"quoted\"", item["title"]?.GetValue<string>());
        Assert.AreEqual("2026-12-09T15:55:00.0000000+00:00", item["date_published"]?.GetValue<string>());
    }

    private static string Response(string? title = "Model headline", string? published = "2026-12-08T10:00:00Z") =>
        JsonSerializer.Serialize(new { title, date_published = published, content_html = "<p>Reporting remains intact.</p>" });
}
