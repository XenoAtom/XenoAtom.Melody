// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using System.Text.Json;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

/// <summary>Compiling System on the machine, with a fake SDK.</summary>
[TestClass]
public sealed class SystemCompilerTests : IBuildProcessRunner
{
    private readonly string _root = Directory.CreateTempSubdirectory("melody-compiler-").FullName;
    private readonly List<string> _started = [];
    private readonly GenerationStore _generations;
    private readonly BuildWorkerOptions _options;
    private int _builds;
    private int _running;
    private Func<CancellationToken, Task<BuildProcessResult>>? _build;
    private Func<BuildProcessInvocation, BuildProcessResult>? _step;

    public SystemCompilerTests()
    {
        _generations = new GenerationStore(Path.Combine(_root, "bin"));
        _options = new BuildWorkerOptions { SourceDirectory = Path.Combine(_root, "src"), WorkRootDirectory = Path.Combine(_root, "obj"), DotnetRoot = Path.Combine(_root, "dotnet") };
        Directory.CreateDirectory(Path.Combine(_options.DotnetRoot, "sdk", "11.0.101"));
        Change("one");
    }

    public TestContext TestContext { get; set; } = null!;

    private string Sources => new IsolatedBuildWorker(_options, _generations).ComputeGenerationId()!;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public async Task ChangedSources_StartWhenThisGenerationIsConfirmed()
    {
        int asked = 0;
        await Compiler("image").CompileChangesAsync(() => { Assert.IsEmpty(_started); return ++asked == 3; }, _started.Add, TestContext.CancellationToken);
        CollectionAssert.AreEqual(new[] { Sources }, _started);
        Assert.IsTrue(_generations.TryStartNext(Sources, GenerationStore.SystemFiles), "PID 1 can start it.");
        Assert.AreEqual(1, _builds);

        // It has these sources.
        await Compiler(Sources).CompileChangesAsync(static () => true, _started.Add, TestContext.CancellationToken);
        Assert.HasCount(1, _started);
        Assert.AreEqual(1, _builds);

        // The machine was switched off before it started, so it is only started.
        await Compiler("image").CompileChangesAsync(static () => true, _started.Add, TestContext.CancellationToken);
        Assert.HasCount(2, _started);
        Assert.AreEqual(1, _builds);
    }

    [TestMethod]
    public async Task GenerationThatFailed_DoesNotStartAgainByItself()
    {
        SystemCompiler image = Compiler("image");
        await image.CompileChangesAsync(static () => true, _started.Add, TestContext.CancellationToken);
        string failed = _started[0];
        Assert.IsTrue(_generations.TryStartNext(failed));
        while (_generations.SelectGenerationToLaunch().GenerationId == failed) _generations.RecordLaunchFailure(failed, "It does not start.");

        // Without this, the machine would change between the two for ever.
        await image.CompileChangesAsync(static () => true, _started.Add, TestContext.CancellationToken);
        CollectionAssert.AreEqual(new[] { failed }, _started);
        Assert.AreEqual(failed, (await image.CompileAsync(TestContext.CancellationToken)).Generation, "Somebody asks for it.");

        Change("two");
        await image.CompileChangesAsync(static () => true, _started.Add, TestContext.CancellationToken);
        CollectionAssert.AreEqual(new[] { failed, Sources }, _started);
    }

    [TestMethod]
    [DataRow("sources")]
    [DataRow("sdk")]
    [DataRow("error")]
    [DataRow("exception")]
    public async Task WithoutAResult_ThisGenerationStays(string missing)
    {
        if (missing == "sources") Directory.Delete(_options.SourceDirectory, recursive: true);
        if (missing == "sdk") Directory.Delete(_options.DotnetRoot, recursive: true);
        _build = missing == "exception" ? static _ => throw new IOException("no memory") : static _ => Task.FromResult(new BuildProcessResult(1, "error CS1002", false));

        SystemCompiler compiler = Compiler("image");
        await compiler.CompileChangesAsync(static () => true, _started.Add, TestContext.CancellationToken);
        Assert.IsEmpty(_started);
        RebuildResult result = await compiler.CompileAsync(TestContext.CancellationToken);
        Assert.IsFalse(result.Succeeded);
        Assert.IsNull(result.Generation);
        Assert.Contains(missing switch { "sources" => "no sources", "sdk" => "no .NET SDK", "error" => "CS1002", _ => "no memory" }, result.Output);
    }

    /// <summary>A message between the machine and the PC has at most 64 KiB, and the errors are at the end.</summary>
    [TestMethod]
    public async Task LongOutput_KeepsItsEnd()
    {
        _build = static _ => Task.FromResult(new BuildProcessResult(1, new string('é', SystemCompiler.MaxOutputBytes) + " error CS1002", false));
        RebuildResult result = await Compiler("image").CompileAsync(TestContext.CancellationToken);
        Assert.IsTrue(Encoding.UTF8.GetByteCount(result.Output) is <= SystemCompiler.MaxOutputBytes and > SystemCompiler.MaxOutputBytes - 4);
        Assert.StartsWith("é", result.Output);
        Assert.Contains("error CS1002", result.Output);
    }

    [TestMethod]
    public async Task EscapedOutput_FitsInOneMessage()
    {
        _build = static _ => Task.FromResult(new BuildProcessResult(1, new string('<', SystemCompiler.MaxOutputBytes) + " error CS1002", false));
        RebuildResult result = await Compiler("image").CompileAsync(TestContext.CancellationToken);
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(result, SelfHostJson.Default.RebuildResult);
        Assert.IsLessThan(64 * 1024 - 1024, json.Length, "The result must leave room for the JSON-RPC envelope.");
        Assert.Contains("error CS1002", result.Output);
        Assert.EndsWith("Restore step failed with exit code 1.", result.Output);
    }

    [TestMethod]
    public async Task Builds_RunOneAfterTheOther()
    {
        _build = async cancellationToken =>
        {
            Assert.AreEqual(1, Interlocked.Increment(ref _running));
            await Task.Delay(20, cancellationToken);
            Interlocked.Decrement(ref _running);
            return new BuildProcessResult(0, "", false);
        };
        SystemCompiler compiler = Compiler("image");
        RebuildResult[] results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => compiler.CompileAsync(TestContext.CancellationToken)));
        Assert.IsTrue(Array.TrueForAll(results, result => result.Succeeded && result.Generation == Sources), string.Join('\n', results.Select(static result => result.Output)));
        Assert.AreEqual(1, _builds);
    }

    [TestMethod]
    [DataRow("Restore")]
    [DataRow("Build")]
    [DataRow("Run")]
    [DataRow("")]
    public async Task SdkTest_TellsWhichStepFails(string failing)
    {
        // It needs no sources.
        Directory.Delete(_options.SourceDirectory, recursive: true);
        string[] steps = ["Restore", "Build", "Run"];
        var calls = new List<string>();
        _step = invocation =>
        {
            string name = steps[calls.Count];
            calls.Add(name);
            Assert.AreEqual(name, invocation.Arguments[0] switch { "restore" => "Restore", "build" => "Build", _ => "Run" });
            Assert.IsEmpty(invocation.ReadOnlyPaths);
            Assert.StartsWith(Assert.ContainsSingle(invocation.WritablePaths), invocation.WorkingDirectory);
            Assert.IsTrue(File.Exists(Path.Combine(invocation.WorkingDirectory, "Program.cs")));
            return name == failing ? new BuildProcessResult(1, "no memory", false) : new BuildProcessResult(0, $"{name} is fine.", false);
        };

        SdkTestResult result = await Compiler("image").TestSdkAsync(TestContext.CancellationToken);
        Assert.AreEqual(failing.Length == 0, result.Succeeded, result.Output);
        Assert.AreSequenceEqual(failing.Length == 0 ? steps : steps.TakeWhile(step => step != failing).Append(failing), calls);
        Assert.EndsWith(failing.Length == 0 ? "Run is fine.\n" : $"no memory\n{failing} step failed with exit code 1.", result.Output);
        Assert.IsEmpty(Directory.GetFileSystemEntries(_options.WorkRootDirectory));
    }

    [TestMethod]
    public async Task SdkTest_WithoutAnSdk_SaysSo()
    {
        Directory.Delete(_options.DotnetRoot, recursive: true);
        SdkTestResult result = await Compiler("image").TestSdkAsync(TestContext.CancellationToken);
        Assert.AreEqual((false, $"There is no .NET SDK in '{_options.DotnetRoot}'."), (result.Succeeded, result.Output));
    }

    [TestMethod]
    public async Task EndOfSystem_EndsTheBuild()
    {
        using var end = new CancellationTokenSource();
        _build = async cancellationToken =>
        {
            end.Cancel();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new BuildProcessResult(0, "", false);
        };
        await Compiler("image").CompileChangesAsync(static () => true, _started.Add, end.Token).WaitAsync(TestContext.CancellationToken);
        Assert.IsEmpty(_started);
        Assert.IsEmpty(Directory.GetFileSystemEntries(_options.WorkRootDirectory));
        Assert.IsFalse(_generations.IsGenerationDirectoryValid(Sources));
    }

    [TestMethod]
    public async Task CancelledSourceChange_DoesNotStartWriting()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        bool wrote = false;
        await Assert.ThrowsAsync<OperationCanceledException>(() => Compiler("image").ChangeSourcesAsync(_ =>
        {
            wrote = true;
            return Task.CompletedTask;
        }, cancellation.Token));
        Assert.IsFalse(wrote);
        Assert.AreEqual("one", File.ReadAllText(Path.Combine(_options.SourceDirectory, "Program.cs")));
    }

    [TestMethod]
    public async Task SourceWriter_ExcludesAnotherWriter_AndBuildWaits()
    {
        SystemCompiler compiler = Compiler("image");
        var writing = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        Task first = compiler.ChangeSourcesAsync(async folder =>
        {
            writing.SetResult();
            await finish.Task;
            File.WriteAllText(Path.Combine(folder, "Program.cs"), "two");
        }, TestContext.CancellationToken);
        try
        {
            await writing.Task.WaitAsync(TestContext.CancellationToken);
            JsonRpcException exception = await Assert.ThrowsExactlyAsync<JsonRpcException>(() => compiler.ChangeSourcesAsync(_ =>
                throw new AssertFailedException("The second writer must not run."), TestContext.CancellationToken));
            Assert.AreEqual(JsonRpcErrorCodes.WrongState, exception.Code);
            Task<RebuildResult> build = compiler.CompileAsync(TestContext.CancellationToken);
            Assert.IsFalse(build.IsCompleted);
            finish.SetResult();
            await first;
            Assert.AreEqual(Sources, (await build).Generation);
            Assert.AreEqual("two", File.ReadAllText(Path.Combine(_options.SourceDirectory, "Program.cs")));
        }
        finally
        {
            finish.TrySetResult();
            await first;
        }
    }

    async Task<BuildProcessResult> IBuildProcessRunner.RunAsync(BuildProcessInvocation invocation, CancellationToken cancellationToken)
    {
        if (_step is not null) return _step(invocation);
        BuildProcessResult result = _build is null ? new BuildProcessResult(0, "", false) : await _build(cancellationToken);
        if (invocation.Arguments[0] != "build" || result.ExitCode != 0) return result;
        _builds++;
        string output = invocation.Arguments[invocation.Arguments.ToList().IndexOf("-o") + 1];
        foreach (string file in GenerationStore.SystemFiles) File.WriteAllText(Path.Combine(output, file), "compiled");
        return result;
    }

    private void Change(string text)
    {
        Directory.CreateDirectory(_options.SourceDirectory);
        File.WriteAllText(Path.Combine(_options.SourceDirectory, "Program.cs"), text);
    }

    private SystemCompiler Compiler(string generation) => new(generation, _generations, _options, this);
}
