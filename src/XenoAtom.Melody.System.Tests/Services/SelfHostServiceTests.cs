// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>The paired PC changes the sources on the machine and has them compiled, with a fake SDK.</summary>
[TestClass]
public sealed class SelfHostServiceTests : IBuildProcessRunner
{
    private readonly DeploymentFolders _folders = new();
    private Func<CancellationToken, Task<BuildProcessResult>> _build = static _ => Task.FromResult(new BuildProcessResult(0, "It works.", false));

    public TestContext TestContext { get; set; } = null!;

    private string Sources => $"{_folders.Melody}/src";

    [TestCleanup]
    public void Cleanup() => _folders.Dispose();

    [TestMethod]
    public async Task Files_AreWrittenAndListed()
    {
        await using DeploymentMachine machine = await StartAsync();
        ISelfHost developer = Open(machine);
        Assert.IsEmpty(await ListAsync(developer), "A machine without sources is no error.");

        await developer.WriteFilesAsync([_folders.Store("System/Program.cs", "one"), _folders.Store("Directory.Build.props", "<Project/>")], TestContext.CancellationToken);
        Directory.CreateDirectory($"{Sources}/System/obj");
        File.WriteAllText($"{Sources}/System/obj/project.assets.json", "What a build writes is no source.");
        DeployedFile changed = _folders.Store("System/Program.cs", "two"), added = _folders.Store("System/New/File.cs", "three");
        await developer.WriteFilesAsync([changed, added], TestContext.CancellationToken);

        Assert.AreSequenceEqual([_folders.Store("Directory.Build.props", "<Project/>"), added, changed], await ListAsync(developer));
        Assert.AreEqual("two", File.ReadAllText($"{Sources}/System/Program.cs"));
        Assert.AreSequenceEqual(["src"], Directory.GetDirectories(_folders.Melody).Select(static folder => Path.GetFileName(folder)));
        if (!OperatingSystem.IsWindows()) Assert.IsTrue(File.GetUnixFileMode(Sources).HasFlag(UnixFileMode.OtherExecute) && File.GetUnixFileMode($"{Sources}/System/New/File.cs").HasFlag(UnixFileMode.OtherRead), "The worker is another user.");
    }

    [TestMethod]
    public async Task WrongFiles_ChangeNothing()
    {
        await using DeploymentMachine machine = await StartAsync();
        ISelfHost developer = Open(machine);
        DeployedFile good = _folders.Store("good.cs", "good");
        await developer.WriteFilesAsync([_folders.Store("a/b.cs", "one")], TestContext.CancellationToken);

        await AssertRefusedAsync(JsonRpcErrorCodes.InvalidParams, "no files");
        await AssertRefusedAsync(JsonRpcErrorCodes.InvalidParams, "'../escape.cs' is not possible", good, good with { Path = "../escape.cs" });
        await AssertRefusedAsync(JsonRpcErrorCodes.InvalidParams, "has to be relative", good, good with { Path = "/etc/passwd" });
        await AssertRefusedAsync(JsonRpcErrorCodes.InvalidParams, "is there twice", good, good);
        await AssertRefusedAsync(JsonRpcErrorCodes.InvalidParams, "One call can write 16 MiB", good, good with { Path = "large.cs", Length = DeploymentCheck.MaxSourcesSize });
        await AssertRefusedAsync(JsonRpcErrorCodes.WrongState, "cannot be opened", good, new DeployedFile("missing.cs", new string('0', 64), 4));
        await AssertRefusedAsync(JsonRpcErrorCodes.WrongState, "fewer than the 5 bytes", good, good with { Path = "short.cs", Length = 5 });
        await AssertRefusedAsync(JsonRpcErrorCodes.WrongState, "'a' is a folder on the machine", good, good with { Path = "a" });
        await AssertRefusedAsync(JsonRpcErrorCodes.WrongState, "'a/b.cs' is a file on the machine", good, good with { Path = "a/b.cs/c.cs" });

        // The content changes between the check of the PC and the copy.
        machine.OnOpen = static content => new MemoryStream([.. content.Select(static value => (byte)(value + 1))]);
        await AssertRefusedAsync(JsonRpcErrorCodes.WrongState, "has the SHA-256", good);

        async Task AssertRefusedAsync(int code, string expected, params DeployedFile[] files)
        {
            JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => developer.WriteFilesAsync(files, TestContext.CancellationToken));
            Assert.AreEqual(code, exception.Code, exception.Message);
            Assert.Contains(expected, exception.Message);
            Assert.AreSequenceEqual(["a/b.cs"], (await ListAsync(developer)).Select(static file => file.Path), expected);
            Assert.AreSequenceEqual(["src"], Directory.GetDirectories(_folders.Melody).Select(static folder => Path.GetFileName(folder)), expected);
        }
    }

    [TestMethod]
    public async Task LinkInTheSources_IsRefused()
    {
        if (OperatingSystem.IsWindows()) Assert.Inconclusive("An ordinary user of Windows cannot create a link.");
        await using DeploymentMachine machine = await StartAsync();
        ISelfHost developer = Open(machine);
        await developer.WriteFilesAsync([_folders.Store("a.cs", "one")], TestContext.CancellationToken);
        string outside = Directory.CreateDirectory($"{_folders.Melody}/outside").FullName;
        Directory.CreateSymbolicLink($"{Sources}/link", outside);

        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => developer.WriteFilesAsync([_folders.Store("link/b.cs", "two")], TestContext.CancellationToken));
        Assert.Contains("must not contain links", exception.Message);
        Assert.IsEmpty(Directory.GetFileSystemEntries(outside));
        Assert.Contains("must not contain links", (await Assert.ThrowsExactlyAsync<JsonRpcException>(() => ListAsync(developer))).Message);
    }

    [TestMethod]
    public async Task Rebuild_StartsTheNewGeneration()
    {
        await using DeploymentMachine machine = await StartAsync();
        ISelfHost developer = Open(machine);
        Assert.IsTrue((await developer.TestSdkAsync(TestContext.CancellationToken)).Succeeded);
        RebuildResult without = await developer.RebuildAsync(TestContext.CancellationToken);
        Assert.IsFalse(without.Succeeded);
        Assert.AreEqual("The machine has no sources.", without.Output);

        await developer.WriteFilesAsync([_folders.Store("Program.cs", "one")], TestContext.CancellationToken);
        _build = static _ => Task.FromResult(new BuildProcessResult(1, "error CS1002", false));
        RebuildResult wrong = await developer.RebuildAsync(TestContext.CancellationToken);
        Assert.IsFalse(wrong.Succeeded);
        Assert.IsNull(wrong.Generation);
        Assert.Contains("error CS1002", wrong.Output);
        Assert.IsEmpty(machine.Started);

        _build = static _ => Task.FromResult(new BuildProcessResult(0, "It works.", false));
        RebuildResult result = await developer.RebuildAsync(TestContext.CancellationToken);
        Assert.IsTrue(result.Succeeded, result.Output);
        Assert.Contains("It works.", result.Output);
        Assert.AreSequenceEqual([$"{result.Generation} for melody.devlink"], machine.Started);
        Assert.IsTrue(_folders.OpenGenerations().IsGenerationDirectoryValid(result.Generation!, GenerationStore.SystemFiles));

        // The new System has these sources, so there is nothing to start.
        await using DeploymentMachine next = await StartAsync(result.Generation!);
        RebuildResult again = await Open(next).RebuildAsync(TestContext.CancellationToken);
        Assert.IsTrue(again.Succeeded);
        Assert.AreEqual(result.Generation, again.Generation);
        Assert.IsEmpty(next.Started);
    }

    [TestMethod]
    public async Task Rebuild_DoesNotCutAnotherChange()
    {
        await using DeploymentMachine machine = await StartAsync();
        ISelfHost developer = Open(machine);
        await developer.WriteFilesAsync([_folders.Store("Program.cs", "one")], TestContext.CancellationToken);
        _build = static _ => Task.FromResult(new BuildProcessResult(0, "It works.", false));
        ChangeGate.Pass other = await machine.Harness.RunAsync(_ => machine.Gate.Enter("Something else runs.", 1));

        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => developer.RebuildAsync(TestContext.CancellationToken));
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, exception.Code);
        Assert.Contains("is compiled, and does not start yet. Something else runs.", exception.Message);
        Assert.IsEmpty(machine.Started);

        await machine.Harness.RunAsync(_ => other.Dispose());
        RebuildResult result = await developer.RebuildAsync(TestContext.CancellationToken);
        Assert.AreSequenceEqual([$"{result.Generation} for melody.devlink"], machine.Started);
    }

    /// <summary>The build reads the sources for a minute, and a caller does not wait that long.</summary>
    [TestMethod]
    public async Task SourcesInUse_AreNotChanged()
    {
        await using DeploymentMachine machine = await StartAsync();
        ISelfHost developer = Open(machine);
        await developer.WriteFilesAsync([_folders.Store("Program.cs", "one")], TestContext.CancellationToken);
        var started = new TaskCompletionSource();
        var end = new TaskCompletionSource<BuildProcessResult>();
        _build = _ => { started.TrySetResult(); return end.Task; };
        Task<RebuildResult> build = developer.RebuildAsync(TestContext.CancellationToken);
        await started.Task.WaitAsync(DeploymentMachine.Timeout, TestContext.CancellationToken);

        JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => developer.WriteFilesAsync([_folders.Store("Program.cs", "two")], TestContext.CancellationToken));
        Assert.AreEqual(JsonRpcErrorCodes.WrongState, exception.Code);
        Assert.Contains("Try again when that has ended", exception.Message);

        end.SetResult(new BuildProcessResult(0, "", false));
        Assert.IsTrue((await build).Succeeded);
        await developer.WriteFilesAsync([_folders.Store("Program.cs", "two")], TestContext.CancellationToken);
    }

    [TestMethod]
    public async Task EndOfTheCall_EndsTheBuild()
    {
        await using DeploymentMachine machine = await StartAsync();
        ISelfHost developer = Open(machine);
        await developer.WriteFilesAsync([_folders.Store("Program.cs", "one")], TestContext.CancellationToken);
        var ended = new TaskCompletionSource();
        using var cancellation = new CancellationTokenSource();
        _build = async cancellationToken =>
        {
            cancellation.Cancel();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            finally
            {
                ended.SetResult();
            }
            return new BuildProcessResult(0, "", false);
        };
        await Assert.ThrowsAsync<OperationCanceledException>(() => developer.RebuildAsync(cancellation.Token));
        await ended.Task.WaitAsync(DeploymentMachine.Timeout, TestContext.CancellationToken);
        Assert.IsEmpty(machine.Started);
    }

    [TestMethod]
    public async Task EndOfTheCall_EndsAPendingSourceCopy()
    {
        await using DeploymentMachine machine = await StartAsync();
        ISelfHost developer = Open(machine);
        var opening = new TaskCompletionSource<CancellationToken>();
        var finish = new TaskCompletionSource<Stream>();
        var ended = new TaskCompletionSource();
        using var cancellation = new CancellationTokenSource();
        machine.OnOpenAsync = async token =>
        {
            opening.SetResult(token);
            try { return await finish.Task.WaitAsync(token); }
            finally { ended.SetResult(); }
        };
        Task write = developer.WriteFilesAsync([_folders.Store("Program.cs", "one")], cancellation.Token);
        try
        {
            CancellationToken token = await opening.Task.WaitAsync(DeploymentMachine.Timeout, TestContext.CancellationToken);
            Assert.IsTrue(token.CanBeCanceled, "A pending file open must not outlive the caller and keep the sources locked.");
            await cancellation.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => write);
            await ended.Task.WaitAsync(DeploymentMachine.Timeout, TestContext.CancellationToken);
            Assert.IsFalse((await developer.RebuildAsync(TestContext.CancellationToken)).Succeeded, "The write has released the build lock without committing.");
            Assert.IsEmpty(await ListAsync(developer));
        }
        finally
        {
            finish.TrySetResult(new MemoryStream(Encoding.UTF8.GetBytes("one")));
            await write.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    async Task<BuildProcessResult> IBuildProcessRunner.RunAsync(BuildProcessInvocation invocation, CancellationToken cancellationToken)
    {
        if (invocation.Arguments[0] != "build") return new BuildProcessResult(0, "", false);
        BuildProcessResult result = await _build(cancellationToken);
        if (result.ExitCode != 0) return result;
        string output = invocation.Arguments[invocation.Arguments.ToList().IndexOf("-o") + 1];
        foreach (string file in GenerationStore.SystemFiles) File.WriteAllText(Path.Combine(output, file), "compiled", Encoding.ASCII);
        return result;
    }

    private Task<DeploymentMachine> StartAsync(string generation = "image")
    {
        string dotnet = Path.GetDirectoryName(_folders.ImageFrameworks)! + "/dotnet";
        Directory.CreateDirectory($"{dotnet}/sdk/11.0.101");
        Directory.CreateDirectory(_folders.Melody);
        var options = new BuildWorkerOptions { SourceDirectory = Sources, WorkRootDirectory = $"{dotnet}/obj", DotnetRoot = dotnet };
        return DeploymentMachine.StartAsync(_folders, generation, compiler: new SystemCompiler(generation, _folders.OpenGenerations(), options, this));
    }

    private static ISelfHost Open(DeploymentMachine machine) => machine.Open("melody.selfhost").GetClient<ISelfHost>();

    private async Task<DeployedFile[]> ListAsync(ISelfHost developer)
    {
        var files = new List<DeployedFile>();
        await foreach (DeployedFile file in developer.ListFilesAsync(TestContext.CancellationToken)) files.Add(file);
        return [.. files];
    }
}
