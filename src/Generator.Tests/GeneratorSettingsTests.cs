namespace Generator.Tests;

[TestClass]
public sealed class GeneratorSettingsTests
{
    [TestMethod]
    [DataRow("", false, false, 4096, DisplayName = "Extraction defaults")]
    [DataRow(",\"UseArticleSchema\":true,\"UseCavemanPrompt\":false,\"MaxOutputTokens\":2048", true, false, 2048, DisplayName = "Explicit extraction settings")]
    public void Load_ExtractionOptions_UsesConfiguredModes(string extra, bool schema, bool caveman, int tokens)
    {
        using var workspace = new TestWorkspace();
        var path = Path.Combine(workspace.Root, "settings.json");
        File.WriteAllText(path, "{\"LMStudio\":{\"Model\":\"local\",\"BaseUrl\":\"http://127.0.0.1:1235\"" + extra +
            "},\"Schedule\":[{\"DayOfWeek\":\"Monday\",\"TimeOfDay\":\"08:00\"}]}");
        var settings = GeneratorSettings.Load(path);

        Assert.AreEqual(schema, settings.UseArticleSchema);
        Assert.AreEqual(caveman, settings.UseCavemanPrompt);
        Assert.AreEqual(tokens, settings.MaxOutputTokens);
    }

    [TestMethod]
    [DataRow("\"UseArticleSchema\":1", DisplayName = "Schema mode must be boolean")]
    [DataRow("\"UseCavemanPrompt\":\"yes\"", DisplayName = "Prompt mode must be boolean")]
    [DataRow("\"MaxOutputTokens\":0", DisplayName = "Zero token limit")]
    [DataRow("\"MaxOutputTokens\":-1", DisplayName = "Negative token limit")]
    [DataRow("\"MaxOutputTokens\":\"4096\"", DisplayName = "String token limit")]
    public void Load_InvalidExtractionOptions_RejectsSettings(string extra)
    {
        using var workspace = new TestWorkspace();
        var path = Path.Combine(workspace.Root, "settings.json");
        File.WriteAllText(path, "{\"LMStudio\":{\"Model\":\"local\",\"BaseUrl\":\"http://127.0.0.1:1235\"," + extra +
            "},\"Schedule\":[{\"DayOfWeek\":\"Monday\",\"TimeOfDay\":\"08:00\"}]}");

        Assert.ThrowsExactly<InvalidOperationException>(() => GeneratorSettings.Load(path));
    }

    [TestMethod]
    [DataRow(true, "medium", "medium", DisplayName = "Configured explicit effort")]
    [DataRow(true, "auto", "auto", DisplayName = "Configured auto effort")]
    [DataRow(true, "AUTO", "auto", DisplayName = "Uppercase auto effort")]
    [DataRow(false, "auto", "auto", DisplayName = "Disabled reasoning with auto effort")]
    public void Load_LoopbackSettings_ReturnsConfiguredValues(
        bool useReasoning,
        string reasoningEffort,
        string expectedEffort)
    {
        using var workspace = new TestWorkspace();
        var path = Path.Combine(workspace.Root, "appsettings.json");
        File.WriteAllText(
            path,
            $$"""
            {
              "LMStudio": {
                "Model": "local-model",
                "BaseUrl": "http://127.0.0.1:1235",
                "UseReasoning": {{useReasoning.ToString().ToLowerInvariant()}},
                "ReasoningEffort": "{{reasoningEffort}}",
                "TimeoutMinutes": 15
              },
              "Schedule": [
                {
                  "DayOfWeek": "Monday",
                  "TimeOfDay": "08:00"
                },
                {
                  "DayOfWeek": "Monday",
                  "TimeOfDay": "19:00"
                }
              ]
            }
            """);

        var settings = GeneratorSettings.Load(path);

        Assert.AreEqual("local-model", settings.Model);
        Assert.AreEqual(
            "http://127.0.0.1:1235/",
            settings.BaseUrl.ToString());
        Assert.AreEqual(useReasoning, settings.UseReasoning);
        Assert.AreEqual(expectedEffort, settings.ReasoningEffort);
        Assert.AreEqual(15, settings.TimeoutMinutes);
        Assert.HasCount(2, settings.Schedule);
        Assert.AreEqual(
            new ScheduleItem(DayOfWeek.Monday, new TimeOnly(8, 0)),
            settings.Schedule[0]);
        Assert.AreEqual(
            new ScheduleItem(DayOfWeek.Monday, new TimeOnly(19, 0)),
            settings.Schedule[1]);
    }

    [TestMethod]
    public void Load_MissingReasoningSettings_ReturnsEnabledLowDefaults()
    {
        using var workspace = new TestWorkspace();
        var path = Path.Combine(workspace.Root, "appsettings.json");
        File.WriteAllText(
            path,
            """
            {
              "LMStudio": {
                "Model": "local-model",
                "BaseUrl": "http://127.0.0.1:1235",
                "TimeoutMinutes": 15
              },
              "Schedule": [
                {
                  "DayOfWeek": "Monday",
                  "TimeOfDay": "08:00"
                }
              ]
            }
            """);

        var settings = GeneratorSettings.Load(path);

        Assert.IsTrue(settings.UseReasoning);
        Assert.AreEqual("low", settings.ReasoningEffort);
    }

    [TestMethod]
    public void Load_NonBooleanUseReasoning_ThrowsInvalidOperationException()
    {
        using var workspace = new TestWorkspace();
        var path = Path.Combine(workspace.Root, "appsettings.json");
        File.WriteAllText(
            path,
            """
            {
              "LMStudio": {
                "Model": "local-model",
                "BaseUrl": "http://127.0.0.1:1235",
                "UseReasoning": "false",
                "TimeoutMinutes": 15
              },
              "Schedule": [
                {
                  "DayOfWeek": "Monday",
                  "TimeOfDay": "08:00"
                }
              ]
            }
            """);

        var exception = Assert.ThrowsExactly<InvalidOperationException>(
            () => GeneratorSettings.Load(path));

        StringAssert.Contains(exception.Message, "UseReasoning");
    }

    [TestMethod]
    [DataRow("maximum", DisplayName = "Unsupported effort")]
    [DataRow("", DisplayName = "Empty effort")]
    [DataRow(" ", DisplayName = "Whitespace effort")]
    public void Load_InvalidReasoningEffort_ThrowsInvalidOperationException(string reasoningEffort)
    {
        using var workspace = new TestWorkspace();
        var path = Path.Combine(workspace.Root, "appsettings.json");
        File.WriteAllText(
            path,
            $$"""
            {
              "LMStudio": {
                "Model": "local-model",
                "BaseUrl": "http://127.0.0.1:1235",
                "UseReasoning": true,
                "ReasoningEffort": "{{reasoningEffort}}",
                "TimeoutMinutes": 15
              },
              "Schedule": [
                {
                  "DayOfWeek": "Monday",
                  "TimeOfDay": "08:00"
                }
              ]
            }
            """);

        var exception = Assert.ThrowsExactly<InvalidOperationException>(
            () => GeneratorSettings.Load(path));

        StringAssert.Contains(exception.Message, "ReasoningEffort");
    }

    [TestMethod]
    public void Load_ExternalBaseUrl_ThrowsInvalidOperationException()
    {
        using var workspace = new TestWorkspace();
        var path = Path.Combine(workspace.Root, "appsettings.json");
        File.WriteAllText(
            path,
            """
            {
              "LMStudio": {
                "Model": "remote-model",
                "BaseUrl": "https://models.test",
                "TimeoutMinutes": 15
              },
              "Schedule": [
                {
                  "DayOfWeek": "Monday",
                  "TimeOfDay": "08:00"
                }
              ]
            }
            """);

        var exception = Assert.ThrowsExactly<InvalidOperationException>(
            () => GeneratorSettings.Load(path));

        StringAssert.Contains(exception.Message, "loopback");
    }

    [TestMethod]
    public void Load_MissingSchedule_ThrowsInvalidOperationException()
    {
        using var workspace = new TestWorkspace();
        var path = Path.Combine(workspace.Root, "appsettings.json");
        File.WriteAllText(
            path,
            """
            {
              "LMStudio": {
                "Model": "local-model",
                "BaseUrl": "http://127.0.0.1:1235",
                "TimeoutMinutes": 15
              }
            }
            """);

        var exception = Assert.ThrowsExactly<InvalidOperationException>(
            () => GeneratorSettings.Load(path));

        StringAssert.Contains(exception.Message, "Schedule");
    }

    [TestMethod]
    [DataRow(
        "Funday",
        "08:00",
        "DayOfWeek",
        DisplayName = "Invalid weekday")]
    [DataRow(
        "Monday",
        "8am",
        "TimeOfDay",
        DisplayName = "Invalid time")]
    public void Load_InvalidScheduleItem_ThrowsInvalidOperationException(
        string dayOfWeek,
        string timeOfDay,
        string expectedMessage)
    {
        using var workspace = new TestWorkspace();
        var path = Path.Combine(workspace.Root, "appsettings.json");
        File.WriteAllText(
            path,
            $$"""
            {
              "LMStudio": {
                "Model": "local-model",
                "BaseUrl": "http://127.0.0.1:1235",
                "TimeoutMinutes": 15
              },
              "Schedule": [
                {
                  "DayOfWeek": "{{dayOfWeek}}",
                  "TimeOfDay": "{{timeOfDay}}"
                }
              ]
            }
            """);

        var exception = Assert.ThrowsExactly<InvalidOperationException>(
            () => GeneratorSettings.Load(path));

        StringAssert.Contains(exception.Message, expectedMessage);
    }
}
