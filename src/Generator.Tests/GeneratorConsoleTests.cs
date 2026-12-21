using Spectre.Console;

namespace Generator.Tests;

[TestClass]
public sealed class GeneratorConsoleTests
{
    [TestMethod]
    public void ShowStartup_ConfiguredSlots_RendersCleanPlainSchedule()
    {
        using var workspace = new TestWorkspace();
        using var output = new StringWriter();
        var console = CreatePlainConsole(output);
        var generatorConsole = new GeneratorConsole(
            console,
            TimingHistory.Load(
                Path.Combine(workspace.TempRoot, "timings.json")),
            TimeProvider.System);
        var timeZone = TimeZoneInfo.CreateCustomTimeZone(
            "ScheduleZone",
            TimeSpan.FromHours(-4),
            "Schedule Zone",
            "Schedule Zone");

        generatorConsole.ShowStartup(
            [
                new ScheduleItem(
                    DayOfWeek.Monday,
                    new TimeOnly(8, 0)),
                new ScheduleItem(
                    DayOfWeek.Monday,
                    new TimeOnly(19, 0)),
                new ScheduleItem(
                    DayOfWeek.Sunday,
                    new TimeOnly(9, 30))
            ],
            timeZone,
            2,
            "local-model");

        var text = output.ToString();
        StringAssert.Contains(text, "Run settings");
        StringAssert.Contains(text, "Monday");
        StringAssert.Contains(text, "08:00");
        StringAssert.Contains(text, "19:00");
        StringAssert.Contains(text, "Sunday");
        StringAssert.Contains(text, "09:30");
        StringAssert.Contains(text, "Schedule Zone");
        Assert.DoesNotContain("\u001b", text);
    }

    [TestMethod]
    public void ShowNextRun_QuitKeys_RendersBothBindings()
    {
        using var workspace = new TestWorkspace();
        using var output = new StringWriter();
        var generatorConsole = new GeneratorConsole(
            CreatePlainConsole(output),
            TimingHistory.Load(
                Path.Combine(workspace.TempRoot, "timings.json")),
            TimeProvider.System);

        generatorConsole.ShowNextRun(
            new DateTimeOffset(2026, 10, 31, 8, 0, 0, TimeSpan.Zero),
            TimeSpan.FromMinutes(5));

        StringAssert.Contains(
            output.ToString(),
            "Q / Escape quits");
    }

    [TestMethod]
    public async Task RunPhaseAsync_KnownHistory_RendersStepAndRunEtas()
    {
        using var workspace = new TestWorkspace();
        using var output = new StringWriter();
        var history = TimingHistory.Load(
            Path.Combine(workspace.TempRoot, "timings.json"));

        for (var index = 0;
            index < Enum.GetValues<GenerationPhase>().Length;
            index++)
        {
            history.Record(
                (GenerationPhase)index,
                TimeSpan.FromSeconds(2));
        }

        var generatorConsole = new GeneratorConsole(
            CreatePlainConsole(output),
            history,
            TimeProvider.System);
        var configuration = workspace.CreateConfiguration("FeedOne");
        generatorConsole.BeginScheduleItem([configuration]);

        await generatorConsole.RunPhaseAsync(
            GenerationPhase.Prepare,
            configuration.Name,
            1,
            progress =>
            {
                progress.Report(1, "ready");
                return Task.FromResult(true);
            });

        var text = output.ToString();
        StringAssert.Contains(text, "→ Prepare workspace");
        StringAssert.Contains(text, "step ETA 2s");
        StringAssert.Contains(text, "run ETA 18s");
        Assert.DoesNotContain("Schedule item", text);
        Assert.DoesNotContain("\u001b", text);
    }

    [TestMethod]
    public async Task RunPhaseAsync_WriteThenPublish_RendersFeedCompletionBeforeUnnumberedPublish()
    {
        using var workspace = new TestWorkspace();
        using var output = new StringWriter();
        var timeProvider = new ManualTimeProvider();
        var generatorConsole = new GeneratorConsole(
            CreatePlainConsole(output),
            TimingHistory.Load(
                Path.Combine(workspace.TempRoot, "timings.json")),
            timeProvider);
        var configuration = workspace.CreateConfiguration("FeedOne");
        generatorConsole.BeginFeed(configuration.Name, 1, 1);
        timeProvider.Advance(TimeSpan.FromSeconds(61));

        await generatorConsole.RunPhaseAsync(
            GenerationPhase.Write,
            configuration.Name,
            1,
            _ => Task.FromResult(true));
        await generatorConsole.RunPhaseAsync(
            GenerationPhase.Publish,
            "",
            1,
            _ => Task.FromResult(true));

        var text = output.ToString();
        var lines = text.Split(
            Environment.NewLine,
            StringSplitOptions.RemoveEmptyEntries);
        var writeIndex = Array.FindLastIndex(
            lines,
            line => line.Contains(
                "✓ Write feed",
                StringComparison.Ordinal));
        Assert.IsGreaterThan(-1, writeIndex);
        Assert.AreEqual("✓ Feed processed • 2m", lines[writeIndex + 1]);
        StringAssert.Contains(text, "✓ Publish feeds");
        Assert.DoesNotContain("/7", text);
        Assert.DoesNotContain("6/6 Publish changes", text);
    }

    [TestMethod]
    public void FeedFailed_AfterBeginFeed_RendersElapsedTime()
    {
        using var workspace = new TestWorkspace();
        using var output = new StringWriter();
        var timeProvider = new ManualTimeProvider();
        var generatorConsole = new GeneratorConsole(
            CreatePlainConsole(output),
            TimingHistory.Load(
                Path.Combine(workspace.TempRoot, "timings.json")),
            timeProvider);
        generatorConsole.BeginFeed("FeedOne", 1, 1);
        timeProvider.Advance(TimeSpan.FromSeconds(30));

        generatorConsole.FeedFailed("FeedOne", "broken");

        StringAssert.Contains(
            output.ToString(),
            "Feed failed: FeedOne broken • 30s");
    }

    [TestMethod]
    public async Task RunPhaseAsync_MissingHistory_RendersEstimatingEtas()
    {
        using var workspace = new TestWorkspace();
        using var output = new StringWriter();
        var generatorConsole = new GeneratorConsole(
            CreatePlainConsole(output),
            TimingHistory.Load(
                Path.Combine(workspace.TempRoot, "timings.json")),
            TimeProvider.System);
        var configuration = workspace.CreateConfiguration("FeedOne");
        generatorConsole.BeginScheduleItem([configuration]);

        await generatorConsole.RunPhaseAsync(
            GenerationPhase.Prepare,
            configuration.Name,
            1,
            progress =>
            {
                progress.Report(1);
                return Task.FromResult(true);
            });

        StringAssert.Contains(
            output.ToString(),
            "step ETA estimating • run ETA estimating");
    }

    [TestMethod]
    public async Task RunPhaseAsync_InteractiveConsole_RendersSpinnerAndColor()
    {
        using var workspace = new TestWorkspace();
        using var output = new StringWriter();
        var history = TimingHistory.Load(
            Path.Combine(workspace.TempRoot, "timings.json"));
        var generatorConsole = new GeneratorConsole(
            CreateInteractiveConsole(output),
            history,
            TimeProvider.System);
        var configuration = workspace.CreateConfiguration("FeedOne");
        generatorConsole.BeginScheduleItem([configuration]);

        await generatorConsole.RunPhaseAsync(
            GenerationPhase.Resolve,
            configuration.Name,
            2,
            async progress =>
            {
                progress.Report(1, "first article");
                await Task.Delay(200);
                progress.Report(2, "second article");
                return true;
            });

        var text = output.ToString();
        Assert.Contains("\u001b[", text);
        Assert.IsGreaterThan(
            -1,
            text.IndexOfAny("⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏".ToCharArray()));
        StringAssert.Contains(text, "step ETA");
        StringAssert.Contains(text, "run ETA");
    }

    [TestMethod]
    [DataRow(0.5, "<1s", DisplayName = "Subsecond")]
    [DataRow(30, "30s", DisplayName = "Seconds")]
    [DataRow(61, "2m", DisplayName = "Minutes rounded upward")]
    [DataRow(3601, "1h 1m", DisplayName = "Hour remainder rounded upward")]
    [DataRow(3660, "1h 1m", DisplayName = "Hours and minutes")]
    public void FormatDuration_ElapsedTime_ReturnsRelativeEta(
        double seconds,
        string expected)
    {
        var actual = GeneratorConsole.FormatDuration(
            TimeSpan.FromSeconds(seconds));

        Assert.AreEqual(expected, actual);
    }

    [TestMethod]
    public async Task BeginPass_FullRun_ShowsPassFeedArticleCountsAndSavedStatus()
    {
        using var workspace = new TestWorkspace();
        using var output = new StringWriter();
        var time = new ManualTimeProvider();
        var generatorConsole = new GeneratorConsole(CreatePlainConsole(output),
            TimingHistory.Load(Path.Combine(workspace.TempRoot, "timings.json")), time);
        var configuration = workspace.CreateConfiguration("News");
        generatorConsole.BeginScheduleItem([configuration]);
        generatorConsole.BeginPass(GenerationPass.Download);
        generatorConsole.BeginFeed("News", 1, 1);
        time.Advance(TimeSpan.FromSeconds(3));
        generatorConsole.FeedDownloadCompleted("News", 2);
        generatorConsole.BeginPass(GenerationPass.Process);
        generatorConsole.BeginFeed("News", 1, 1);

        await generatorConsole.RunPhaseAsync(GenerationPhase.Hydrate, "News", 2, progress =>
        {
            progress.Report(2, "article 02 ready");
            time.Advance(TimeSpan.FromSeconds(2));
            return Task.FromResult(true);
        });

        var text = output.ToString();
        var firstPass = text.IndexOf("Step 1/2", StringComparison.Ordinal);
        Assert.IsGreaterThan(-1, firstPass);
        var secondPass = text.IndexOf("Step 2/2", StringComparison.Ordinal);
        Assert.IsGreaterThan(firstPass, secondPass);
        Assert.IsGreaterThan(firstPass, text.IndexOf("HTML ready", StringComparison.Ordinal));
        Assert.IsLessThan(secondPass, text.IndexOf("HTML ready", StringComparison.Ordinal));
        StringAssert.Contains(text, "Feed 1/1  News");
        StringAssert.Contains(text, "✓ HTML ready • 2 articles saved • 3s");
        StringAssert.Contains(text, "HTML prep finished; using saved files.");
        StringAssert.Contains(text, "Parse saved HTML to JSON • articles 1/2");
        StringAssert.Contains(text, "✓ Parse saved HTML to JSON • 2/2 articles • article 02 ready • 2s");
        Assert.DoesNotContain("\u001b", text);
    }

    [TestMethod]
    [DataRow(GenerationMode.Full, DisplayName = "Resume infers saved-file mode")]
    [DataRow(GenerationMode.FeedBuild, DisplayName = "Step two plans only feed building")]
    public async Task BeginPass_Resume_SkipsDownloadPassAndItsEta(GenerationMode mode)
    {
        using var workspace = new TestWorkspace();
        using var output = new StringWriter();
        var history = TimingHistory.Load(Path.Combine(workspace.TempRoot, "timings.json"));
        foreach (var phase in Enum.GetValues<GenerationPhase>())
            history.Record(phase, TimeSpan.FromSeconds(2));
        var generatorConsole = new GeneratorConsole(CreatePlainConsole(output), history, TimeProvider.System);
        var configuration = workspace.CreateConfiguration("News");
        generatorConsole.BeginScheduleItem([configuration], mode);
        generatorConsole.BeginPass(GenerationPass.Process);

        await generatorConsole.RunPhaseAsync(GenerationPhase.Prepare, "News", 1,
            _ => Task.FromResult(true));

        var text = output.ToString();
        Assert.DoesNotContain("Step 1/2", text);
        StringAssert.Contains(text, "Step 2/2");
        StringAssert.Contains(text, "Download step skipped; using saved files.");
        StringAssert.Contains(text, "→ Load saved articles • step ETA 2s • run ETA 10s");
    }

    [TestMethod]
    public async Task BeginScheduleItem_HtmlPrep_ShowsPrepCountsAndExcludesBuildEta()
    {
        using var workspace = new TestWorkspace();
        using var output = new StringWriter();
        var history = TimingHistory.Load(Path.Combine(workspace.TempRoot, "timings.json"));
        foreach (var phase in Enum.GetValues<GenerationPhase>())
            history.Record(phase, TimeSpan.FromSeconds(2));
        var generatorConsole = new GeneratorConsole(CreatePlainConsole(output), history, TimeProvider.System);
        var configuration = workspace.CreateConfiguration("News");
        generatorConsole.BeginScheduleItem([configuration], GenerationMode.HtmlPrep);
        generatorConsole.BeginPass(GenerationPass.Download);
        generatorConsole.BeginFeed("News", 1, 1);

        await generatorConsole.RunPhaseAsync(GenerationPhase.Prepare, "News", 1,
            _ => Task.FromResult(true));
        generatorConsole.FeedDownloadCompleted("News", 1);
        await generatorConsole.RunPhaseAsync(GenerationPhase.Download, "News", 1,
            _ => Task.FromResult(true));
        await generatorConsole.RunPhaseAsync(GenerationPhase.Render, "News", 2, progress =>
        {
            progress.Report(1);
            return Task.FromResult(true);
        });
        generatorConsole.CompleteScheduleItem(new RunSummary(1, 1, 0, 0), 0);

        var text = output.ToString();
        StringAssert.Contains(text, "→ Prepare workspace • step ETA 2s • run ETA 10s");
        StringAssert.Contains(text, "→ Load source page or feed • step ETA 2s • run ETA 8s");
        Assert.Contains("✓ Download and clean HTML • 1/2 articles", text);
        StringAssert.Contains(text, "HTML prep complete");
        StringAssert.Matches(text, new System.Text.RegularExpressions.Regex(@"Feeds prepared\s+1"));
        StringAssert.Matches(text, new System.Text.RegularExpressions.Regex(@"HTML files\s+1"));
        StringAssert.Contains(text, "Choose option 4 to build RSS feeds.");
        Assert.DoesNotContain("Step 2/2", text);
        Assert.DoesNotContain("Items", text);
    }

    private static IAnsiConsole CreatePlainConsole(TextWriter output)
    {
        return AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.No,
            Out = new AnsiConsoleOutput(output)
        });
    }

    private static IAnsiConsole CreateInteractiveConsole(TextWriter output)
    {
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.Yes,
            ColorSystem = ColorSystemSupport.Standard,
            Interactive = InteractionSupport.Yes,
            Out = new AnsiConsoleOutput(output)
        });
        console.Profile.Width = 120;
        console.Profile.Height = 40;
        return console;
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            return timestamp;
        }

        public void Advance(TimeSpan duration)
        {
            timestamp += duration.Ticks;
        }
    }
}
