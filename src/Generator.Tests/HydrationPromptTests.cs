namespace Generator.Tests;

[TestClass]
public sealed class HydrationPromptTests
{
    [TestMethod]
    public void Create_RequestsObjectAuthors()
    {
        var prompt = HydrationPrompt.Create("<article>Body</article>");

        StringAssert.Contains(prompt, "Represent every author as an object");
        StringAssert.Contains(prompt, "article byline and reporting credits");
        StringAssert.Contains(prompt, "values present in the source");
    }

    [TestMethod]
    public void Create_RequestsFullArticleWithoutStaticExamples()
    {
        const string html = "<article><p>A council decision.</p></article>";

        var prompt = HydrationPrompt.Create(html);

        Assert.Contains("Preserve every", prompt);
        Assert.Contains("Do not summarize", prompt);
        Assert.Contains("actual full image URL", prompt);
        Assert.Contains("never return content_html", prompt);
        Assert.Contains("block_ids", prompt);
        Assert.Contains(html, prompt);
        Assert.DoesNotContain("sample RSS item", prompt);
    }

    [TestMethod]
    public void Create_OmitsApplicationOwnedUrlFields()
    {
        var prompt = HydrationPrompt.Create("<article>Body</article>");

        Assert.DoesNotContain("\"id\":", prompt);
        Assert.DoesNotContain("\"url\":", prompt);
        Assert.DoesNotContain("\"external_url\":", prompt);
        Assert.DoesNotContain("article URLs should be replaced", prompt);
    }
}
