namespace Generator.Tests;

[TestClass]
public sealed class ProjectPathsTests
{
    [TestMethod]
    [DataRow(false, DisplayName = "Generator directory")]
    [DataRow(true, DisplayName = "Trailing directory separator")]
    public void CreateContext_SrcLayout_SeparatesRepositoryAndTemporaryRoots(bool trailingSeparator)
    {
        using var workspace = new TestWorkspace();
        var generatorRoot = Path.Combine(workspace.Root, "src", "Generator");

        var context = ProjectPaths.CreateContext(trailingSeparator
            ? generatorRoot + Path.DirectorySeparatorChar
            : generatorRoot);

        Assert.AreEqual(generatorRoot, context.GeneratorRoot);
        Assert.AreEqual(workspace.Root, context.ProjectRoot);
        Assert.AreEqual(Path.Combine(workspace.Root, "src", "Generator", "Configurations"), context.ConfigurationRoot);
        Assert.AreEqual(Path.Combine(workspace.Root, "src", ".temp"), context.TempRoot);
    }
}
