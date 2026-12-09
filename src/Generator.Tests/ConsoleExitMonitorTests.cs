namespace Generator.Tests;

[TestClass]
public sealed class ConsoleExitMonitorTests
{
    [TestMethod]
    public async Task ListenAsync_Stopped_LeavesNextMenuKeyUnread()
    {
        var reader = new QueueConsoleKeyReader(ConsoleKey.D3) { Available = false };
        using var shutdown = new CancellationTokenSource();
        using var stopListening = new CancellationTokenSource();
        var listener = new ConsoleExitMonitor(reader).ListenAsync(shutdown, stopListening.Token);

        await stopListening.CancelAsync();
        await listener.WaitAsync(TimeSpan.FromSeconds(5));
        reader.Available = true;

        Assert.AreEqual(0, reader.ReadCount);
        Assert.IsFalse(shutdown.IsCancellationRequested);
        Assert.AreEqual(ConsoleKey.D3, reader.ReadKey().Key);
        Assert.AreEqual(1, reader.ReadCount);
    }

    [TestMethod]
    public async Task ListenAsync_RedirectedInput_DoesNotReadKeys()
    {
        var reader = new QueueConsoleKeyReader(ConsoleKey.Q) { CanRead = false };
        using var shutdown = new CancellationTokenSource();

        await new ConsoleExitMonitor(reader).ListenAsync(shutdown, CancellationToken.None);

        Assert.AreEqual(0, reader.ReadCount);
        Assert.IsFalse(shutdown.IsCancellationRequested);
    }

    [TestMethod]
    [DataRow(
        ConsoleKey.Escape,
        DisplayName = "Escape quits")]
    [DataRow(
        ConsoleKey.Q,
        DisplayName = "Q quits")]
    public async Task ListenAsync_QuitKeyPressed_CancelsShutdown(
        ConsoleKey quitKey)
    {
        var keyReader = new QueueConsoleKeyReader(
            ConsoleKey.A,
            quitKey);
        var monitor = new ConsoleExitMonitor(keyReader);
        using var shutdown = new CancellationTokenSource();

        await monitor.ListenAsync(shutdown, CancellationToken.None);

        Assert.IsTrue(shutdown.IsCancellationRequested);
        Assert.AreEqual(2, keyReader.ReadCount);
    }

    private sealed class QueueConsoleKeyReader(
        params ConsoleKey[] keys) : IConsoleKeyReader
    {
        private int index;

        public bool CanRead { get; init; } = true;
        public bool Available { get; set; } = true;
        public bool KeyAvailable => Available && index < keys.Length;
        public int ReadCount => index;

        public ConsoleKeyInfo ReadKey()
        {
            var key = keys[index++];
            return new ConsoleKeyInfo(
                '\0',
                key,
                false,
                false,
                false);
        }
    }
}
