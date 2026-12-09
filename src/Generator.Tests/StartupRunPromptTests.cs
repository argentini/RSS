using Spectre.Console;

namespace Generator.Tests;

[TestClass]
public sealed class StartupRunPromptTests
{
    [TestMethod]
    public void Ask_CancelledWhileWaitingForKey_QuitsWithoutReading()
    {
        using var output = new StringWriter();
        using var shutdown = new CancellationTokenSource();
        var reader = new QueueConsoleKeyReader { BeforeAvailabilityCheck = shutdown.Cancel };

        var choice = StartupRunPrompt.Ask(reader, CreatePlainConsole(output), shutdown.Token);

        Assert.AreEqual(StartupRunChoice.Quit, choice);
        Assert.AreEqual(0, reader.ReadCount);
        Assert.IsTrue(shutdown.IsCancellationRequested);
    }

    [TestMethod]
    [DataRow('1', ConsoleKey.D1, StartupRunChoice.RunOnce, DisplayName = "Run once")]
    [DataRow('2', ConsoleKey.D2, StartupRunChoice.RunOnSchedule, DisplayName = "Run on schedule")]
    [DataRow('3', ConsoleKey.D3, StartupRunChoice.PrepareHtml, DisplayName = "HTML prep")]
    [DataRow('4', ConsoleKey.D4, StartupRunChoice.BuildRssFeed, DisplayName = "Build RSS feed")]
    [DataRow('1', ConsoleKey.NumPad1, StartupRunChoice.RunOnce, DisplayName = "Keypad run once")]
    [DataRow('2', ConsoleKey.NumPad2, StartupRunChoice.RunOnSchedule, DisplayName = "Keypad schedule")]
    [DataRow('3', ConsoleKey.NumPad3, StartupRunChoice.PrepareHtml, DisplayName = "Keypad HTML prep")]
    [DataRow('4', ConsoleKey.NumPad4, StartupRunChoice.BuildRssFeed, DisplayName = "Keypad RSS build")]
    public void Ask_MenuKey_ReturnsSelectedMode(
        char character,
        ConsoleKey key,
        StartupRunChoice expected)
    {
        var reader = new QueueConsoleKeyReader(CreateKey(character, key));
        using var output = new StringWriter();
        reader.BeforeRead = () =>
        {
            StringAssert.Contains(output.ToString(), "3. Run step 1: HTML prep");
            StringAssert.Contains(output.ToString(), "4. Run step 2: Build RSS feed");
        };

        var actual = StartupRunPrompt.Ask(reader, CreatePlainConsole(output), CancellationToken.None);

        Assert.AreEqual(expected, actual);
        Assert.AreEqual(1, reader.ReadCount);
    }

    [TestMethod]
    [DataRow('q', ConsoleKey.Q, DisplayName = "Quit key")]
    [DataRow('\u001b', ConsoleKey.Escape, DisplayName = "Escape key")]
    [DataRow('\r', ConsoleKey.Enter, DisplayName = "Enter key")]
    [DataRow('y', ConsoleKey.Y, DisplayName = "Old yes key")]
    [DataRow('n', ConsoleKey.N, DisplayName = "Old no key")]
    [DataRow('5', ConsoleKey.D5, DisplayName = "Other number")]
    [DataRow('!', ConsoleKey.D1, DisplayName = "Shifted number")]
    public void Ask_OtherKey_QuitsWithoutReadingAgain(char character, ConsoleKey key)
    {
        var reader = new QueueConsoleKeyReader(
            CreateKey(character, key), CreateKey('1', ConsoleKey.D1));
        using var output = new StringWriter();

        var actual = StartupRunPrompt.Ask(reader, CreatePlainConsole(output), CancellationToken.None);

        Assert.AreEqual(StartupRunChoice.Quit, actual);
        Assert.AreEqual(1, reader.ReadCount);
    }

    [TestMethod]
    public void Ask_RedirectedInput_QuitsWithoutReading()
    {
        var reader = new QueueConsoleKeyReader { CanRead = false };
        using var output = new StringWriter();

        var actual = StartupRunPrompt.Ask(reader, CreatePlainConsole(output), CancellationToken.None);

        Assert.AreEqual(StartupRunChoice.Quit, actual);
        Assert.AreEqual(0, reader.ReadCount);
        StringAssert.Contains(output.ToString(), "Input redirected; quitting.");
    }

    [TestMethod]
    [DataRow(false, DisplayName = "Cancelled before reading")]
    [DataRow(true, DisplayName = "Cancelled while reading")]
    public void Ask_Cancelled_Quits(bool cancelWhileReading)
    {
        var reader = new QueueConsoleKeyReader(CreateKey('1', ConsoleKey.D1));
        using var output = new StringWriter();
        using var shutdown = new CancellationTokenSource();
        if (cancelWhileReading)
            reader.BeforeRead = shutdown.Cancel;
        else
            shutdown.Cancel();

        var actual = StartupRunPrompt.Ask(reader, CreatePlainConsole(output), shutdown.Token);

        Assert.AreEqual(StartupRunChoice.Quit, actual);
        Assert.AreEqual(cancelWhileReading ? 1 : 0, reader.ReadCount);
    }

    [TestMethod]
    public void Ask_StartupBanner_ShowsAssemblyVersionAboveMenu()
    {
        var reader = new QueueConsoleKeyReader(CreateKey('q', ConsoleKey.Q));
        using var output = new StringWriter();

        StartupRunPrompt.Ask(reader, CreatePlainConsole(output), CancellationToken.None);

        Assert.AreEqual(new Version(1, 2, 0, 0), typeof(StartupRunPrompt).Assembly.GetName().Version);
        var text = output.ToString();
        var title = text.IndexOf("RSS Generator v1.2", StringComparison.Ordinal);
        Assert.IsGreaterThan(-1, title);
        Assert.IsGreaterThan(title, text.IndexOf("1. Run once", StringComparison.Ordinal));
        StringAssert.Contains(text, "Download • Parse • Publish");
        Assert.DoesNotContain("\u001b", text);
    }

    private static IAnsiConsole CreatePlainConsole(TextWriter output) =>
        AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(output)
        });

    private static ConsoleKeyInfo CreateKey(char character, ConsoleKey key) =>
        new(character, key, character == '!', false, false);

    private sealed class QueueConsoleKeyReader(
        params ConsoleKeyInfo[] keys) : IConsoleKeyReader
    {
        public bool CanRead { get; init; } = true;
        public bool KeyAvailable
        {
            get
            {
                BeforeAvailabilityCheck?.Invoke();
                return ReadCount < keys.Length;
            }
        }
        public int ReadCount { get; private set; }
        public Action? BeforeRead { get; set; }
        public Action? BeforeAvailabilityCheck { get; init; }

        public ConsoleKeyInfo ReadKey()
        {
            BeforeRead?.Invoke();
            return keys[ReadCount++];
        }
    }
}
