using System.Text.Json;

namespace Generator.Tests;

[TestClass]
public sealed class LMStudioClientTests
{
    [TestMethod]
    [DataRow(127, false, DisplayName = "Below repeat limit")]
    [DataRow(128, false, DisplayName = "At repeat limit")]
    [DataRow(129, true, DisplayName = "Above repeat limit")]
    public async Task CompleteAsync_RepeatedCharactersAcrossChunks_EnforcesLimit(int count, bool rejects)
    {
        var handler = new ModelTestHandler(ModelTestHandler.Event(new string('\u200c', 64)) +
            ModelTestHandler.Event(new string('\u200c', count - 64)) + ModelTestHandler.Finish("stop"));
        using var http = new HttpClient(handler) { BaseAddress = ModelTestHandler.Settings().BaseUrl };
        var client = new LMStudioClient(http, ModelTestHandler.Settings());

        if (rejects)
        {
            var error = await Assert.ThrowsExactlyAsync<ModelResponseException>(() =>
                client.CompleteAsync("system", "prompt", null, CancellationToken.None));
            Assert.AreEqual("repetition", error.FinishReason);
            Assert.AreEqual(count, error.Response.Length);
        }
        else
            Assert.AreEqual(new string('\u200c', count), await client.CompleteAsync("system", "prompt", null, CancellationToken.None));
    }

    [TestMethod]
    [DataRow("length", DisplayName = "Token limit")]
    [DataRow("content_filter", DisplayName = "Filtered content")]
    public async Task CompleteAsync_UnsuccessfulFinish_PreservesPartialReply(string reason)
    {
        var handler = new ModelTestHandler(ModelTestHandler.Event("{\"block_ids\":[") + ModelTestHandler.Finish(reason));
        using var http = new HttpClient(handler) { BaseAddress = ModelTestHandler.Settings().BaseUrl };
        var error = await Assert.ThrowsExactlyAsync<ModelResponseException>(() =>
            new LMStudioClient(http, ModelTestHandler.Settings()).CompleteAsync("system", "prompt", null, CancellationToken.None));

        Assert.AreEqual(reason, error.FinishReason);
        Assert.AreEqual("{\"block_ids\":[", error.Response);
    }

    [TestMethod]
    public async Task CompleteAsync_EofWithoutTerminalEvent_RejectsCompleteLookingJson()
    {
        var handler = new ModelTestHandler(ModelTestHandler.Event("{\"block_ids\":[0]}"));
        using var http = new HttpClient(handler) { BaseAddress = ModelTestHandler.Settings().BaseUrl };
        var error = await Assert.ThrowsExactlyAsync<ModelResponseException>(() =>
            new LMStudioClient(http, ModelTestHandler.Settings()).CompleteAsync("system", "prompt", null, CancellationToken.None));
        Assert.AreEqual("eof", error.FinishReason);
    }

    [TestMethod]
    [DataRow("reasoning", "done", DisplayName = "Reasoning is not article content")]
    [DataRow("refusal", "refusal", DisplayName = "Refusal is not article content")]
    public async Task CompleteAsync_NonContentDelta_RejectsReply(string property, string reason)
    {
        var handler = new ModelTestHandler(ModelTestHandler.Event("{\"block_ids\":[0]}", property) + "data: [DONE]\n\n");
        using var http = new HttpClient(handler) { BaseAddress = ModelTestHandler.Settings().BaseUrl };
        var error = await Assert.ThrowsExactlyAsync<ModelResponseException>(() =>
            new LMStudioClient(http, ModelTestHandler.Settings()).CompleteAsync("system", "prompt", null, CancellationToken.None));
        Assert.AreEqual(reason == "done" ? null : reason, error.FinishReason);
        Assert.AreEqual("", error.Response);
    }

    [TestMethod]
    public async Task CompleteAsync_StoppedStreamWithoutDone_AcceptsContentAndSetsBudget()
    {
        var handler = new ModelTestHandler(ModelTestHandler.Event("{\"block_ids\":[0]}") + ModelTestHandler.Finish("stop"));
        using var http = new HttpClient(handler) { BaseAddress = ModelTestHandler.Settings().BaseUrl };
        var result = await new LMStudioClient(http, ModelTestHandler.Settings()).CompleteWithDetailsAsync("system", "prompt", null, CancellationToken.None);

        Assert.AreEqual("{\"block_ids\":[0]}", result.Content);
        Assert.AreEqual("stop", result.FinishReason);
        using var request = JsonDocument.Parse(handler.Requests[0]);
        Assert.AreEqual(4096, request.RootElement.GetProperty("max_tokens").GetInt32());
    }

    [TestMethod]
    public async Task CompleteAsync_CallerCancellation_PropagatesCancellation()
    {
        var handler = new ModelTestHandler(ModelTestHandler.Complete("{}"));
        using var http = new HttpClient(handler) { BaseAddress = ModelTestHandler.Settings().BaseUrl };
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            new LMStudioClient(http, ModelTestHandler.Settings()).CompleteAsync("system", "prompt", null, cancellation.Token));
    }
}
