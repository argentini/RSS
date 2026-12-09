namespace Generator;

public static class ProjectPaths
{
    public static GeneratorContext CreateContext(string generatorRoot)
    {
        generatorRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(generatorRoot));
        var sourceRoot = Directory.GetParent(generatorRoot)?.FullName
            ?? throw new InvalidOperationException("Source folder was not found.");
        var projectRoot = Directory.GetParent(sourceRoot)?.FullName
            ?? throw new InvalidOperationException("RSS project root was not found.");
        return new GeneratorContext(
            generatorRoot,
            projectRoot,
            Path.Combine(generatorRoot, "Configurations"),
            Path.Combine(sourceRoot, ".temp"));
    }

    public static string FindGeneratorRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            if (File.Exists(Path.Combine(
                directory.FullName,
                "Generator.csproj")))
                return directory.FullName;

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException(
            "Generator project folder was not found.");
    }
}
