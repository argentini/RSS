using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Generator;

internal sealed record ModelCompletion(string Content, string? FinishReason);

internal sealed class ModelResponseException(string message, string response, string? finishReason, Exception? inner = null)
    : JsonException(message, inner)
{
    internal string Response { get; } = response;
    internal string? FinishReason { get; } = finishReason;
}

internal sealed class LMStudioClient(HttpClient httpClient, GeneratorSettings settings)
{
    internal const int MaximumRepeatedCharacters = 128;
    private const int MaximumResponseCharacters = 1_000_000;
    private static readonly JsonSerializerOptions RequestJsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public async Task<string> CompleteAsync(string systemPrompt, string prompt, JsonElement? responseFormat,
        CancellationToken cancellationToken) =>
        (await CompleteWithDetailsAsync(systemPrompt, prompt, responseFormat, cancellationToken)).Content;

    internal async Task<ModelCompletion> CompleteWithDetailsAsync(string systemPrompt, string prompt,
        JsonElement? responseFormat, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(settings.TimeoutMinutes));
        var content = new StringBuilder();
        string? finishReason = null;
        var done = false;
        var repeated = 0;
        var previous = '\0';
        var received = 0;

        try
        {
            using var initial = await SendCompletionAsync(settings.Model);
            using var retry = initial.StatusCode == HttpStatusCode.BadRequest &&
                IsNoModelsLoaded(await initial.Content.ReadAsStringAsync(timeout.Token))
                    ? await SendCompletionAsync(await LoadModelAsync(timeout.Token))
                    : null;
            var response = retry ?? initial;

            if (response.IsSuccessStatusCode == false)
                throw new HttpRequestException($"LM Studio returned {(int)response.StatusCode}: " +
                    await response.Content.ReadAsStringAsync(timeout.Token));

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            using var reader = new StreamReader(stream);

            while (await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                if (line.StartsWith("data:", StringComparison.Ordinal) == false)
                    continue;

                var data = line[5..].Trim();

                if (data == "[DONE]")
                {
                    done = true;
                    break;
                }

                using var chunk = JsonDocument.Parse(data);

                if (chunk.RootElement.TryGetProperty("error", out var error))
                    throw new ModelResponseException("Model stream returned an error: " + error, content.ToString(), "error");

                if (chunk.RootElement.TryGetProperty("choices", out var choices) == false ||
                    choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                    continue;

                var choice = choices[0];

                if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                    finishReason = reason.GetString();

                if (choice.TryGetProperty("delta", out var delta) && delta.ValueKind == JsonValueKind.Object)
                    foreach (var property in delta.EnumerateObject())
                    {
                        if (property.Value.ValueKind != JsonValueKind.String ||
                            property.Name is not ("content" or "reasoning" or "reasoning_content" or "refusal"))
                            continue;

                        var token = property.Value.GetString() ?? "";

                        if (property.NameEquals("refusal") && token.Length > 0)
                            throw new ModelResponseException("Model refused article extraction.", content.ToString(), "refusal");

                        if (property.NameEquals("content"))
                            content.Append(token);

                        received += token.Length;

                        for (var index = 0; index < token.Length; index++)
                        {
                            repeated = token[index] == previous ? repeated + 1 : 1;
                            previous = token[index];

                            if (repeated > MaximumRepeatedCharacters)
                                throw new ModelResponseException("Model output repeated a character excessively.", content.ToString(), "repetition");
                        }

                        if (received > MaximumResponseCharacters)
                            throw new ModelResponseException("Model output exceeded its character limit.", content.ToString(), "length");
                    }

                if (finishReason is not null && finishReason != "stop")
                    throw new ModelResponseException("Model completion ended with " + finishReason + ".", content.ToString(), finishReason);
            }

            if (done == false && finishReason != "stop")
                throw new ModelResponseException("Model stream ended before completion.", content.ToString(), "eof");

            if (content.Length == 0)
                throw new ModelResponseException("Model returned no article content.", "", finishReason);

            return new ModelCompletion(content.ToString(), finishReason ?? "done");
        }
        catch (OperationCanceledException exception) when (cancellationToken.IsCancellationRequested == false)
        {
            throw new ModelResponseException($"LM Studio exceeded {settings.TimeoutMinutes} minutes.", content.ToString(), "timeout", exception);
        }
        catch (Exception exception) when (exception is IOException or JsonException && exception is not ModelResponseException)
        {
            throw new ModelResponseException("Model stream failed: " + exception.Message, content.ToString(), finishReason ?? "error", exception);
        }

        async Task<HttpResponseMessage> SendCompletionAsync(string model)
        {
            var payload = new
            {
                model,
                messages = new[] { new { role = "system", content = systemPrompt }, new { role = "user", content = prompt } },
                reasoning_effort = settings.UseReasoning
                    ? settings.ReasoningEffort == "auto" ? null : settings.ReasoningEffort : "none",
                response_format = responseFormat,
                max_tokens = settings.MaxOutputTokens,
                temperature = 0,
                stream = true
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, "v1/chat/completions")
            {
                Content = JsonContent.Create(payload, options: RequestJsonOptions)
            };
            return await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        }
    }

    private async Task<string> LoadModelAsync(CancellationToken cancellationToken)
    {
        using var response = await httpClient.PostAsJsonAsync(
            "api/v1/models/load", new { model = settings.Model }, cancellationToken);

        if (response.IsSuccessStatusCode == false)
            throw new HttpRequestException($"LM Studio could not load '{settings.Model}' ({(int)response.StatusCode}): " +
                await response.Content.ReadAsStringAsync(cancellationToken), null, response.StatusCode);

        var result = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);

        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("instance_id", out var id) &&
            id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 } instanceId)
            return instanceId;

        throw new HttpRequestException($"LM Studio did not return an instance ID for '{settings.Model}'.");
    }

    private static bool IsNoModelsLoaded(string response)
    {
        try
        {
            using var document = JsonDocument.Parse(response);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
                error.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String &&
                message.GetString()?.StartsWith("No models loaded.", StringComparison.OrdinalIgnoreCase) == true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
