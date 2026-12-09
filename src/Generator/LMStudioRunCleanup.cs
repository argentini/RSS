using System.Net.Http.Json;
using System.Text.Json;

namespace Generator;

internal sealed class LMStudioRunCleanup(
    HttpClient httpClient,
    GeneratorSettings settings,
    IGeneratorConsole console,
    TimeProvider timeProvider)
{
    public async Task<T> RunAsync<T>(Func<Task<T>> run)
    {
        try
        {
            return await run();
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(
                TimeSpan.FromSeconds(15),
                timeProvider);

            try
            {
                await console.RunActivityAsync(
                    "Unload AI model",
                    () => UnloadAsync(cleanup.Token));
            }
            catch (OperationCanceledException)
                when (cleanup.IsCancellationRequested)
            {
                console.Warning("LM Studio model unload exceeded 15 seconds.");
            }
            catch (Exception exception)
            {
                console.Warning("LM Studio model unload failed: " + exception.Message);
            }
        }
    }

    private async Task UnloadAsync(CancellationToken cancellationToken)
    {
        var response = await httpClient.GetFromJsonAsync<JsonElement>(
            "api/v1/models",
            cancellationToken);
        var instanceId = FindInstanceId(response.GetProperty("models"));

        if (instanceId is null)
            return;

        using var unloaded = await httpClient.PostAsJsonAsync(
            "api/v1/models/unload",
            new { instance_id = instanceId },
            cancellationToken);
        unloaded.EnsureSuccessStatusCode();
    }

    private string? FindInstanceId(JsonElement models)
    {
        JsonElement? matchingModel = null;

        foreach (var model in models.EnumerateArray())
        {
            foreach (var instance in model.GetProperty("loaded_instances").EnumerateArray())
                if (instance.GetProperty("id").GetString() == settings.Model)
                    return settings.Model;

            if (model.GetProperty("key").GetString() == settings.Model)
                matchingModel = model;
        }

        if (matchingModel is not JsonElement configuredModel)
            return null;

        var instances = configuredModel.GetProperty("loaded_instances");

        return instances.GetArrayLength() switch
        {
            0 => null,
            1 => instances[0].GetProperty("id").GetString(),
            _ => throw new InvalidOperationException(
                "Multiple instances match the configured model; " +
                "set LMStudio:Model to its loaded instance ID.")
        };
    }
}
