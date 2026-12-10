namespace Generator.Tests;

[TestClass]
public sealed class HtmlPromptContentTests
{
    [TestMethod]
    public void Prepare_GalleryAccessibilityMarkup_KeepsImageAndOneCaption()
    {
        var clean = HtmlPromptContent.Prepare("""
            <article><div data-testid="primary-gallery">
            <div aria-hidden="true"><img src="/lead.jpg" alt="Lead photo"></div>
            <div style="clip:rect(0px, 0px, 0px, 0px);position:absolute">Duplicate caption</div>
            <div class="primary-gallery-module__caption__hash"><b class="primary-gallery-module__pagination__hash">1/3</b>
            Real photo caption.<a class="collapsible-caption-module__license__hash" href="/license">License action</a></div>
            </div><p>Article reporting.<span style="clip-path:inset(50%)">Hidden link label</span></p>
            <div class="license-content-button-module__button">Buy rights</div></article>
            """, new Uri("https://source.test/story"));

        Assert.Contains("<figure", clean);
        Assert.Contains("<figcaption", clean);
        Assert.Contains("src=\"https://source.test/lead.jpg\"", clean);
        Assert.Contains("Real photo caption.", clean);
        Assert.Contains("Article reporting.", clean);
        Assert.DoesNotContain("Duplicate caption", clean);
        Assert.DoesNotContain("Hidden link label", clean);
        Assert.DoesNotContain("License action", clean);
        Assert.DoesNotContain("Buy rights", clean);
        Assert.DoesNotContain("1/3", clean);
    }

    [TestMethod]
    public void Prepare_ArticleNoiseAndRelativeLinks_KeepsReportingAndCaptions()
    {
        const string html = """
            <article><h1>Report</h1><a class="byline" href="/writers/ada">Ada Gray</a>
            <p style="color:red" onclick="bad()">Real <a href="source.test/facts">facts</a>.</p>
            <figure><img data-src="/photo.jpg" alt="Photo"><figcaption>Real caption.</figcaption></figure>
            <div class="read-next-module__container">Related story</div>
            <p data-testid="promo-box">Signup prompt</p><div class="context-widget-module__container">Share prices</div>
            <span aria-hidden="true">Hidden label</span></article>
            """;
        var clean = HtmlPromptContent.Prepare(html, new Uri("https://source.test/report"));

        Assert.Contains("Real <a href=\"https://source.test/facts\">facts</a>.", clean);
        Assert.Contains("<figcaption>Real caption.</figcaption>", clean);
        Assert.Contains("src=\"https://source.test/photo.jpg\"", clean);
        Assert.Contains("Ada Gray", clean);
        Assert.DoesNotContain("Signup prompt", clean);
        Assert.DoesNotContain("Related story", clean);
        Assert.DoesNotContain("Share prices", clean);
        Assert.DoesNotContain("Hidden label", clean);
        Assert.DoesNotContain("onclick", clean);
        Assert.DoesNotContain("style=", clean);
    }

    [TestMethod]
    public void Prepare_LargeMarkupCard_PrefersReportingText()
    {
        var html = "<article><img alt='" + new string('x', 1000) + "'>Card</article>" +
            "<article><h1>Report</h1><p>Actual reporting with enough readable text.</p></article>";
        var clean = HtmlPromptContent.Prepare(html);

        Assert.Contains("Actual reporting", clean);
        Assert.DoesNotContain("Card", clean);
    }

    [TestMethod]
    public void Prepare_ScriptsAndStyles_RemovesNodesAndContent()
    {
        const string html = """
            <article>
                <p>Useful body.</p>
                <script>script marker</script>
                <style>.style-marker { color: red; }</style>
            </article>
            """;

        var prepared = HtmlPromptContent.Prepare(html);

        StringAssert.Contains(prepared, "Useful body.");
        Assert.IsFalse(prepared.Contains("script marker", StringComparison.Ordinal));
        Assert.IsFalse(prepared.Contains("style-marker", StringComparison.Ordinal));
        AssertElementsRemoved(prepared, "script", "style");
    }

    [TestMethod]
    public void Prepare_CommentsNoscriptAndTemplates_RemovesNodesAndContent()
    {
        const string html = """
            <article>
                <p>Useful body.</p>
                <!-- comment marker -->
                <noscript>noscript marker</noscript>
                <template><p>template marker</p></template>
            </article>
            """;

        var prepared = HtmlPromptContent.Prepare(html);

        StringAssert.Contains(prepared, "Useful body.");
        Assert.IsFalse(prepared.Contains("comment marker", StringComparison.Ordinal));
        Assert.IsFalse(prepared.Contains("noscript marker", StringComparison.Ordinal));
        Assert.IsFalse(prepared.Contains("template marker", StringComparison.Ordinal));
        Assert.IsFalse(prepared.Contains("<!--", StringComparison.Ordinal));
        AssertElementsRemoved(prepared, "noscript", "template");
    }

    [TestMethod]
    public void Prepare_LayoutNoise_RemovesSemanticRoleAndSidebarNodes()
    {
        const string html = """
            <article>
                <p>Useful body.</p>
                <nav>nav marker</nav>
                <aside>aside marker</aside>
                <footer>footer marker</footer>
                <dialog>dialog marker</dialog>
                <section role="navigation">role navigation marker</section>
                <section role="complementary">role sidebar marker</section>
                <section role="contentinfo">role footer marker</section>
                <section role="alertdialog">role dialog marker</section>
                <section class="right-sidebar">class sidebar marker</section>
                <section id="article-sidebar">id sidebar marker</section>
            </article>
            """;

        var prepared = HtmlPromptContent.Prepare(html);

        StringAssert.Contains(prepared, "Useful body.");
        Assert.IsFalse(prepared.Contains("marker", StringComparison.Ordinal));
        AssertElementsRemoved(prepared, "nav", "aside", "footer", "dialog", "section");
    }

    [TestMethod]
    public void Prepare_FormsAndControls_RemovesInteractiveNodes()
    {
        const string html = """
            <article>
                <p>Useful body.</p>
                <form><label>form marker<input value="form value"></label></form>
                <input type="hidden" value="hidden marker">
                <input value="input marker">
                <select><option>select marker</option></select>
                <textarea>textarea marker</textarea>
                <button>button marker</button>
            </article>
            """;

        var prepared = HtmlPromptContent.Prepare(html);

        StringAssert.Contains(prepared, "Useful body.");
        Assert.IsFalse(prepared.Contains("marker", StringComparison.Ordinal));
        Assert.IsFalse(prepared.Contains("form value", StringComparison.Ordinal));
        AssertElementsRemoved(
            prepared,
            "form",
            "input",
            "select",
            "textarea",
            "button");
    }

    [TestMethod]
    public void Prepare_EmbeddedNodes_RemovesNodesAndContent()
    {
        const string html = """
            <article>
                <p>Useful body.</p>
                <iframe>iframe marker</iframe>
                <canvas>canvas marker</canvas>
                <svg><text>svg marker</text></svg>
                <object><p>object marker</p></object>
                <embed src="embed-marker">
            </article>
            """;

        var prepared = HtmlPromptContent.Prepare(html);

        StringAssert.Contains(prepared, "Useful body.");
        Assert.IsFalse(prepared.Contains("marker", StringComparison.Ordinal));
        AssertElementsRemoved(
            prepared,
            "iframe",
            "canvas",
            "svg",
            "object",
            "embed");
    }

    [TestMethod]
    public void Prepare_ArticlesAndPageNoise_KeepsLargestArticleAndMetadata()
    {
        const string html = """
            <html>
            <head>
                <title>Useful story</title>
                <meta property="og:image" content="https://source.test/image.jpg">
                <script>largePageCode()</script>
            </head>
            <body>
                <article><p>Short card.</p></article>
                <article>
                    <h1>Useful story</h1>
                    <img src="https://source.test/image.jpg">
                    <p>Complete meaningful article body.</p>
                    <aside>Unrelated story.</aside>
                    <script>largeArticleCode()</script>
                </article>
            </body>
            </html>
            """;

        var prepared = HtmlPromptContent.Prepare(html);

        StringAssert.Contains(prepared, "<title>Useful story</title>");
        StringAssert.Contains(prepared, "property=\"og:image\"");
        StringAssert.Contains(prepared, "Complete meaningful article body.");
        Assert.IsFalse(prepared.Contains("Short card.", StringComparison.Ordinal));
        Assert.IsFalse(prepared.Contains("Unrelated story.", StringComparison.Ordinal));
        Assert.IsFalse(prepared.Contains("largePageCode", StringComparison.Ordinal));
        Assert.IsFalse(prepared.Contains("largeArticleCode", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Prepare_PageWithoutArticle_KeepsLargestMainElement()
    {
        const string html = """
            <html><head><title>Main story</title></head><body>
            <main><h1>Main story</h1><p>Full body.</p></main>
            <script>pageCode()</script>
            </body></html>
            """;

        var prepared = HtmlPromptContent.Prepare(html);

        StringAssert.Contains(prepared, "<main>");
        StringAssert.Contains(prepared, "Full body.");
        Assert.IsFalse(prepared.Contains("pageCode", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Prepare_MalformedArticle_KeepsUsefulContent()
    {
        const string html = """
            <article><h1>Useful title<p>Useful body<script>script marker
            """;

        var prepared = HtmlPromptContent.Prepare(html);

        StringAssert.Contains(prepared, "Useful title");
        StringAssert.Contains(prepared, "Useful body");
        Assert.IsFalse(prepared.Contains("script marker", StringComparison.Ordinal));
    }

    [TestMethod]
    public void Prepare_EmptyBody_ThrowsInvalidOperationException()
    {
        const string html = """
            <html>
            <head><title>Source</title></head>
            <body><script>pageCode()</script></body>
            </html>
            """;

        var exception = Assert.ThrowsExactly<InvalidOperationException>(
            () => HtmlPromptContent.Prepare(html));

        StringAssert.Contains(exception.Message, "no visible content");
    }

    private static void AssertElementsRemoved(string html, params string[] names)
    {
        for (var index = 0; index < names.Length; index++)
            Assert.IsFalse(
                html.Contains(
                    "<" + names[index],
                    StringComparison.OrdinalIgnoreCase),
                names[index] + " node remains.");
    }
}
