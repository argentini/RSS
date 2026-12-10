using System.Text.Json;

namespace Generator.Tests;

[TestClass]
public sealed class ArticleStructuredMetadataTests
{
    [TestMethod]
    public void Create_StructuredArticleGraph_PreservesPrimaryMetadataBeforeScriptRemoval()
    {
        var source = ArticleSourceContent.Create("""
            <script type="application/ld+json">{"@graph":[
              {"@type":"NewsArticle","headline":"Related report","url":"https://source.test/related","datePublished":"2026-12-01T00:00:00Z"},
              {"@type":["Thing","NewsArticle"],"headline":"Primary report","mainEntityOfPage":"https://source.test/report",
               "datePublished":"2026-12-10T14:00:00Z","dateModified":"2026-12-10T15:00:00Z",
               "author":[{"@id":"#writer"}],"image":{"contentUrl":"/lead.jpg"}},
              {"@id":"#writer","@type":"Person","name":"Mira Lopez","url":"/writers/mira","image":"/mira.jpg"}
            ]}</script>
            <article><h1>Primary report</h1><section itemprop="articleBody"><p>Written reporting.</p></section></article>
            """, ArticleSourceContentTests.SourceUrl);
        var item = source.RecoverFromSource();

        Assert.DoesNotContain("<script", source.Html);
        Assert.AreEqual("Primary report", item["title"]!.GetValue<string>());
        Assert.AreEqual("2026-12-10T14:00:00.0000000+00:00", item["date_published"]!.GetValue<string>());
        Assert.AreEqual("2026-12-10T15:00:00.0000000+00:00", item["date_modified"]!.GetValue<string>());
        Assert.AreEqual("Mira Lopez", item["authors"]![0]!["name"]!.GetValue<string>());
        Assert.AreEqual("https://source.test/writers/mira", item["authors"]![0]!["url"]!.GetValue<string>());
        Assert.AreEqual("https://source.test/lead.jpg", item["image"]!.GetValue<string>());
        source.ValidateCached(item);
    }

    [TestMethod]
    [DataRow("{", DisplayName = "Malformed structured data")]
    [DataRow("{\"@type\":\"Product\",\"name\":\"Product name\",\"datePublished\":\"2026-12-10T14:00:00Z\"}", DisplayName = "Non-article structured data")]
    [DataRow("{\"@type\":\"Article\",\"datePublished\":\"2026-12-10\"}", DisplayName = "Date lacks source timezone")]
    public void Create_UnusableStructuredData_KeepsReportingWithoutInventingDates(string data)
    {
        var source = ArticleSourceContent.Create("<script type='application/ld+json'>" + data + "</script>" +
            "<article><h1>Report</h1><section itemprop='articleBody'><p>Reporting remains intact.</p></section></article>",
            ArticleSourceContentTests.SourceUrl);

        Assert.Contains("Reporting remains intact.", source.Html);
        Assert.IsFalse(source.Metadata.ContainsKey("date_published"));
        Assert.ThrowsExactly<JsonException>(() => source.RecoverFromSource());
    }

    [TestMethod]
    public void Create_StandardAuthorAndDateMetadata_WorksWithoutPublisherLabels()
    {
        var source = ArticleSourceContent.Create("""
            <meta itemprop="datePublished" content="2026-12-10T14:00:00Z"><meta name="author" content="Mira Lopez">
            <article><h1>Report</h1><section data-component="StoryContent"><p>Reporting remains intact.</p></section></article>
            """, ArticleSourceContentTests.SourceUrl);
        var item = source.RecoverFromSource();

        Assert.AreEqual("Mira Lopez", item["authors"]![0]!["name"]!.GetValue<string>());
        Assert.AreEqual("2026-12-10T14:00:00.0000000+00:00", item["date_published"]!.GetValue<string>());
    }

    [TestMethod]
    public void Create_BrokenOptionalAuthorMetadata_UsesRemainingSourceEvidence()
    {
        var source = ArticleSourceContent.Create("""
            <meta name="generator:article-authors" content="{"><meta name="author" content="Mira Lopez">
            <meta itemprop="datePublished" content="2026-12-10T14:00:00Z">
            <article><h1>Report</h1><section itemprop="articleBody"><p>Reporting remains intact.</p></section></article>
            """, ArticleSourceContentTests.SourceUrl);
        var item = source.RecoverFromSource();

        Assert.AreEqual("Mira Lopez", item["authors"]![0]!["name"]!.GetValue<string>());
        Assert.Contains("Reporting remains intact.", item["content_html"]!.GetValue<string>());
    }
}
