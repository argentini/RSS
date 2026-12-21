using System.Text.Json;
using System.Text.Json.Nodes;

namespace Generator.Tests;

[TestClass]
public sealed class JsonFeedFilesTests
{
    [TestMethod]
    public async Task WriteFeedAtomicAsync_InvalidFeed_PreservesDestination()
    {
        using var workspace = new TestWorkspace();
        var path = Path.Combine(workspace.Root, "feeds", "feed.json");
        const string existing = "existing destination bytes";
        File.WriteAllText(path, existing);
        var invalidItem = CreateItem("one");
        invalidItem["authors"] = new JsonArray("Writer");
        var feed = JsonFeedFiles.CreateFeed(
            workspace.CreateSettings(),
            [invalidItem]);

        var exception = await Assert.ThrowsExactlyAsync<JsonException>(
            () => JsonFeedFiles.WriteFeedAtomicAsync(
                path,
                feed,
                CancellationToken.None));

        StringAssert.Contains(exception.Message, "Author 0 must be an object");
        Assert.AreEqual(existing, File.ReadAllText(path));
        Assert.IsEmpty(Directory.GetFiles(Path.Combine(workspace.Root, "feeds"), "*.tmp"));
    }

    [TestMethod]
    public async Task WriteFeedAtomicAsync_MissingTitle_PreservesDestination()
    {
        using var workspace = new TestWorkspace();
        var path = Path.Combine(workspace.Root, "feeds", "feed.json");
        const string existing = "existing destination bytes";
        File.WriteAllText(path, existing);
        var feed = JsonFeedFiles.CreateFeed(
            workspace.CreateSettings(),
            [CreateItem("one")]);
        feed.Remove("title");

        var exception = await Assert.ThrowsExactlyAsync<JsonException>(
            () => JsonFeedFiles.WriteFeedAtomicAsync(
                path,
                feed,
                CancellationToken.None));

        StringAssert.Contains(exception.Message, "title requires");
        Assert.AreEqual(existing, File.ReadAllText(path));
        Assert.IsEmpty(Directory.GetFiles(Path.Combine(workspace.Root, "feeds"), "*.tmp"));
    }

    [TestMethod]
    public void Validate_DuplicateItemIdentifiers_ThrowsJsonException()
    {
        using var workspace = new TestWorkspace();
        var feed = JsonFeedFiles.CreateFeed(
            workspace.CreateSettings(),
            [CreateItem("same"), CreateItem("same")]);

        var exception = Assert.ThrowsExactly<JsonException>(
            () => JsonFeedValidator.Validate(feed));

        StringAssert.Contains(exception.Message, "duplicated");
    }

    [TestMethod]
    public void ValidateItem_MissingContent_ThrowsJsonException()
    {
        var item = CreateItem("one");
        item.Remove("content_html");

        var exception = Assert.ThrowsExactly<JsonException>(
            () => JsonFeedValidator.ValidateItem(item));

        StringAssert.Contains(exception.Message, "content_html or content_text");
    }

    [TestMethod]
    public void ValidateItem_MissingIdentifier_ThrowsJsonException()
    {
        var item = CreateItem("one");
        item.Remove("id");

        var exception = Assert.ThrowsExactly<JsonException>(
            () => JsonFeedValidator.ValidateItem(item));

        StringAssert.Contains(exception.Message, "id requires");
    }

    [TestMethod]
    public void ValidateItem_EmptyAuthorObject_ThrowsJsonException()
    {
        var item = CreateItem("one");
        item["authors"] = new JsonArray(new JsonObject());

        var exception = Assert.ThrowsExactly<JsonException>(
            () => JsonFeedValidator.ValidateItem(item));

        StringAssert.Contains(exception.Message, "requires name, url, or avatar");
    }

    [TestMethod]
    public void ValidateItem_AttachmentMissingMimeType_ThrowsJsonException()
    {
        var item = CreateItem("one");
        item["attachments"] = new JsonArray
        {
            new JsonObject
            {
                ["url"] = "https://source.test/image.jpg"
            }
        };

        var exception = Assert.ThrowsExactly<JsonException>(
            () => JsonFeedValidator.ValidateItem(item));

        StringAssert.Contains(exception.Message, "mime_type requires");
    }

    [TestMethod]
    public void ValidateItem_NonRfc3339Date_ThrowsJsonException()
    {
        var item = CreateItem("one");
        item["date_published"] = "October 30, 2026";

        var exception = Assert.ThrowsExactly<JsonException>(
            () => JsonFeedValidator.ValidateItem(item));

        StringAssert.Contains(exception.Message, "RFC 3339");
    }

    [TestMethod]
    public void ValidateItem_ObjectAuthor_AcceptsItem()
    {
        var item = CreateItem("one");

        JsonFeedValidator.ValidateItem(item);

        Assert.AreEqual(
            "Writer",
            item["authors"]?[0]?["name"]?.GetValue<string>());
    }

    [TestMethod]
    public async Task BuildFeed_LegacyImageObject_NormalizesUrlAndMergesItems()
    {
        using var workspace = new TestWorkspace();
        var path = Path.Combine(workspace.Root, "feeds", "feed.json");
        var settings = workspace.CreateSettings();
        var legacyItem = CreateItem("legacy");
        legacyItem["image"] = new JsonObject
        {
            ["url"] = "https://source.test/legacy.jpg",
            ["alt"] = "Legacy preview"
        };
        var priorFeed = JsonFeedFiles.CreateFeed(settings, [legacyItem]);
        await JsonFeedFiles.WriteAsync(
            path,
            priorFeed,
            CancellationToken.None);

        var result = JsonFeedFiles.BuildFeed(
            settings,
            [new HydratedArticle(CreateItem("fresh"), new Uri("https://source.test/fresh"))],
            path);

        Assert.IsTrue(result.Success, result.Message);
        Assert.AreEqual(2, result.ItemCount);
        var items = Assert.IsInstanceOfType<JsonArray>(result.Feed?["items"]);
        Assert.AreEqual(
            "https://source.test/fresh",
            items[0]?["id"]?.GetValue<string>());
        Assert.AreEqual(
            "https://source.test/legacy.jpg",
            items[1]?["image"]?.GetValue<string>());
    }

    [TestMethod]
    public async Task BuildFeed_CanonicalMapping_CoalescesFallbackAndRefillsPriorDepth()
    {
        using var workspace = new TestWorkspace();
        var settings = workspace.CreateSettings();
        var path = Path.Combine(workspace.Root, "feeds", "feed.json");
        var previous = JsonFeedFiles.CreateFeed(settings,
            [CreateItem("alias?gclid=old"), CreateItem("alias?utm_source=old"), CreateItem("prior")]);
        await JsonFeedFiles.WriteAsync(path, previous, CancellationToken.None);
        var fresh = new[]
        {
            new HydratedArticle(CreateItem("alias"), new Uri("https://source.test/alias?fbclid=fallback")),
            new HydratedArticle(CreateItem("canonical"), new Uri("https://source.test/alias?utm_medium=email")),
            new HydratedArticle(CreateItem("new"), new Uri("https://source.test/new"))
        };

        var result = JsonFeedFiles.BuildFeed(settings, fresh, path);

        Assert.IsTrue(result.Success, result.Message);
        var items = Assert.IsInstanceOfType<JsonArray>(result.Feed?["items"]);
        CollectionAssert.AreEqual(new[] { "https://source.test/canonical", "https://source.test/new", "https://source.test/prior" },
            items.Select(item => item?["url"]?.GetValue<string>()).ToArray());
        Assert.AreEqual("https://source.test/alias?gclid=old", items[0]?["id"]?.GetValue<string>());
    }

    [TestMethod]
    public async Task WriteFeedAtomicAsync_MissingFeedsDirectory_CreatesAndWritesFeed()
    {
        using var workspace = new TestWorkspace();
        var directory = Path.Combine(workspace.Root, "feeds");
        Directory.Delete(directory);
        var path = Path.Combine(directory, "feed.json");
        var feed = JsonFeedFiles.CreateFeed(workspace.CreateSettings(), [CreateItem("saved")]);

        await JsonFeedFiles.WriteFeedAtomicAsync(path, feed, CancellationToken.None);

        var written = JsonNode.Parse(await File.ReadAllTextAsync(path));
        Assert.AreEqual("https://source.test/saved", written?["items"]?[0]?["id"]?.GetValue<string>());
        Assert.AreEqual("https://feeds.test/feeds/feed.json", written?["feed_url"]?.GetValue<string>());
        Assert.IsEmpty(Directory.GetFiles(directory, "*.tmp"));
    }

    private static JsonObject CreateItem(string identifier)
    {
        var url = "https://source.test/" + identifier;
        return new JsonObject
        {
            ["id"] = url,
            ["url"] = url,
            ["content_html"] = "<p>Body</p>",
            ["authors"] = new JsonArray
            {
                new JsonObject
                {
                    ["name"] = "Writer"
                }
            }
        };
    }
}
