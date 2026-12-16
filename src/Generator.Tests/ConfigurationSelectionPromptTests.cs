using Spectre.Console;

namespace Generator.Tests;

[TestClass]
public sealed class ConfigurationSelectionPromptTests
{
    [TestMethod]
    [DataRow("\r", DisplayName = "Enter defaults to All")]
    [DataRow("1\r", DisplayName = "Explicit All selection")]
    public void Ask_All_ReturnsEveryConfigurationAndListsAllFirst(string input)
    {
        using var workspace = new TestWorkspace();
        var configurations = CreateConfigurations(workspace);
        var reader = new QueueKeyReader(input);
        using var output = new StringWriter();

        var selected = ConfigurationSelectionPrompt.Ask(configurations, reader,
            PlainConsole(output), CancellationToken.None);

        Assert.AreSame(configurations, selected);
        var text = output.ToString();
        var previous = text.IndexOf("1. All (default)", StringComparison.Ordinal);
        Assert.IsGreaterThan(-1, previous);

        for (var index = 0; index < configurations.Length; index++)
        {
            var position = text.IndexOf($"{index + 2}. {configurations[index].Name}", StringComparison.Ordinal);
            Assert.IsGreaterThan(previous, position);
            previous = position;
        }
    }

    [TestMethod]
    [DataRow("2\r", 0, DisplayName = "First individual configuration")]
    [DataRow("4\r", 2, DisplayName = "Later individual configuration")]
    [DataRow("10\r", 8, DisplayName = "Multi-digit configuration number")]
    public void Ask_IndividualConfiguration_ReturnsOnlyChosenConfiguration(string input, int expectedIndex)
    {
        using var workspace = new TestWorkspace();
        var configurations = CreateConfigurations(workspace, 9);
        using var output = new StringWriter();

        var selected = ConfigurationSelectionPrompt.Ask(configurations, new QueueKeyReader(input),
            PlainConsole(output), CancellationToken.None);

        Assert.HasCount(1, selected);
        Assert.AreSame(configurations[expectedIndex], selected[0]);
    }

    [TestMethod]
    [DataRow("0\r2\r", DisplayName = "Zero is rejected")]
    [DataRow("9\r2\r", DisplayName = "Out-of-range number is rejected")]
    [DataRow("99999999999999999999\r2\r", DisplayName = "Overflowing number is rejected")]
    public void Ask_InvalidNumber_RepromptsWithoutChoosingAll(string input)
    {
        using var workspace = new TestWorkspace();
        var configurations = CreateConfigurations(workspace);
        using var output = new StringWriter();

        var selected = ConfigurationSelectionPrompt.Ask(configurations, new QueueKeyReader(input),
            PlainConsole(output), CancellationToken.None);

        Assert.HasCount(1, selected);
        Assert.AreSame(configurations[0], selected[0]);
        StringAssert.Contains(output.ToString(), "Choose a listed configuration number.");
    }

    [TestMethod]
    public void Ask_Backspace_EditsConfigurationNumber()
    {
        using var workspace = new TestWorkspace();
        var configurations = CreateConfigurations(workspace);
        using var output = new StringWriter();

        var selected = ConfigurationSelectionPrompt.Ask(configurations, new QueueKeyReader("3\b2\r"),
            PlainConsole(output), CancellationToken.None);

        Assert.HasCount(1, selected);
        Assert.AreSame(configurations[0], selected[0]);
    }

    [TestMethod]
    [DataRow("q", DisplayName = "Quit key exits config choice")]
    [DataRow("\u001b", DisplayName = "Escape exits config choice")]
    public void Ask_Quit_ReturnsNoConfigurations(string input)
    {
        using var workspace = new TestWorkspace();
        var reader = new QueueKeyReader(input + "\r");
        using var output = new StringWriter();

        var selected = ConfigurationSelectionPrompt.Ask(CreateConfigurations(workspace), reader,
            PlainConsole(output), CancellationToken.None);

        Assert.IsEmpty(selected);
        Assert.AreEqual(1, reader.ReadCount);
    }

    [TestMethod]
    [DataRow(0, DisplayName = "Cancelled before input")]
    [DataRow(1, DisplayName = "Cancelled while waiting")]
    [DataRow(2, DisplayName = "Cancelled while reading")]
    public void Ask_Cancelled_ReturnsNoConfigurations(int cancelAt)
    {
        using var workspace = new TestWorkspace();
        using var shutdown = new CancellationTokenSource();
        using var output = new StringWriter();
        var reader = new QueueKeyReader("\r") { Available = cancelAt != 1 };

        if (cancelAt == 0)
            shutdown.Cancel();
        else if (cancelAt == 1)
            reader.BeforeAvailabilityCheck = shutdown.Cancel;
        else
            reader.BeforeRead = shutdown.Cancel;

        var selected = ConfigurationSelectionPrompt.Ask(CreateConfigurations(workspace), reader,
            PlainConsole(output), shutdown.Token);

        Assert.IsEmpty(selected);
        Assert.AreEqual(cancelAt == 2 ? 1 : 0, reader.ReadCount);
    }

    [TestMethod]
    public void Ask_RedirectedInput_QuitsWithoutReading()
    {
        using var workspace = new TestWorkspace();
        using var output = new StringWriter();
        var reader = new QueueKeyReader("\r") { CanRead = false };

        var selected = ConfigurationSelectionPrompt.Ask(CreateConfigurations(workspace), reader,
            PlainConsole(output), CancellationToken.None);

        Assert.IsEmpty(selected);
        Assert.AreEqual(0, reader.ReadCount);
        StringAssert.Contains(output.ToString(), "Input redirected; quitting.");
    }

    [TestMethod]
    public void Ask_NoConfigurations_QuitsWithoutReading()
    {
        using var output = new StringWriter();
        var reader = new QueueKeyReader("\r");

        var selected = ConfigurationSelectionPrompt.Ask([], reader, PlainConsole(output), CancellationToken.None);

        Assert.IsEmpty(selected);
        Assert.AreEqual(0, reader.ReadCount);
        Assert.AreEqual("No valid configurations; quitting." + Environment.NewLine, output.ToString());
    }

    [TestMethod]
    public void Ask_ConfigurationNameWithMarkup_DisplaysLiteralName()
    {
        using var workspace = new TestWorkspace();
        var configuration = workspace.CreateConfiguration("News[Local]");
        using var output = new StringWriter();

        ConfigurationSelectionPrompt.Ask([configuration], new QueueKeyReader("\r"),
            PlainConsole(output), CancellationToken.None);

        StringAssert.Contains(output.ToString(), "2. News[Local]");
    }

    private static ConfigurationFile[] CreateConfigurations(TestWorkspace workspace, int count = 3)
    {
        var configurations = new ConfigurationFile[count];

        for (var index = 0; index < count; index++)
            configurations[index] = workspace.CreateConfiguration($"Feed{index + 1}", $"feed{index + 1}.json");

        return configurations;
    }

    private static IAnsiConsole PlainConsole(TextWriter output) =>
        AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(output)
        });

    private sealed class QueueKeyReader(string input) : IConsoleKeyReader
    {
        public bool CanRead { get; init; } = true;
        public bool Available { get; init; } = true;
        public int ReadCount { get; private set; }
        public Action? BeforeAvailabilityCheck { get; set; }
        public Action? BeforeRead { get; set; }
        public bool KeyAvailable
        {
            get
            {
                BeforeAvailabilityCheck?.Invoke();
                return Available && ReadCount < input.Length;
            }
        }

        public ConsoleKeyInfo ReadKey()
        {
            BeforeRead?.Invoke();
            var character = input[ReadCount++];
            var key = character switch
            {
                '\r' => ConsoleKey.Enter,
                '\b' => ConsoleKey.Backspace,
                'q' => ConsoleKey.Q,
                '\u001b' => ConsoleKey.Escape,
                _ => (ConsoleKey)((int)ConsoleKey.D0 + character - '0')
            };
            return new ConsoleKeyInfo(character, key, false, false, false);
        }
    }
}
