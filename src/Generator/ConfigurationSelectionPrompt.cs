using Spectre.Console;

namespace Generator;

public static class ConfigurationSelectionPrompt
{
    public static IReadOnlyList<ConfigurationFile> Ask(
        IReadOnlyList<ConfigurationFile> configurations,
        IConsoleKeyReader keyReader,
        IAnsiConsole output,
        CancellationToken cancellationToken)
    {
        if (configurations.Count == 0)
        {
            output.WriteLine("No valid configurations; quitting.");
            return [];
        }

        output.MarkupLine("[bold]Choose configurations[/]");
        output.MarkupLine("  [bold deepskyblue1]1.[/] [bold]All[/] [grey](default)[/]");

        for (var index = 0; index < configurations.Count; index++)
            output.MarkupLine($"  [bold deepskyblue1]{index + 2}.[/] {Markup.Escape(configurations[index].Name)}");

        output.WriteLine("Enter a number, or press Enter for All. Q or Esc quits.");

        if (keyReader.CanRead == false)
        {
            output.WriteLine("Input redirected; quitting.");
            return [];
        }

        output.Write("Config [1]: ");
        var input = "";

        while (cancellationToken.IsCancellationRequested == false)
        {
            if (keyReader.KeyAvailable == false)
            {
                if (cancellationToken.WaitHandle.WaitOne(50))
                    return [];

                continue;
            }

            var key = keyReader.ReadKey();

            if (cancellationToken.IsCancellationRequested || ConsoleKeyCommands.IsQuit(key.Key))
                return [];

            if (key.Key == ConsoleKey.Enter)
            {
                output.WriteLine();

                if (input.Length == 0)
                    return configurations;

                if (int.TryParse(input, out var choice) && choice >= 1 && choice <= configurations.Count + 1)
                    return choice == 1 ? configurations : [configurations[choice - 2]];

                output.WriteLine("Choose a listed configuration number.");
                output.Write("Config [1]: ");
                input = "";
            }
            else if (key.Key == ConsoleKey.Backspace && input.Length > 0)
            {
                input = input[..^1];
                output.Write("\b \b");
            }
            else if (key.KeyChar is >= '0' and <= '9')
            {
                input += key.KeyChar;
                output.Write(key.KeyChar.ToString());
            }
        }

        return [];
    }
}
