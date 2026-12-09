using Spectre.Console;

namespace Generator;

public sealed class GeneratorMenu(IConsoleKeyReader keyReader, IAnsiConsole output)
{
    public async Task RunAsync(
        StartupRunChoice choice,
        Func<StartupRunChoice, CancellationToken, Task> run,
        CancellationTokenSource shutdown)
    {
        while (choice != StartupRunChoice.Quit && shutdown.IsCancellationRequested == false)
        {
            using var stopListening = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            var listener = new ConsoleExitMonitor(keyReader).ListenAsync(shutdown, stopListening.Token);

            try
            {
                shutdown.Token.ThrowIfCancellationRequested();
                await run(choice, shutdown.Token);
            }
            finally
            {
                await stopListening.CancelAsync();
                await listener;
            }

            if (shutdown.IsCancellationRequested)
                return;

            choice = StartupRunPrompt.Ask(keyReader, output, shutdown.Token);
        }
    }
}
