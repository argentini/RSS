using System.Net;
using Generator;
using Spectre.Console;

using var shutdown = new CancellationTokenSource();
var exitCode = 0;
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    Interlocked.Exchange(ref exitCode, 130);
    shutdown.Cancel();
};

if (args.Length != 0)
{
    Console.Error.WriteLine("Usage: Generator");
    return 2;
}

var keyReader = new SystemConsoleKeyReader();
var context = ProjectPaths.CreateContext(ProjectPaths.FindGeneratorRoot());
using var configurationErrors = new StringWriter();
var configurationResult = ConfigurationLoader.LoadAll(
    context,
    configurationErrors);
var appConsole = new GeneratorConsole(
    AnsiConsole.Console,
    TimingHistory.Load(Path.Combine(context.TempRoot, "timings.json")),
    TimeProvider.System);

if (configurationResult.Failures > 0)
    appConsole.Warning(configurationErrors.ToString().Trim());

var configurations = ConfigurationSelectionPrompt.Ask(
    configurationResult.Configurations,
    keyReader,
    AnsiConsole.Console,
    shutdown.Token);

if (configurations.Count == 0)
    return Volatile.Read(ref exitCode);

var choice = StartupRunPrompt.Ask(
    keyReader,
    AnsiConsole.Console,
    shutdown.Token);

if (choice == StartupRunChoice.Quit)
    return Volatile.Read(ref exitCode);

var settings = GeneratorSettings.Load(
    Path.Combine(context.GeneratorRoot, "appsettings.json"));
var gitHubCredentials = GitHubCredentialsLoader.Load(
    Path.Combine(context.ProjectRoot, "Credentials.json"));
var configurationLoadFailures = ReferenceEquals(configurations, configurationResult.Configurations)
    ? configurationResult.Failures
    : 0;
appConsole.ShowStartup(
    settings.Schedule,
    TimeProvider.System.LocalTimeZone,
    configurations.Count,
    settings.Model);

using var webHandler = new SocketsHttpHandler
{
    AllowAutoRedirect = true,
    AutomaticDecompression = DecompressionMethods.All,
    MaxAutomaticRedirections = 10
};
using var webClient = new HttpClient(webHandler)
{
    Timeout = TimeSpan.FromMinutes(2)
};
webClient.DefaultRequestHeaders.UserAgent.ParseAdd(
    "Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) " +
    "AppleWebKit/537.36 (KHTML, like Gecko) " +
    "Chrome/156.0.0.0 Safari/537.36");

using var modelClient = new HttpClient
{
    BaseAddress = settings.BaseUrl,
    Timeout = Timeout.InfiniteTimeSpan
};
var modelCleanup = new LMStudioRunCleanup(
    modelClient,
    settings,
    appConsole,
    TimeProvider.System);
using var requests = new RemoteRequestPolicy(TimeProvider.System,
    delay => appConsole.Warning($"Received HTTP 429. Retrying in {delay.TotalSeconds:g} seconds."));
await using var scraper = new Agent360PageScraper(appConsole.Warning, requests);
var runner = new GeneratorRunner(
    new WebFeedClient(webClient, requests),
    scraper,
    new LMStudioArticleHydrator(
        modelClient,
        settings),
    new LMStudioIndexPageParser(
        modelClient,
        settings),
    new GitPublisher(
        new ProcessCommandRunner(),
        gitHubCredentials),
    TimeProvider.System,
    appConsole);

try
{
    if (shutdown.IsCancellationRequested)
    {
        appConsole.ApplicationStopped();
        return Volatile.Read(ref exitCode);
    }

    Task RunAsync(GenerationMode mode, CancellationToken cancellationToken)
    {
        return scraper.RunWithCleanupAsync(async () =>
        {
            if (mode != GenerationMode.FeedBuild)
                await appConsole.RunActivityAsync(
                    "Connect browser automation",
                    () => scraper.StartAsync(cancellationToken));

            appConsole.BeginScheduleItem(
                configurations,
                mode);
            var summary = await modelCleanup.RunAsync(() => mode switch
            {
                GenerationMode.HtmlPrep => runner.PrepareHtmlAsync(
                    context,
                    configurations,
                    cancellationToken),
                GenerationMode.FeedBuild => runner.BuildFeedsAsync(
                    context,
                    configurations,
                    cancellationToken),
                _ => runner.RunAsync(
                    context,
                    configurations,
                    cancellationToken)
            });
            var failures = configurationLoadFailures +
                summary.ConfigurationFailures;
            appConsole.CompleteScheduleItem(summary, failures);
        });
    }

    async Task RunChoiceAsync(StartupRunChoice selected, CancellationToken cancellationToken)
    {
        var mode = selected switch
        {
            StartupRunChoice.PrepareHtml => GenerationMode.HtmlPrep,
            StartupRunChoice.BuildRssFeed => GenerationMode.FeedBuild,
            _ => GenerationMode.Full
        };

        if (selected == StartupRunChoice.RunOnSchedule)
        {
            var now = TimeProvider.System.GetUtcNow();
            var nextRun = GeneratorScheduler.GetNextOccurrence(
                settings.Schedule,
                now,
                TimeProvider.System.LocalTimeZone);
            appConsole.ShowNextRun(
                TimeZoneInfo.ConvertTime(
                    nextRun,
                    TimeProvider.System.LocalTimeZone),
                nextRun > now ? nextRun - now : TimeSpan.Zero);
            var scheduler = new GeneratorScheduler(
                TimeProvider.System,
                appConsole);
            await scheduler.RunAsync(
                settings.Schedule,
                token => RunAsync(mode, token),
                false,
                cancellationToken);
        }
        else
            await RunAsync(mode, cancellationToken);
    }

    await new GeneratorMenu(keyReader, AnsiConsole.Console).RunAsync(choice, RunChoiceAsync, shutdown);

    appConsole.ApplicationStopped();
    return Volatile.Read(ref exitCode);
}
catch (OperationCanceledException)
    when (shutdown.IsCancellationRequested)
{
    appConsole.ApplicationStopped();
    return Volatile.Read(ref exitCode);
}
catch (Exception exception)
{
    appConsole.FatalError(exception.Message);
    return 1;
}
