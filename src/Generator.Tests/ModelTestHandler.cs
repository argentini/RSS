using System.Net;
using System.Text;
using System.Text.Json;

namespace Generator.Tests;

internal sealed class ModelTestHandler(params string[] responses) : HttpMessageHandler
{
    internal List<string> Requests { get; } = [];
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
        Assert.IsLessThan(responses.Length + 1, Requests.Count);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(responses[Requests.Count - 1], Encoding.UTF8, "text/event-stream")
        };
    }

    internal static string Event(string value, string property = "content") => "data: " + JsonSerializer.Serialize(new
    {
        choices = new[] { new { delta = new Dictionary<string, string> { [property] = value } } }
    }) + "\n\n";

    internal static string Finish(string reason) => "data: " + JsonSerializer.Serialize(new
    {
        choices = new[] { new { delta = new { }, finish_reason = reason } }
    }) + "\n\n";

    internal static string Complete(string value) => Event(value) + Finish("stop") + "data: [DONE]\n\n";
    internal static GeneratorSettings Settings(bool schema = false, bool caveman = true) => new()
    {
        BaseUrl = new Uri("http://127.0.0.1:1235/"), Model = "test-model", TimeoutMinutes = 1,
        Schedule = [], UseArticleSchema = schema, UseCavemanPrompt = caveman
    };
}
