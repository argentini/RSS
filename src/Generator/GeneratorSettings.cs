using System.Globalization;
using System.Text.Json;

namespace Generator;

public sealed class GeneratorSettings
{
    public required Uri BaseUrl { get; init; }
    public required string Model { get; init; }
    public bool UseReasoning { get; init; } = true;
    public bool UseArticleSchema { get; init; }
    public bool UseCavemanPrompt { get; init; }
    public int MaxOutputTokens { get; init; } = 4096;
    public string ReasoningEffort { get; init; } = "low";
    public required int TimeoutMinutes { get; init; }
    public required IReadOnlyList<ScheduleItem> Schedule { get; init; }

    public static GeneratorSettings Load(string settingsPath)
    {
        using var document = JsonDocument.Parse(
            File.ReadAllText(settingsPath));
        var root = document.RootElement;

        if (root.TryGetProperty("LMStudio", out var section) == false)
            throw new InvalidOperationException(
                "LMStudio configuration is required.");

        var baseUrlValue = GetRequiredString(
            section,
            "BaseUrl",
            "LMStudio");

        if (Uri.TryCreate(
            baseUrlValue,
            UriKind.Absolute,
            out var baseUrl) == false ||
            baseUrl.IsLoopback == false)
        {
            throw new InvalidOperationException(
                "LMStudio:BaseUrl must use a local loopback address.");
        }

        var timeoutMinutes = section.TryGetProperty(
            "TimeoutMinutes",
            out var timeoutValue)
            ? timeoutValue.GetInt32()
            : 60;

        if (timeoutMinutes <= 0)
            throw new InvalidOperationException(
                "LMStudio:TimeoutMinutes must exceed zero.");

        var useReasoning = section.TryGetProperty(
            "UseReasoning",
            out var useReasoningValue)
            ? useReasoningValue.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => throw new InvalidOperationException(
                    "LMStudio:UseReasoning must be a boolean.")
            }
            : true;
        var reasoningEffort = section.TryGetProperty(
            "ReasoningEffort",
            out _)
            ? GetRequiredString(
                section,
                "ReasoningEffort",
                "LMStudio").ToLowerInvariant()
            : "low";

        if (reasoningEffort is not ("auto" or "low" or "medium" or "xhigh"))
            throw new InvalidOperationException(
                "LMStudio:ReasoningEffort must be auto, low, medium, or xhigh.");

        return new GeneratorSettings
        {
            BaseUrl = new Uri(baseUrl.ToString().TrimEnd('/') + "/"),
            Model = GetRequiredString(section, "Model", "LMStudio"),
            UseReasoning = useReasoning,
            UseArticleSchema = ReadBoolean(section, "UseArticleSchema", false),
            UseCavemanPrompt = ReadBoolean(section, "UseCavemanPrompt", false),
            MaxOutputTokens = ReadOutputTokens(section),
            ReasoningEffort = reasoningEffort,
            TimeoutMinutes = timeoutMinutes,
            Schedule = LoadSchedule(root)
        };
    }

    private static bool ReadBoolean(JsonElement section, string name, bool fallback) =>
        section.TryGetProperty(name, out var value) == false ? fallback : value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new InvalidOperationException($"LMStudio:{name} must be a boolean.")
        };

    private static int ReadOutputTokens(JsonElement section)
    {
        if (section.TryGetProperty("MaxOutputTokens", out var value) == false)
            return 4096;

        if (value.ValueKind != JsonValueKind.Number || value.TryGetInt32(out var tokens) == false || tokens <= 0)
            throw new InvalidOperationException("LMStudio:MaxOutputTokens must be a positive integer.");

        return tokens;
    }

    private static IReadOnlyList<ScheduleItem> LoadSchedule(
        JsonElement root)
    {
        if (root.TryGetProperty("Schedule", out var section) == false ||
            section.ValueKind != JsonValueKind.Array ||
            section.GetArrayLength() == 0)
        {
            throw new InvalidOperationException(
                "Schedule must contain at least one item.");
        }

        var schedule = new List<ScheduleItem>(section.GetArrayLength());
        var uniqueItems = new HashSet<ScheduleItem>();
        var index = 0;

        foreach (var item in section.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException(
                    $"Schedule[{index}] must be an object.");

            var dayValue = GetRequiredString(
                item,
                "DayOfWeek",
                $"Schedule[{index}]");
            var timeValue = GetRequiredString(
                item,
                "TimeOfDay",
                $"Schedule[{index}]");

            if (Enum.TryParse<DayOfWeek>(
                dayValue,
                true,
                out var dayOfWeek) == false ||
                Enum.IsDefined(dayOfWeek) == false)
            {
                throw new InvalidOperationException(
                    $"Schedule[{index}]:DayOfWeek is invalid.");
            }

            if (TimeOnly.TryParseExact(
                timeValue,
                "HH:mm",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out var timeOfDay) == false)
            {
                throw new InvalidOperationException(
                    $"Schedule[{index}]:TimeOfDay must use HH:mm.");
            }

            var scheduleItem = new ScheduleItem(dayOfWeek, timeOfDay);

            if (uniqueItems.Add(scheduleItem) == false)
                throw new InvalidOperationException(
                    $"Schedule[{index}] duplicates another item.");

            schedule.Add(scheduleItem);
            index++;
        }

        schedule.Sort(static (left, right) =>
        {
            var dayComparison = left.DayOfWeek.CompareTo(right.DayOfWeek);
            return dayComparison != 0
                ? dayComparison
                : left.TimeOfDay.CompareTo(right.TimeOfDay);
        });
        return schedule;
    }

    private static string GetRequiredString(
        JsonElement section,
        string propertyName,
        string sectionName)
    {
        if (section.TryGetProperty(
            propertyName,
            out var property) == false ||
            property.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(property.GetString()))
        {
            throw new InvalidOperationException(
                $"{sectionName}:{propertyName} is required.");
        }

        return property.GetString()
            ?? throw new InvalidOperationException(
                $"{sectionName}:{propertyName} is required.");
    }
}

public readonly record struct ScheduleItem(
    DayOfWeek DayOfWeek,
    TimeOnly TimeOfDay);
