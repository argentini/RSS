using Spectre.Console;

namespace Generator.Tests;

[TestClass]
public sealed class GeneratorMenuTests
{
    [TestMethod]
    public async Task RunAsync_CompletedOptions_ReturnsToMenuAndSwitchesModes()
    {
        var reader = new MenuKeyReader(ConsoleKey.D3, ConsoleKey.D4, ConsoleKey.D1, ConsoleKey.Q);
        using var output = new StringWriter();
        using var shutdown = new CancellationTokenSource();
        var choices = new List<StartupRunChoice>();

        await new GeneratorMenu(reader, PlainConsole(output)).RunAsync(StartupRunChoice.RunOnce,
            (choice, cancellationToken) =>
            {
                Assert.IsFalse(cancellationToken.IsCancellationRequested);
                choices.Add(choice);
                reader.ReleaseNextKey();
                return Task.CompletedTask;
            }, shutdown);

        CollectionAssert.AreEqual(new[]
        {
            StartupRunChoice.RunOnce, StartupRunChoice.PrepareHtml,
            StartupRunChoice.BuildRssFeed, StartupRunChoice.RunOnce
        }, choices);
        Assert.AreEqual(4, reader.ReadCount);
        Assert.AreEqual(4, output.ToString().Split("Any other key quits.", StringSplitOptions.None).Length - 1);
        Assert.IsFalse(shutdown.IsCancellationRequested);
    }

    [TestMethod]
    public async Task RunAsync_InitialQuit_DoesNotRunOrReadKeys()
    {
        var reader = new MenuKeyReader();
        using var output = new StringWriter();
        using var shutdown = new CancellationTokenSource();

        await new GeneratorMenu(reader, PlainConsole(output)).RunAsync(StartupRunChoice.Quit,
            (_, _) => throw new AssertFailedException("Quit must not run an option."), shutdown);

        Assert.AreEqual(0, reader.ReadCount);
        Assert.AreEqual("", output.ToString());
    }

    [TestMethod]
    public async Task RunAsync_ShutdownDuringOption_DoesNotReopenMenu()
    {
        var reader = new MenuKeyReader();
        using var output = new StringWriter();
        using var shutdown = new CancellationTokenSource();
        var runs = 0;

        await new GeneratorMenu(reader, PlainConsole(output)).RunAsync(StartupRunChoice.RunOnce,
            (_, _) =>
            {
                runs++;
                shutdown.Cancel();
                return Task.CompletedTask;
            }, shutdown);

        Assert.AreEqual(1, runs);
        Assert.AreEqual(0, reader.ReadCount);
        Assert.AreEqual("", output.ToString());
    }

    [TestMethod]
    [DataRow(ConsoleKey.Q, DisplayName = "Quit stops active option")]
    [DataRow(ConsoleKey.Escape, DisplayName = "Escape stops active option")]
    public async Task RunAsync_QuitDuringOption_CancelsAndDoesNotReopenMenu(ConsoleKey key)
    {
        var reader = new MenuKeyReader(key);
        using var output = new StringWriter();
        using var shutdown = new CancellationTokenSource();
        var runs = 0;

        var task = new GeneratorMenu(reader, PlainConsole(output)).RunAsync(StartupRunChoice.RunOnce,
            (_, cancellationToken) =>
            {
                runs++;
                reader.ReleaseNextKey();
                return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }, shutdown);
        await Assert.ThrowsAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.AreEqual(1, runs);
        Assert.IsTrue(shutdown.IsCancellationRequested);
        Assert.AreEqual(1, reader.ReadCount);
        Assert.AreEqual("", output.ToString());
    }

    [TestMethod]
    public async Task RunAsync_FailedOption_StopsListenerBeforePropagatingError()
    {
        var reader = new MenuKeyReader(ConsoleKey.D3);
        using var output = new StringWriter();
        using var shutdown = new CancellationTokenSource();
        var menu = new GeneratorMenu(reader, PlainConsole(output));

        var error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => menu.RunAsync(
            StartupRunChoice.RunOnce, (_, _) => throw new InvalidOperationException("Run failed."), shutdown));
        reader.ReleaseNextKey();
        var nextChoice = StartupRunPrompt.Ask(reader, PlainConsole(output), shutdown.Token);

        Assert.AreEqual("Run failed.", error.Message);
        Assert.AreEqual(StartupRunChoice.PrepareHtml, nextChoice);
        Assert.AreEqual(1, reader.ReadCount);
        Assert.IsFalse(shutdown.IsCancellationRequested);
    }

    private static IAnsiConsole PlainConsole(TextWriter output) =>
        AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(output)
        });

    private sealed class MenuKeyReader(params ConsoleKey[] keys) : IConsoleKeyReader
    {
        private volatile bool available;
        public bool CanRead => true;
        public bool KeyAvailable => available && ReadCount < keys.Length;
        public int ReadCount { get; private set; }

        public void ReleaseNextKey() => available = true;

        public ConsoleKeyInfo ReadKey()
        {
            available = false;
            var key = keys[ReadCount++];
            var character = key switch
            {
                ConsoleKey.D1 => '1', ConsoleKey.D3 => '3', ConsoleKey.D4 => '4',
                ConsoleKey.Q => 'q', _ => '\u001b'
            };
            return new ConsoleKeyInfo(character, key, false, false, false);
        }
    }
}
