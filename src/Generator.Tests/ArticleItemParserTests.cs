using System.Text.Json;

namespace Generator.Tests;

[TestClass]
public sealed class ArticleItemParserTests
{
    [TestMethod]
    public void Parse_SingleItemFeedWrapper_PreservesArticle()
    {
        const string content = "<img src=\"https://source.test/preview.jpg\"><p>Full article reporting.</p><p>Final paragraph.</p>";
        var response = JsonSerializer.Serialize(new
        {
            version = "https://jsonfeed.org/version/1.1",
            title = "Publisher feed",
            home_page_url = "https://source.test/",
            items = new[]
            {
                new
                {
                    title = "Article headline",
                    date_published = "2026-12-08T20:28:00+00:00",
                    content_html = content,
                    image = "https://source.test/preview.jpg",
                    authors = new[] { new { name = "Article writer" } }
                }
            }
        });
        var sourceUrl = new Uri("https://source.test/article");

        var item = ArticleItemParser.Parse(response, sourceUrl);

        Assert.AreEqual("Article headline", item["title"]?.GetValue<string>());
        Assert.AreEqual("2026-12-08T20:28:00+00:00", item["date_published"]?.GetValue<string>());
        Assert.AreEqual(content, item["content_html"]?.GetValue<string>());
        Assert.AreEqual("https://source.test/preview.jpg", item["image"]?.GetValue<string>());
        Assert.AreEqual("Article writer", item["authors"]?[0]?["name"]?.GetValue<string>());
        Assert.AreEqual(sourceUrl.AbsoluteUri, item["id"]?.GetValue<string>());
        Assert.AreEqual(sourceUrl.AbsoluteUri, item["url"]?.GetValue<string>());
        Assert.AreEqual(sourceUrl.AbsoluteUri, item["external_url"]?.GetValue<string>());
        Assert.IsFalse(item.ContainsKey("items"));
        Assert.IsFalse(item.ContainsKey("version"));
    }

    [TestMethod]
    public void ParseWithFallbacks_SingleItemFeedWrapper_RepairsArticleMetadata()
    {
        const string response = """
            {"title":"Publisher feed","items":[{"content_html":"<p>Full article reporting.</p>"}]}
            """;
        const string html = """
            <article><h1>Source headline</h1><time datetime="2026-12-08T20:28:00Z"></time></article>
            """;

        var item = ArticleItemParser.ParseWithFallbacks(response, new Uri("https://source.test/article"), html);

        Assert.AreEqual("Source headline", item["title"]?.GetValue<string>());
        Assert.AreEqual("2026-12-08T20:28:00.0000000+00:00", item["date_published"]?.GetValue<string>());
        Assert.AreEqual("<p>Full article reporting.</p>", item["content_html"]?.GetValue<string>());
    }

    [TestMethod]
    [DataRow("<p><img src=... > ...</p>", "content_html requires readable article text.", DisplayName = "Wrapped placeholder content")]
    [DataRow("<div>Unclosed reporting", "content_html contains an unclosed HTML container.", DisplayName = "Wrapped truncated content")]
    [DataRow("<p>Reporting.</p><img src=...>", "Article images require actual HTTP or HTTPS source URLs.", DisplayName = "Wrapped invalid image")]
    public void Parse_WrappedInvalidContent_StillRejectsBody(string content, string expectedError)
    {
        var response = JsonSerializer.Serialize(new
        {
            items = new[] { new { title = "Article", date_published = "2026-12-08T20:28:00Z", content_html = content } }
        });

        var exception = Assert.ThrowsExactly<JsonException>(() => ArticleItemParser.Parse(response, new Uri("https://source.test/article")));

        Assert.AreEqual(expectedError, exception.Message);
    }

    [TestMethod]
    [DataRow("[]", DisplayName = "Empty items")]
    [DataRow("[{},{}]", DisplayName = "Multiple items")]
    [DataRow("[null]", DisplayName = "Null article")]
    [DataRow("{}", DisplayName = "Items object")]
    [DataRow("null", DisplayName = "Null items")]
    public void Parse_InvalidItemsWrapper_ThrowsJsonException(string items)
    {
        var response = "{\"items\":" + items + "}";

        var exception = Assert.ThrowsExactly<JsonException>(() => ArticleItemParser.Parse(response, new Uri("https://source.test/article")));

        Assert.AreEqual("Model response must contain exactly one article object in items.", exception.Message);
    }

    [TestMethod]
    [DataRow("<p><img src=... /></p>...", DisplayName = "Image placeholder")]
    [DataRow("<p>...</p>", DisplayName = "Punctuation only")]
    [DataRow("<script>Hidden article text</script>", DisplayName = "Script only")]
    [DataRow("<div>The council approved the", DisplayName = "Truncated container")]
    [DataRow("<section>The council approved the", DisplayName = "Truncated section")]
    public void Parse_UnreadableBody_ThrowsJsonException(string content)
    {
        var response = System.Text.Json.JsonSerializer.Serialize(new
        {
            title = "Article",
            date_published = "2026-12-06T12:00:00Z",
            content_html = content
        });

        Assert.ThrowsExactly<JsonException>(() => ArticleItemParser.Parse(
            response,
            new Uri("https://source.test/article")));
    }

    [TestMethod]
    public void Parse_InvalidEmbeddedImage_ThrowsJsonException()
    {
        const string response = """
            {
              "title": "Article",
              "date_published": "2026-12-06T12:00:00Z",
              "content_html": "<p><img src=...></p><p>The council approved the plan.</p>"
            }
            """;

        Assert.ThrowsExactly<JsonException>(() => ArticleItemParser.Parse(
            response,
            new Uri("https://source.test/article")));
    }

    [TestMethod]
    public void Parse_OptionalParagraphEndTag_AcceptsReadableBody()
    {
        const string response = """
            {
              "title": "Council decision",
              "date_published": "2026-12-06T12:00:00Z",
              "content_html": "<p>The council approved the plan."
            }
            """;

        var item = ArticleItemParser.Parse(response, new Uri("https://source.test/article"));

        Assert.AreEqual("<p>The council approved the plan.", item["content_html"]?.GetValue<string>());
    }

    [TestMethod]
    [DataRow("<img src=\"https://source.test/photo.jpg?a=1&amp;b=2\">", DisplayName = "Bare image")]
    [DataRow("<p><img src=\"https://source.test/photo.jpg?a=1&amp;b=2\"></p>", DisplayName = "Paragraph image")]
    [DataRow("<figure><img src=\"https://source.test/photo.jpg?a=1&amp;b=2\"><figcaption>Town hall.</figcaption></figure>", DisplayName = "Figure image")]
    public void Parse_EmbeddedPreview_PreservesImageAndRealEllipses(string image)
    {
        var content = image + "<p>\"We agreed... after debate,\" the mayor said.</p>";
        var response = JsonSerializer.Serialize(new
        {
            title = "Council decision",
            date_published = "2026-12-06T12:00:00Z",
            content_html = content
        });

        var item = ArticleItemParser.Parse(response, new Uri("https://source.test/article"));

        Assert.AreEqual("https://source.test/photo.jpg?a=1&b=2", item["image"]?.GetValue<string>());
        Assert.AreEqual(content, item["content_html"]?.GetValue<string>());
    }

    [TestMethod]
    public void Parse_ImageResponse_ForcesCanonicalUrlsAndPrependsPreview()
    {
        const string response = """
            ```json
            {
              "title": "Article title",
              "date_published": "2026-10-30T11:53:47Z",
              "id": "https://wrong.test/id",
              "url": "https://wrong.test/url",
              "external_url": "https://wrong.test/external",
              "authors": [{ "name": "Writer" }],
              "content_html": "<p>Full article body.</p>",
              "image": "https://source.test/preview.jpg"
            }
            ```
            """;
        var sourceUrl = new Uri("https://source.test/article");

        var item = ArticleItemParser.Parse(response, sourceUrl);

        Assert.AreEqual(sourceUrl.ToString(), item["id"]?.GetValue<string>());
        Assert.AreEqual(sourceUrl.ToString(), item["url"]?.GetValue<string>());
        Assert.AreEqual(
            sourceUrl.ToString(),
            item["external_url"]?.GetValue<string>());
        Assert.StartsWith(
            "<img src=\"https://source.test/preview.jpg\"",
            item["content_html"]?.GetValue<string>());
    }

    [TestMethod]
    public void Parse_AttachmentImage_UsesAttachmentAsPreview()
    {
        const string response = """
            {
              "title": "Article title",
              "date_published": "2026-10-30T11:53:47Z",
              "content_html": "<p>Full article body.</p>",
              "attachments": [
                {
                  "url": "https://source.test/audio.mp3",
                  "mime_type": "audio/mpeg"
                },
                {
                  "url": "https://source.test/preview.png",
                  "mime_type": "image/png"
                }
              ]
            }
            """;

        var item = ArticleItemParser.Parse(
            response,
            new Uri("https://source.test/article"));

        Assert.AreEqual(
            "https://source.test/preview.png",
            item["image"]?.GetValue<string>());
        Assert.StartsWith(
            "<img src=\"https://source.test/preview.png\"",
            item["content_html"]?.GetValue<string>());
    }

    [TestMethod]
    public void Parse_ObjectImage_UsesUrlAsPreview()
    {
        const string response = """
            {
              "title": "Article title",
              "date_published": "2026-10-30T11:53:47Z",
              "content_html": "<p>Full article body.</p>",
              "image": {
                "url": "https://source.test/preview.jpg",
                "alt": "Article preview"
              }
            }
            """;

        var item = ArticleItemParser.Parse(
            response,
            new Uri("https://source.test/article"));

        Assert.AreEqual(
            "https://source.test/preview.jpg",
            item["image"]?.GetValue<string>());
        Assert.StartsWith(
            "<img src=\"https://source.test/preview.jpg\"",
            item["content_html"]?.GetValue<string>());
    }

    [TestMethod]
    public void Parse_ImageAfterParagraph_MovesPreviewToContentStart()
    {
        const string response = """
            {
              "title": "Article title",
              "date_published": "2026-10-30T11:53:47Z",
              "content_html": "<p>Introduction</p><img src=\"https://source.test/preview.jpg\">",
              "image": "https://source.test/preview.jpg"
            }
            """;

        var item = ArticleItemParser.Parse(
            response,
            new Uri("https://source.test/article"));

        Assert.StartsWith(
            "<img src=\"https://source.test/preview.jpg\" alt=\"\"><p>",
            item["content_html"]?.GetValue<string>());
    }

    [TestMethod]
    public void Parse_InvalidPublishedDate_ThrowsJsonException()
    {
        const string response = """
            {
              "title": "Article title",
              "date_published": "sometime",
              "content_html": "<p>Body</p>"
            }
            """;

        var exception = Assert.ThrowsExactly<JsonException>(
            () => ArticleItemParser.Parse(
                response,
                new Uri("https://source.test/article")));

        StringAssert.Contains(exception.Message, "date_published");
    }

    [TestMethod]
    public void Parse_StringAuthor_ThrowsJsonException()
    {
        const string response = """
            {
              "title": "Article title",
              "date_published": "2026-10-30T11:53:47Z",
              "authors": ["Writer"],
              "content_html": "<p>Body</p>"
            }
            """;

        var exception = Assert.ThrowsExactly<JsonException>(
            () => ArticleItemParser.Parse(
                response,
                new Uri("https://source.test/article")));

        StringAssert.Contains(exception.Message, "Author 0 must be an object");
    }
}
