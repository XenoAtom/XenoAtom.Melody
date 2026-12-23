// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using XenoAtom.Melody.Builder.Image;
using XenoAtom.Melody.Builder.Native;

namespace XenoAtom.Melody.Builder.Tests;

/// <summary>The time that an image gets.</summary>
[TestClass]
public sealed class SourceTimeTests
{
    private static readonly Logger s_logger = LogManager.GetLogger("test");

    private readonly string _root = Directory.CreateTempSubdirectory("melody-time-").FullName;

    public TestContext TestContext { get; set; } = null!;

    private string ProjectPath => Path.Combine(_root, "image", "Image.csproj");

    [TestInitialize]
    public void CreateProject() => Directory.CreateDirectory(Path.GetDirectoryName(ProjectPath)!);

    [TestCleanup]
    public void DeleteFolder()
    {
        // git makes its objects read-only.
        foreach (string file in Directory.GetFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_root, recursive: true);
    }

    [TestMethod]
    public async Task Commit_GivesTheTime_AndTheVariableWins()
    {
        await RunGitAsync([], "init", "--quiet");
        await RunGitAsync(new()
        {
            ["GIT_AUTHOR_NAME"] = "Test", ["GIT_AUTHOR_EMAIL"] = "test@example.com", ["GIT_AUTHOR_DATE"] = "2020-01-01T00:00:00Z",
            ["GIT_COMMITTER_NAME"] = "Test", ["GIT_COMMITTER_EMAIL"] = "test@example.com", ["GIT_COMMITTER_DATE"] = "2026-12-23T06:00:00+02:00",
        }, "-c", "commit.gpgsign=false", "commit", "--quiet", "--allow-empty", "--no-verify", "-m", "First");

        Assert.AreEqual(new DateTimeOffset(2026, 12, 23, 4, 0, 0, TimeSpan.Zero), await ReadAsync(null));
        Assert.AreEqual(TimeSpan.Zero, (await ReadAsync("")).Offset, "The file must not depend on the time zone.");
        Assert.AreEqual(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000), await ReadAsync("1800000000"));
    }

    [TestMethod]
    public async Task WithoutCommit_ItIsTheKnownTime()
    {
        // A repository without a commit. A folder without a repository would find the one that contains the folder for temporary files, if there is one.
        await RunGitAsync([], "init", "--quiet");
        Assert.AreEqual(SourceTime.Unknown, await ReadAsync(null));
    }

    [TestMethod]
    [DataRow("yesterday")]
    [DataRow("-1")]
    [DataRow("1800000000.5")]
    [DataRow("99999999999999999")]
    public async Task WrongVariable_IsAnError(string variable)
    {
        InvalidDataException exception = await Assert.ThrowsExactlyAsync<InvalidDataException>(() => ReadAsync(variable));
        Assert.AreEqual($"The environment variable SOURCE_DATE_EPOCH is '{variable}'. It has to be a number of seconds since 1970.", exception.Message);
    }

    private Task<DateTimeOffset> ReadAsync(string? variable) => SourceTime.ReadAsync(ProjectPath, variable, s_logger, TestContext.CancellationToken);

    private Task<string> RunGitAsync(Dictionary<string, string> environment, params string[] arguments) => NativeAotCrossBuilder.RunProcessAsync("git", arguments, _root, environment, TestContext.CancellationToken);
}
