using Spectre.Console;

namespace Generator;

public enum StartupRunChoice
{
    Quit,
    RunOnce,
    RunOnSchedule,
    PrepareHtml,
    BuildRssFeed
}

public static class StartupRunPrompt
{
    public static StartupRunChoice Ask(
        IConsoleKeyReader keyReader,
        IAnsiConsole output,
        CancellationToken cancellationToken)
    {
        var version = typeof(StartupRunPrompt).Assembly.GetName().Version
            ?? throw new InvalidOperationException("Assembly version was not found.");
        output.Write(new Panel(new Rows(
            new Markup($"[bold]RSS Generator[/] [deepskyblue1]v{version.ToString(2)}[/]"),
            new Markup("[grey]Download • Parse • Publish[/]")))
            .Border(BoxBorder.Rounded)
            .BorderColor(Color.DeepSkyBlue1)
            .Padding(2, 0));
        output.WriteLine();
        output.MarkupLine("  [bold deepskyblue1]1.[/] [bold]Run once[/]");
        output.MarkupLine("  [bold deepskyblue1]2.[/] [bold]Run on schedule[/]");
        output.MarkupLine("  [bold deepskyblue1]3.[/] [bold]Run step 1: HTML prep[/]");
        output.MarkupLine("  [bold deepskyblue1]4.[/] [bold]Run step 2: Build RSS feed[/]");
        output.WriteLine();
        output.MarkupLine("[grey]Any other key quits.[/]");

        if (keyReader.CanRead == false)
        {
            output.WriteLine("Input redirected; quitting.");
            return StartupRunChoice.Quit;
        }

        if (cancellationToken.IsCancellationRequested)
            return StartupRunChoice.Quit;

        while (keyReader.KeyAvailable == false)
            if (cancellationToken.WaitHandle.WaitOne(50))
                return StartupRunChoice.Quit;

        var key = keyReader.ReadKey();
        output.WriteLine();

        if (cancellationToken.IsCancellationRequested)
            return StartupRunChoice.Quit;

        return key.KeyChar switch
        {
            '1' => StartupRunChoice.RunOnce,
            '2' => StartupRunChoice.RunOnSchedule,
            '3' => StartupRunChoice.PrepareHtml,
            '4' => StartupRunChoice.BuildRssFeed,
            _ => StartupRunChoice.Quit
        };
    }
}
