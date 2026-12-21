using System.Net;
using System.Text;

namespace Generator.Tests;

[TestClass]
public sealed class WebFeedClientTests
{
    [TestMethod]
    public async Task ResolveAsync_GoogleWrapper_DecodesSourceUrl()
    {
        const string articleId = "encoded-article-id";
        const string html = """
            <html><body><div
              data-n-a-id="encoded-article-id"
              data-n-a-ts="1793396105"
              data-n-a-sg="signed-value"></div></body></html>
            """;
        const string batchResponse = """
            )]}'

            [["wrb.fr","Fbv4je","[\"garturlres\",\"https://source.test/article\"]",null,null,null,"generic"]]
            """;
        var clock = new FixedTimeProvider(DateTimeOffset.UnixEpoch);
        using var requests = new RemoteRequestPolicy(clock);
        var handler = new SequencedHandler(
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<rss />") },
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(html)
            },
            new HttpResponseMessage(HttpStatusCode.TooManyRequests),
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(batchResponse)
            });
        using var httpClient = new HttpClient(handler);
        var client = new WebFeedClient(httpClient, requests);

        var feed = await client.DownloadAsync(new Uri("https://news.google.com/rss"), CancellationToken.None);
        var resolved = await client.ResolveAsync(
            new Uri(
                "https://news.google.com/rss/articles/" + articleId),
            CancellationToken.None);

        Assert.AreEqual("<rss />", feed);
        Assert.AreEqual("https://source.test/article", resolved.ToString());
        CollectionAssert.AreEqual(new[] { HttpMethod.Get, HttpMethod.Get, HttpMethod.Post, HttpMethod.Post },
            handler.Requests.Select(request => request.Method).ToArray());
        StringAssert.Contains(handler.Requests[2].Body, "Fbv4je");
        StringAssert.Contains(handler.Requests[2].Body, articleId);
        Assert.AreEqual(handler.Requests[2], handler.Requests[3]);
        CollectionAssert.AreEqual(new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30) },
            clock.Delays);
    }

    [TestMethod]
    public async Task ResolveAsync_HttpRedirect_ReturnsFinalRequestUrl()
    {
        var finalUrl = new Uri("https://source.test/final-article");
        var handler = new SequencedHandler(
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = new HttpRequestMessage(
                    HttpMethod.Get,
                    finalUrl),
                Content = new StringContent("")
            });
        using var httpClient = new HttpClient(handler);
        using var requests = new RemoteRequestPolicy(new FixedTimeProvider(DateTimeOffset.UnixEpoch));
        var client = new WebFeedClient(httpClient, requests);

        var resolved = await client.ResolveAsync(
            new Uri("https://redirect.test/article"),
            CancellationToken.None);

        Assert.AreEqual(finalUrl, resolved);
        Assert.HasCount(1, handler.Requests);
    }

    private sealed class SequencedHandler(
        params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        private int _index;

        public List<CapturedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? ""
                : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri,
                body));
            var response = responses[_index++];
            response.RequestMessage ??= request;
            return response;
        }
    }

    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri? Url,
        string Body);
}
