// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Diagnostics;
using System.Text;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Process;

namespace XenoAtom.Melody.Runtime;

/// <summary>
/// Configuration for the offline, shell-free <see cref="IsolatedBuildWorker"/>.
/// </summary>
public sealed class BuildWorkerOptions
{
    /// <summary>Gets or sets the absolute path to the pinned .NET CLI (<c>/usr/dotnet/dotnet</c>).</summary>
    public string DotnetExecutable { get; set; } = "/usr/dotnet/dotnet";

    /// <summary>Gets or sets the <c>DOTNET_ROOT</c> directory (<c>/usr/dotnet</c>).</summary>
    public string DotnetRoot { get; set; } = "/usr/dotnet";

    /// <summary>Gets or sets the editable guest source directory (<c>/melody/src</c>).</summary>
    public string SourceDirectory { get; set; } = "/melody/src";

    /// <summary>Gets or sets the project or solution file relative to <see cref="SourceDirectory"/>.</summary>
    public string ProjectRelativePath { get; set; } = "XenoAtom.Melody.System/XenoAtom.Melody.System.csproj";

    /// <summary>Gets or sets the read-only offline <c>.nupkg</c> feed directory (<c>/melody/packages</c>).</summary>
    public string PackagesFeedDirectory { get; set; } = "/melody/packages";

    /// <summary>Gets or sets the disposable build/cache directory (<c>/melody/obj</c>), on the file system of the generations. One build at a time uses it.</summary>
    public string WorkRootDirectory { get; set; } = "/melody/obj";

    /// <summary>Gets or sets the optional explicit <c>NuGet.Config</c> path (defaults to <c>&lt;SourceDirectory&gt;/NuGet.Config</c>).</summary>
    public string? NuGetConfigPath { get; set; }

    /// <summary>Gets or sets the MSBuild configuration (<c>Release</c>).</summary>
    public string Configuration { get; set; } = "Release";

    /// <summary>Gets or sets the required staged output relative files validated before installation.</summary>
    public IReadOnlyList<string> RequiredOutputFiles { get; set; } = GenerationStore.SystemFiles;

    /// <summary>Gets or sets the unprivileged worker UID (default 65534 / nobody).</summary>
    public uint WorkerUid { get; set; } = 65534;

    /// <summary>Gets or sets the unprivileged worker GID (default 65534 / nogroup).</summary>
    public uint WorkerGid { get; set; } = 65534;

    /// <summary>Gets or sets the maximum build output diagnostic bytes captured per phase.</summary>
    public int MaxDiagnosticBytes { get; set; } = 64 * 1024;

    /// <summary>Gets or sets the worker resource quota.</summary>
    public ResourceQuota Quota { get; set; } = ResourceQuota.DefaultBuildWorker;

    /// <summary>Gets or sets the maximum timeout per build step (restore / build).</summary>
    public TimeSpan StepTimeout { get; set; } = TimeSpan.FromMinutes(10);
}

/// <summary>
/// Structured process execution result returned by <see cref="IBuildProcessRunner"/>.
/// </summary>
/// <param name="ExitCode">Process exit code (0 indicates success).</param>
/// <param name="Output">Bounded combined stdout/stderr diagnostics.</param>
/// <param name="TimedOut">Whether the step exceeded its timeout and was terminated.</param>
public sealed record BuildProcessResult(int ExitCode, string Output, bool TimedOut);

/// <summary>
/// Invocation descriptor passed to <see cref="IBuildProcessRunner"/>.
/// </summary>
/// <param name="ExecutablePath">Exact executable path (no shell).</param>
/// <param name="Arguments">Exact argument list (excluding <c>argv[0]</c>).</param>
/// <param name="Environment">Strict allowlisted environment variables.</param>
/// <param name="WorkingDirectory">Working directory.</param>
/// <param name="WorkerUid">Unprivileged worker UID.</param>
/// <param name="WorkerGid">Unprivileged worker GID.</param>
/// <param name="Quota">Resource quota ceiling.</param>
/// <param name="Timeout">Execution timeout.</param>
/// <param name="MaxOutputBytes">Maximum captured diagnostic bytes.</param>
public sealed record BuildProcessInvocation(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    string WorkingDirectory,
    uint WorkerUid,
    uint WorkerGid,
    ResourceQuota Quota,
    TimeSpan Timeout,
    int MaxOutputBytes)
{
    /// <summary>Gets the SDK directory to mount for this invocation. Environment variables do not grant paths.</summary>
    public string DotnetRoot { get; init; } = "/usr/dotnet";
    /// <summary>Gets filesystem trees the worker may read in addition to its runtime.</summary>
    public IReadOnlyList<string> ReadOnlyPaths { get; init; } = [];
    /// <summary>Gets private worker-owned trees for intermediate and staged output.</summary>
    public IReadOnlyList<string> WritablePaths { get; init; } = [];
}

/// <summary>
/// Abstraction executing a confined, shell-free build worker step.
/// Defaults to <see cref="LinuxConfinedBuildProcessRunner"/> on Linux.
/// </summary>
public interface IBuildProcessRunner
{
    /// <summary>Executes a single build step and returns bounded diagnostics.</summary>
    Task<BuildProcessResult> RunAsync(BuildProcessInvocation invocation, CancellationToken cancellationToken = default);
}

/// <summary>
/// Outcome of an <see cref="IsolatedBuildWorker"/> build and generation installation attempt.
/// </summary>
/// <param name="Succeeded">Whether restore, build, staging validation, and installation all succeeded.</param>
/// <param name="GenerationId">Target generation identifier.</param>
/// <param name="InstalledDirectory">Installed <c>gen-&lt;id&gt;</c> directory on success.</param>
/// <param name="DurationMs">Total elapsed build duration in milliseconds.</param>
/// <param name="Diagnostics">Bounded captured build output and error summary.</param>
public sealed record BuildWorkerResult(
    bool Succeeded,
    string GenerationId,
    string? InstalledDirectory,
    long DurationMs,
    string Diagnostics);

/// <summary>
/// Runs offline, shell-free <c>/usr/dotnet/dotnet restore</c> and <c>dotnet build</c> inside an unprivileged,
/// network-isolated build worker profile, validates staged outputs, and installs them into supervisor-owned
/// <c>gen-&lt;id&gt;</c> via <see cref="GenerationStore"/>.
/// </summary>
public sealed class IsolatedBuildWorker
{
    private const string WorkDirectoryPrefix = "build-";

    private readonly BuildWorkerOptions _options;
    private readonly GenerationStore _generationStore;
    private readonly IBuildProcessRunner _runner;

    /// <summary>
    /// Initializes a new <see cref="IsolatedBuildWorker"/>.
    /// </summary>
    /// <param name="options">Offline build worker options.</param>
    /// <param name="generationStore">Supervisor-owned generation store.</param>
    /// <param name="runner">Optional process runner override (defaults to confined Linux spawn runner).</param>
    public IsolatedBuildWorker(
        BuildWorkerOptions options,
        GenerationStore generationStore,
        IBuildProcessRunner? runner = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(generationStore);
        _options = options;
        _generationStore = generationStore;
        _runner = runner ?? new LinuxConfinedBuildProcessRunner();
    }

    /// <summary>
    /// Builds the explicit, strictly allowlisted environment dictionary for the isolated build worker.
    /// Disables telemetry, build servers, and first-time experience; does NOT set
    /// <c>DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1</c> so the SDK retains full ICU support.
    /// </summary>
    /// <param name="workDir">Writable worker scratch directory for HOME, TMPDIR, and expanded NuGet cache.</param>
    /// <returns>The validated environment dictionary.</returns>
    public IReadOnlyDictionary<string, string> BuildWorkerEnvironment(string workDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workDir);
        string homeDir = Path.Combine(workDir, "home");
        string cliHome = Path.Combine(workDir, "cli-home");
        string tmpDir = Path.Combine(workDir, "tmp");
        string nugetPackages = Path.Combine(workDir, "nuget-packages");
        string nugetScratch = Path.Combine(workDir, "nuget-scratch");

        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DOTNET_ROOT"] = _options.DotnetRoot,
            ["PATH"] = _options.DotnetRoot,
            ["HOME"] = homeDir,
            ["DOTNET_CLI_HOME"] = cliHome,
            ["TMPDIR"] = tmpDir,
            ["NUGET_PACKAGES"] = nugetPackages,
            ["NUGET_SCRATCH"] = nugetScratch,
            ["NUGET_CERT_REVOCATION_MODE"] = "offline",
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1",
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_EnableWriteXorExecute"] = "1",
            ["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1",
            ["MSBUILDDISABLENODEREUSE"] = "1",
        };

        // Validate through EnvironmentAllowlist to guarantee zero leakage of forbidden vars.
        _ = EnvironmentAllowlist.Build(env);
        return env;
    }

    /// <summary>
    /// Builds the exact argument vector for offline locked <c>dotnet restore</c>.
    /// </summary>
    public IReadOnlyList<string> BuildRestoreArguments(string projectPath, string nugetConfigPath) =>
    [
        "restore",
        projectPath,
        "--source",
        _options.PackagesFeedDirectory,
        "--locked-mode",
        "--configfile",
        nugetConfigPath,
        "--disable-build-servers",
        "-m:1",
        "-p:NuGetAudit=false",
        "-p:DisableImplicitNuGetFallbackFolder=true",
        "-p:MinVerSkip=true",
    ];

    /// <summary>
    /// Builds the exact argument vector for offline <c>dotnet build --no-restore</c> into <paramref name="stagingDirectory"/>.
    /// </summary>
    public IReadOnlyList<string> BuildCompileArguments(string projectPath, string stagingDirectory) =>
    [
        "build",
        projectPath,
        "--no-restore",
        "-c",
        _options.Configuration,
        "-o",
        stagingDirectory,
        "--disable-build-servers",
        "-m:1",
        "-p:MinVerSkip=true",
        "-p:NuGetAudit=false",
        "-p:DisableImplicitNuGetFallbackFolder=true",
        "-p:EnableSourceLink=false",
        "-p:UseSharedCompilation=false",
    ];

    /// <summary>
    /// Computes the id of the generation that the sources give: a hash of them, of the installed SDKs and of the build options. It reads all sources.
    /// </summary>
    /// <returns>The id, or <see langword="null"/> when there are no sources.</returns>
    /// <exception cref="IOException">The sources cannot be read, or no SDK is installed.</exception>
    /// <exception cref="InvalidDataException">No SDK is installed.</exception>
    /// <exception cref="UnauthorizedAccessException">The sources contain a link.</exception>
    public string? ComputeGenerationId()
    {
        if (!Directory.Exists(_options.SourceDirectory)) return null;
        return GenerationStore.ComputeSourceIdentity(new SourceIdentityInputs
        {
            SourceRoot = _options.SourceDirectory,
            SdkVersion = GetInstalledSdks(_options.DotnetRoot),
            TargetRid = LinuxRuntimeInfo.CurrentArchitecture == LinuxArchitecture.Arm64 ? "linux-musl-arm64" : "linux-musl-x64",
            BuildOptions = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Configuration"] = _options.Configuration,
                ["Project"] = _options.ProjectRelativePath,
            },
        });
    }

    // The version of the runtime is not the one of the SDK that builds. A global.json is a part of the sources, and chooses one of these.
    internal static string GetInstalledSdks(string dotnetRoot)
    {
        string sdkRoot = Path.Combine(dotnetRoot, "sdk");
        if (!Directory.Exists(sdkRoot)) throw new DirectoryNotFoundException($"There is no .NET SDK in '{dotnetRoot}'.");
        string[] versions = [.. Directory.EnumerateDirectories(sdkRoot).Select(static path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];
        if (versions.Length == 0) throw new InvalidDataException($"There is no .NET SDK in '{dotnetRoot}'.");
        return string.Join(';', versions);
    }

    /// <summary>
    /// Executes offline restore, offline build, staging validation, and atomic installation into
    /// <see cref="GenerationStore"/> for <paramref name="generationId"/>. When the sources change meanwhile, nothing is installed.
    /// </summary>
    /// <param name="generationId">The id from <see cref="ComputeGenerationId"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A <see cref="BuildWorkerResult"/> with status and bounded diagnostics.</returns>
    /// <exception cref="ArgumentException">The id is not valid.</exception>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    public async Task<BuildWorkerResult> BuildAndInstallAsync(string generationId, CancellationToken cancellationToken = default)
    {
        if (!GenerationStore.IsValidGenerationId(generationId))
        {
            throw new ArgumentException($"Invalid generation ID '{generationId}'.", nameof(generationId));
        }

        var sw = Stopwatch.StartNew();
        string sourceRoot = Path.GetFullPath(_options.SourceDirectory);
        string projectPath = Path.GetFullPath(Path.Combine(sourceRoot, _options.ProjectRelativePath));
        string canonicalSource = Path.TrimEndingDirectorySeparator(sourceRoot) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        string nugetConfigPath = string.IsNullOrWhiteSpace(_options.NuGetConfigPath)
            ? Path.Combine(sourceRoot, "NuGet.Config")
            : Path.GetFullPath(_options.NuGetConfigPath);
        string[] inputs = nugetConfigPath.StartsWith(canonicalSource, comparison)
            ? [sourceRoot, _options.PackagesFeedDirectory]
            : [sourceRoot, _options.PackagesFeedDirectory, nugetConfigPath];

        string? installedDir = null;
        (bool succeeded, string diagnostics) = await RunStepsAsync(async (workDir, runAsync) =>
        {
            string stagingDir = Directory.CreateDirectory(Path.Combine(workDir, "output")).FullName;
            string[] artifacts = ["--artifacts-path", Path.Combine(workDir, "artifacts")];
            await runAsync("Restore", [.. BuildRestoreArguments(projectPath, nugetConfigPath), .. artifacts], sourceRoot, inputs).ConfigureAwait(false);
            await runAsync("Build", [.. BuildCompileArguments(projectPath, stagingDir), .. artifacts], sourceRoot, inputs).ConfigureAwait(false);
            if (ComputeGenerationId() != generationId) throw new InvalidDataException("The sources have changed while they were compiled.");

            // Validates staged outputs, fsyncs, and installs into supervisor-owned gen-<id>.
            installedDir = _generationStore.StageAndInstallGeneration(generationId, stagingDir, _options.RequiredOutputFiles);
        }, cancellationToken).ConfigureAwait(false);
        return new BuildWorkerResult(succeeded, generationId, installedDir, sw.ElapsedMilliseconds, diagnostics);
    }

    /// <summary>
    /// Compiles a small program with the SDK and runs it, both as a build runs. It needs no sources and no packages, and nothing of it stays.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Whether it worked, and the bounded output of the steps.</returns>
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    internal Task<(bool Succeeded, string Diagnostics)> TestSdkAsync(CancellationToken cancellationToken) => RunStepsAsync(async (workDir, runAsync) =>
    {
        _ = GetInstalledSdks(_options.DotnetRoot);
        string projectDir = Directory.CreateDirectory(Path.Combine(workDir, "project")).FullName;
        string outputDir = Directory.CreateDirectory(Path.Combine(workDir, "output")).FullName;
        string projectPath = Path.Combine(projectDir, "SdkTest.csproj"), nugetConfigPath = Path.Combine(projectDir, "NuGet.Config");
        File.WriteAllText(projectPath, """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net$(BundledNETCoreAppTargetFrameworkVersion)</TargetFramework>
                <UseAppHost>false</UseAppHost>
                <DisableTransitiveFrameworkReferenceDownloads>true</DisableTransitiveFrameworkReferenceDownloads>
              </PropertyGroup>
            </Project>
            """);
        File.WriteAllText(nugetConfigPath, "<configuration><packageSources><clear /></packageSources></configuration>");
        File.WriteAllText(Path.Combine(projectDir, "Program.cs"), "System.Console.WriteLine($\"A new program runs with .NET {System.Environment.Version}.\");");

        string[] common = ["--disable-build-servers", "-m:1", "-p:NuGetAudit=false", "--artifacts-path", Path.Combine(workDir, "artifacts")];
        await runAsync("Restore", ["restore", projectPath, "--configfile", nugetConfigPath, .. common], projectDir, []).ConfigureAwait(false);
        await runAsync("Build", ["build", projectPath, "--no-restore", "-c", "Release", "-o", outputDir, "-p:UseSharedCompilation=false", .. common], projectDir, []).ConfigureAwait(false);
        await runAsync("Run", [Path.Combine(outputDir, "SdkTest.dll")], projectDir, []).ConfigureAwait(false);
    }, cancellationToken);

    /// <summary>Runs a step with its name, its arguments for <c>dotnet</c>, its working directory and what it can read. It throws when the step fails.</summary>
    private delegate Task RunStep(string name, IReadOnlyList<string> arguments, string workingDirectory, IReadOnlyList<string> inputs);

    /// <summary>Runs steps that can only write into a folder of their own, which is removed after them.</summary>
    private async Task<(bool Succeeded, string Diagnostics)> RunStepsAsync(Func<string, RunStep, Task> run, CancellationToken cancellationToken)
    {
        var log = new StringBuilder(1024);
        string workRoot = Path.GetFullPath(_options.WorkRootDirectory);
        string workDir = Path.Combine(workRoot, WorkDirectoryPrefix + Guid.NewGuid().ToString("N"));
        try
        {
            // What a build has left that did not end by itself, because the power or System was gone.
            foreach (string left in Directory.Exists(workRoot) ? Directory.GetDirectories(workRoot, WorkDirectoryPrefix + "*") : []) Directory.Delete(left, recursive: true);

            IReadOnlyDictionary<string, string> env = BuildWorkerEnvironment(workDir);
            foreach (string name in (string[])["HOME", "DOTNET_CLI_HOME", "TMPDIR", "NUGET_PACKAGES", "NUGET_SCRATCH"]) Directory.CreateDirectory(env[name]);
            await run(workDir, async (name, arguments, workingDirectory, inputs) =>
            {
                BuildProcessResult result = await _runner.RunAsync(new BuildProcessInvocation(
                    _options.DotnetExecutable,
                    arguments,
                    env,
                    workingDirectory,
                    _options.WorkerUid,
                    _options.WorkerGid,
                    _options.Quota,
                    _options.StepTimeout,
                    _options.MaxDiagnosticBytes)
                {
                    DotnetRoot = _options.DotnetRoot,
                    ReadOnlyPaths = inputs,
                    WritablePaths = [workDir],
                }, cancellationToken).ConfigureAwait(false);

                log.Append($"=== {name} ===\n").Append(result.Output.AsSpan(0, Math.Min(result.Output.Length, _options.MaxDiagnosticBytes))).Append('\n');
                if (result.TimedOut) throw new TimeoutException($"{name} step timed out.");
                if (result.ExitCode != 0) throw new InvalidDataException($"{name} step failed with exit code {result.ExitCode}.");
            }).ConfigureAwait(false);
            return (true, log.ToString());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, log.Append(ex.Message).ToString());
        }
        finally
        {
            try
            {
                if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
            }
            catch
            {
            }
        }
    }
}

/// <summary>
/// Linux implementation of <see cref="IBuildProcessRunner"/> launching the build worker via
/// <see cref="LinuxSpawn"/> under an unprivileged, zero-network, seccomp-filtered, cgroup-limited profile, with only its inputs and outputs in its mount namespace.
/// </summary>
public sealed class LinuxConfinedBuildProcessRunner : IBuildProcessRunner
{
    private readonly CgroupManager _cgroupManager;

    /// <summary>
    /// Initializes a new <see cref="LinuxConfinedBuildProcessRunner"/>.
    /// </summary>
    public LinuxConfinedBuildProcessRunner(CgroupManager? cgroupManager = null)
    {
        _cgroupManager = cgroupManager ?? new CgroupManager();
    }

    /// <inheritdoc />
    /// <exception cref="OperationCanceledException">Cancellation was requested.</exception>
    /// <exception cref="ArgumentException">An input path is invalid or names a reserved system view.</exception>
    /// <exception cref="PlatformNotSupportedException">The platform or kernel cannot support a confined worker.</exception>
    /// <exception cref="LinuxException">Worker setup or termination failed.</exception>
    /// <exception cref="TimeoutException">The worker or its descendants did not drain after being killed.</exception>
    /// <exception cref="IOException">A required cgroup or filesystem operation failed.</exception>
    public Task<BuildProcessResult> RunAsync(BuildProcessInvocation invocation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (invocation.WorkerUid == 0 || invocation.WorkerGid == 0)
            throw new UnauthorizedAccessException("Build workers must run with an unprivileged UID and GID.");
        if (invocation.Timeout <= TimeSpan.Zero || invocation.MaxOutputBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(invocation), "Timeout and output bounds must be positive.");
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            throw new PlatformNotSupportedException("LinuxConfinedBuildProcessRunner requires a supported 64-bit Linux host.");
        }

        return Task.Run(() => RunBlocking(invocation, cancellationToken), cancellationToken);
    }

    private BuildProcessResult RunBlocking(BuildProcessInvocation invocation, CancellationToken cancellationToken)
    {
        string cgroupName = "build-worker-" + Guid.NewGuid().ToString("N")[..8];
        string? cgroupPath = null;
        OwnedFd? cgroupFd = null;
        OwnedFd? pipeRead = null;
        OwnedFd? pipeWrite = null;
        SpawnResult? child = null;
        bool reaped = false;

        try
        {
            cgroupPath = _cgroupManager.CreateAndConfigureCgroup(cgroupName, invocation.Quota, out cgroupFd);
            if (cgroupFd is null) throw new InvalidOperationException("Build workers require cgroup v2 placement.");
            var pipeRes = LinuxIO.Pipe2(PipeFlags.CloExec | PipeFlags.NonBlocking);
            if (pipeRes.IsError)
            {
                return new BuildProcessResult(-1, $"Failed to create diagnostics pipe: {pipeRes.Error}", false);
            }

            (pipeRead, pipeWrite) = pipeRes.Value;

            // The child alone must keep the namespace while the build runs. Drop all setup leases on return from spawn.
            using (var group = cgroupFd.Borrow())
            using (var write = pipeWrite.Borrow())
                child = SpawnWorker(invocation, group.Fd, write.Fd, cancellationToken);
            pipeWrite.Dispose();
            pipeWrite = null;
            cgroupFd.Dispose();
            cgroupFd = null;

            if (!child.IsSuccess || child.PidFd is null)
            {
                return new BuildProcessResult(-1, $"Build worker spawn failed at {ComponentSupervisor.DescribeSpawnFailure(child)}", false);
            }

            var output = new StringBuilder();
            byte[] buf = ArrayPool<byte>.Shared.Rent(4096);
            long deadline = Environment.TickCount64 + (long)invocation.Timeout.TotalMilliseconds;
            int exitCode;

            try
            {
                using FdLease readLease = pipeRead.Borrow();
                using FdLease pidLease = child.PidFd.Borrow();

                while (true)
                {
                    // Drain diagnostics pipe.
                    for (int batch = 0; batch < 16; batch++)
                    {
                        var r = LinuxIO.Read(readLease.Fd, buf);
                        if (r.IsSuccess && r.Value > 0)
                        {
                            if (output.Length < invocation.MaxOutputBytes)
                            {
                                string chunk = Encoding.UTF8.GetString(buf, 0, r.Value);
                                int take = Math.Min(chunk.Length, invocation.MaxOutputBytes - output.Length);
                                output.Append(chunk.AsSpan(0, take));
                            }
                        }
                        else
                        {
                            break;
                        }
                    }

                    var waitRes = PidFd.WaitForExit(pidLease.Fd, TimeSpan.FromMilliseconds(25));
                    if (waitRes.IsError)
                    {
                        return new BuildProcessResult(-1, output + $"\nWaiting for the build worker failed: {waitRes.Error}", false);
                    }
                    if (waitRes.Value is { } status)
                    {
                        reaped = true;
                        exitCode = status.ExitCode;
                        break;
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (Environment.TickCount64 >= deadline)
                        return new BuildProcessResult(-1, output.ToString(), true);
                }

                // Final pipe drain after exit.
                while (output.Length < invocation.MaxOutputBytes)
                {
                    var r = LinuxIO.Read(readLease.Fd, buf);
                    if (!r.IsSuccess || r.Value <= 0)
                    {
                        break;
                    }

                    string chunk = Encoding.UTF8.GetString(buf, 0, r.Value);
                    int take = Math.Min(chunk.Length, invocation.MaxOutputBytes - output.Length);
                    output.Append(chunk.AsSpan(0, take));
                }

                return new BuildProcessResult(exitCode, output.ToString(), false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
        finally
        {
            try
            {
                ComponentSupervisor.FinishChild(child, reaped);
            }
            finally
            {
                pipeWrite?.Dispose();
                pipeRead?.Dispose();
                cgroupFd?.Dispose();
                // Do not accept build outputs while descendants could still be writing to them.
                if (cgroupPath is not null)
                    _cgroupManager.KillAndRemoveCgroup(cgroupPath, TimeSpan.FromSeconds(2));
            }
        }
    }

    private SpawnResult SpawnWorker(BuildProcessInvocation invocation, BorrowedFd cgroupFd, BorrowedFd pipeWrite, CancellationToken cancellationToken)
    {
        var supervisor = new ComponentSupervisor(_cgroupManager);
        ComponentLaunchSpec confinement = CreateConfinementSpec(invocation);
        using var files = supervisor.CreateFileView(confinement, cgroupFd);
        foreach (string path in invocation.WritablePaths)
        {
            using var directory = new SecureDirectory(path);
            directory.SetOwnerRecursively(invocation.WorkerUid, invocation.WorkerGid);
        }

        var nullHow = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec,
            resolve: ResolveFlags.NoSymlinks | ResolveFlags.NoMagicLinks);
        using var devNullFd = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/dev/null"u8, in nullHow).ThrowIfError("open /dev/null for build stdin");

        using var ruleset = files.LandlockRuleset.Borrow();
        using var mounts = files.MountNamespace.Borrow();
        using var input = devNullFd.Borrow();
        var spawnOpts = ComponentSupervisor.BuildSpawnOptionsCore(confinement, LinuxRuntimeInfo.CurrentArchitecture,
            cgroupFd, ruleset.Fd, mounts.Fd, confinement.Environment,
            [
                new FdMapping(input.Fd, 0, KeepCloExec: false),
                new FdMapping(pipeWrite, 1, KeepCloExec: false),
                new FdMapping(pipeWrite, 2, KeepCloExec: false),
            ]);

        cancellationToken.ThrowIfCancellationRequested();
        return LinuxSpawn.Spawn(spawnOpts);
    }

    internal static ComponentLaunchSpec CreateConfinementSpec(BuildProcessInvocation invocation)
    {
        return new ComponentLaunchSpec
        {
            Grant = new CapabilityGrant("build-worker", "build", IsolationProfile.BuildWorker, invocation.Quota, requireLandlock: true,
                [.. invocation.WritablePaths.Select(static path => new DirectoryGrant(path, DirectoryRights.ReadWrite))]),
            ExecutablePath = invocation.ExecutablePath,
            Arguments = [invocation.ExecutablePath, .. invocation.Arguments],
            Environment = invocation.Environment,
            WorkingDirectory = invocation.WorkingDirectory,
            ReadOnlyRuntimePaths = [invocation.DotnetRoot, .. ComponentLaunchSpec.RuntimeDependencies, .. invocation.ReadOnlyPaths],
            Uid = invocation.WorkerUid,
            Gid = invocation.WorkerGid,
        };
    }
}
