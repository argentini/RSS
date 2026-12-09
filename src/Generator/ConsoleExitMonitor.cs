namespace Generator;

public interface IConsoleKeyReader
{
    bool CanRead { get; }
    bool KeyAvailable { get; }
    ConsoleKeyInfo ReadKey();
}

public sealed class SystemConsoleKeyReader : IConsoleKeyReader
{
    public bool CanRead => Console.IsInputRedirected == false;
    public bool KeyAvailable => CanRead && Console.KeyAvailable;

    public ConsoleKeyInfo ReadKey()
    {
        return Console.ReadKey(true);
    }
}

internal static class ConsoleKeyCommands
{
    public static bool IsQuit(ConsoleKey key) =>
        key is ConsoleKey.Escape or ConsoleKey.Q;
}

public sealed class ConsoleExitMonitor(IConsoleKeyReader keyReader)
{
    public async Task ListenAsync(CancellationTokenSource shutdown, CancellationToken cancellationToken)
    {
        if (keyReader.CanRead == false)
            return;

        try
        {
            while (shutdown.IsCancellationRequested == false && cancellationToken.IsCancellationRequested == false)
            {
                if (keyReader.KeyAvailable == false)
                {
                    await Task.Delay(50, cancellationToken);
                    continue;
                }

                var key = keyReader.ReadKey().Key;
                if (ConsoleKeyCommands.IsQuit(key) == false)
                    continue;

                await shutdown.CancelAsync();
                return;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
            when (exception is IOException or
                InvalidOperationException or
                ObjectDisposedException)
        {
        }
    }
}
