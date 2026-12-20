using System.Text.Json;

namespace Generator.Tests;

[TestClass]
public sealed class HtmlSemanticsTests
{
    [TestMethod]
    public void RecoverFromSource_SummaryAndAuthorContact_UsesTheirMeaningAndStructure()
    {
        const string summary = "The council approved expanded access to public libraries and funded additional staff, setting out the implementation timetable in its published decision. ";
        var source = ArticleSourceContent.Create("<meta property='article:published_time' content='2026-12-10T14:00:00Z'>" +
            "<article><h1>Library decision</h1><a rel='author'>Mira Lopez</a><section itemprop='articleBody'>" +
            "<div data-component='ContextWidget'><ul data-component='AbstractSummary'><li>" + summary +
            "</li><li>" + summary + "</li></ul></div><p>Full reporting follows the summary.</p>" +
            "<div data-component='AuthorBiography'><address><a rel='author'>Mira Lopez</a><p>Writer profile. " +
            summary + summary + "</p></address></div></section></article>", ArticleSourceContentTests.SourceUrl);
        var item = source.RecoverFromSource();

        Assert.Contains("<ul>", item["content_html"]!.GetValue<string>());
        Assert.Contains(summary, item["content_html"]!.GetValue<string>());
        Assert.DoesNotContain("Writer profile", item["content_html"]!.GetValue<string>());
        Assert.AreEqual("Mira Lopez", item["authors"]![0]!["name"]!.GetValue<string>());
        source.ValidateCached(item);
    }

    [TestMethod]
    public void ParseSelection_UnrelatedSiteHeader_UsesModelFieldsFromArticleContext()
    {
        var source = ArticleSourceContent.Create("""
            <html><body><header><h1>Publisher brand</h1><time datetime="2020-01-01T00:00:00Z">Company anniversary</time></header>
            <section data-component="EditorialText"><h2>Actual report</h2><p>Primary reporting.</p></section>
            <div class="x9">Published December 10, 2026 at 14:00 UTC</div></body></html>
            """, ArticleSourceContentTests.SourceUrl);
        var item = source.ParseSelection("""
            {"block_ids":[0,1],"title":"Actual report","date_published":"2026-12-10T14:00:00Z"}
            """);

        Assert.IsFalse(source.Metadata.ContainsKey("title"));
        Assert.IsFalse(source.Metadata.ContainsKey("date_published"));
        Assert.Contains("Published December 10, 2026 at 14:00 UTC", source.CreatePromptHtml());
        Assert.AreEqual("Actual report", item["title"]!.GetValue<string>());
        Assert.AreEqual("2026-12-10T14:00:00Z", item["date_published"]!.GetValue<string>());
        Assert.ThrowsExactly<JsonException>(() => source.RecoverFromSource());
    }

    internal const string AmbiguousHtml = """
        <article><h1>Unfamiliar layout</h1><time datetime="2026-12-10T14:00:00Z"></time>
        <section class="q7"><p>Opening reporting states the decision.</p>
        <p>Closing reporting gives the result.</p><p><a href="/updates">Join our updates</a></p></section></article>
        """;

    [TestMethod]
    public void ParseSelection_UnknownLayout_UsesContextAndAllowsAuxiliaryExclusion()
    {
        var source = ArticleSourceContent.Create(AmbiguousHtml, ArticleSourceContentTests.SourceUrl);
        var item = source.ParseSelection("{\"block_ids\":[0,1]}");

        Assert.HasCount(3, source.Blocks);
        Assert.IsFalse(source.HasArticleBody);
        Assert.Contains("Unfamiliar layout", source.Blocks[0].Context);
        Assert.Contains("Opening reporting states the decision.", item["content_html"]!.GetValue<string>());
        Assert.Contains("Closing reporting gives the result.", item["content_html"]!.GetValue<string>());
        Assert.DoesNotContain("Join our updates", item["content_html"]!.GetValue<string>());
        source.ValidateCached(item);
        var reloaded = ArticleSourceContent.Create(AmbiguousHtml, ArticleSourceContentTests.SourceUrl);
        reloaded.ValidateCached(item, [0, 1]);
        Assert.ThrowsExactly<JsonException>(() => reloaded.ValidateCached(item, [0]));
        Assert.ThrowsExactly<JsonException>(() => source.ParseSelection("{\"block_ids\":[2]}"));
    }

    [TestMethod]
    public void Create_OpaqueContainers_FindsDenseReportingRatherThanLinkDirectory()
    {
        const string prose = "The committee examined the evidence and published a detailed account of its findings, including the reasons for the decision. ";
        var html = "<article><h1>Report</h1><div class='x1'><a href='/directory'>" + new string('x', 800) +
            "</a></div><section class='r8'><p>" + prose + "</p><p>" + prose + "</p><p>" + prose + "</p></section></article>";
        var source = ArticleSourceContent.Create(html, ArticleSourceContentTests.SourceUrl);

        Assert.HasCount(3, source.Blocks);
        Assert.IsTrue(source.Blocks.All(block => block.Required));
        Assert.IsFalse(source.HasArticleBody);
        Assert.IsTrue(source.Blocks.All(block => block.Text.Contains("committee", StringComparison.Ordinal)));
        Assert.ThrowsExactly<JsonException>(() => source.RecoverFromSource());
    }

    [TestMethod]
    public void RecoverFromSource_UnseenSemanticLabels_UsesEditorialRegionAndCaption()
    {
        var html = """
            <meta property="article:published_time" content="2026-12-10T14:00:00Z">
            <article><h1>New publisher</h1><span itemprop="author"><span itemprop="name">Mira Lopez</span></span>
            <section data-component="EditorialText"><p>Opening reporting.</p>
            <div data-component="MediaCollection"><img src="/photo.jpg"><span data-component="PhotoCaption">A source caption.</span></div>
            <p>Closing reporting.</p></section></article>
            """;
        var source = ArticleSourceContent.Create(html, ArticleSourceContentTests.SourceUrl);
        var item = source.RecoverFromSource();

        Assert.AreEqual("Mira Lopez", item["authors"]![0]!["name"]!.GetValue<string>());
        Assert.Contains("<figcaption", item["content_html"]!.GetValue<string>());
        Assert.Contains("A source caption.", item["content_html"]!.GetValue<string>());
        Assert.AreEqual("https://source.test/photo.jpg", item["image"]!.GetValue<string>());
        source.ValidateCached(item);
    }

    [TestMethod]
    public void Prepare_SubjectResemblesBoilerplate_KeepsSubstantiveReportingForModel()
    {
        const string reporting = "Publishers described how paid newsletters changed their businesses. " +
            "The report examines subscription revenue, writer pay and reader choices. " +
            "Independent sources disagreed about whether the model can sustain a newsroom. " +
            "The study includes financial figures and interviews with working editors.";
        var clean = HtmlPromptContent.Prepare("<article><h1>Newsletter economics</h1><p class='newsletter-analysis'>" + reporting + "</p></article>");

        Assert.Contains(reporting, clean);
    }

    [TestMethod]
    [DataRow("<p>Copyright © 2026 City Archive. All rights reserved. The library challenged that claim.</p>",
        DisplayName = "Reporting continues after a rights claim")]
    [DataRow("<blockquote><p>Copyright © 2026 City Archive. All rights reserved.</p></blockquote>",
        DisplayName = "Notice quoted in a blockquote")]
    [DataRow("<p><q>Copyright © 2026 City Archive. All rights reserved.</q></p>",
        DisplayName = "Notice quoted inline")]
    public void Prepare_CopyrightInEditorialContext_KeepsText(string reporting)
    {
        var clean = HtmlPromptContent.Prepare("<article><h1>Archive access</h1>" + reporting + "</article>");

        Assert.Contains(reporting, clean);
    }
}
