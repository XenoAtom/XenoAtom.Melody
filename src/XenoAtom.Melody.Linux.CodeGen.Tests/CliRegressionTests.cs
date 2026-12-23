using XenoAtom.CommandLine;

namespace XenoAtom.Melody.Linux.CodeGen.Tests;

[TestClass]
public sealed class CliRegressionTests
{
    [TestMethod]
    [DataRow("generate")]
    [DataRow("verify")]
    [DataRow("export-json")]
    public async Task Cli_RequiresBothOptionsAndRejectsExtraArguments(string command)
    {
        var app = Program.BuildCommandApp();
        using var output = new StringWriter();
        using var error = new StringWriter();
        var config = new CommandRunConfig { Out = output, Error = error };
        Assert.AreEqual(1, await app.RunAsync([command], config));
        Assert.AreEqual(1, await app.RunAsync([command, "--specs", RepositoryPaths.GetSpecsDirectory()], config));
        Assert.AreEqual(1, await app.RunAsync([command, "--unexpected"], config));
        string destination = Path.Combine(RepositoryPaths.GetRepositoryRoot(), "src", "XenoAtom.Melody.Linux.CodeGen.Tests",
            "obj", $"unexpected-{Guid.NewGuid():N}");
        try
        {
            Assert.AreEqual(1, await app.RunAsync([command, "--specs", RepositoryPaths.GetSpecsDirectory(),
                command == "verify" ? "--repo" : "--out",
                command == "verify" ? RepositoryPaths.GetRepositoryRoot() : destination, "extra"], config));
        }
        finally
        {
            if (Directory.Exists(destination)) Directory.Delete(destination, recursive: true);
            if (File.Exists(destination)) File.Delete(destination);
        }
    }

    [TestMethod]
    [DataRow("generate")]
    [DataRow("verify")]
    [DataRow("export-json")]
    public async Task Cli_ReportsIoFailuresToConfiguredErrorWriter(string command)
    {
        using var error = new StringWriter();
        int result = await Program.BuildCommandApp().RunAsync(
            [command, "--specs", Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
                command == "verify" ? "--repo" : "--out", "unused"],
            new CommandRunConfig { Out = TextWriter.Null, Error = error });
        Assert.AreEqual(1, result);
        StringAssert.Contains(error.ToString(), "ERROR:");
    }

    [TestMethod]
    public async Task Cli_ReusedAppDoesNotReuseOptionsAfterHelpOrErrors()
    {
        var app = Program.BuildCommandApp();
        var config = new CommandRunConfig { Out = TextWriter.Null, Error = TextWriter.Null };
        Assert.AreEqual(0, await app.RunAsync(["verify", "--specs", RepositoryPaths.GetSpecsDirectory(),
            "--repo", RepositoryPaths.GetRepositoryRoot(), "--help"], config));
        Assert.AreEqual(1, await app.RunAsync(["verify"], config));
        Assert.AreEqual(1, await app.RunAsync(["verify", "--specs", RepositoryPaths.GetSpecsDirectory(),
            "--repo", RepositoryPaths.GetRepositoryRoot(), "extra"], config));
        Assert.AreEqual(1, await app.RunAsync(["verify"], config));
    }

    [TestMethod]
    [DataRow("generate")]
    [DataRow("verify")]
    [DataRow("export-json")]
    public async Task Cli_HelpDoesNotRequirePaths(string command)
    {
        Assert.AreEqual(0, await Program.BuildCommandApp().RunAsync([command, "--help"],
            new CommandRunConfig { Out = TextWriter.Null, Error = TextWriter.Null }));
    }
}
