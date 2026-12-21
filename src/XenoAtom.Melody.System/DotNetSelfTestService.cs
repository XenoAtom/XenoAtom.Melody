// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Text;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Configuration options for <see cref="DotNetSelfTestService"/>.
/// </summary>
public sealed class DotNetSelfTestOptions
{
    /// <summary>Gets or sets the path to the pinned .NET CLI executable (defaults to <c>/usr/dotnet/dotnet</c>).</summary>
    public string DotnetExecutable { get; set; } = "/usr/dotnet/dotnet";

    /// <summary>Gets or sets the <c>DOTNET_ROOT</c> directory (defaults to <c>/usr/dotnet</c>).</summary>
    public string DotnetRoot { get; set; } = "/usr/dotnet";

    /// <summary>Gets or sets the optional read-only offline local NuGet packages feed (defaults to <c>/melody/packages</c>).</summary>
    public string PackagesFeedDirectory { get; set; } = "/melody/packages";

    /// <summary>Gets or sets the root directory where isolated temporary self-test projects are created.</summary>
    public string TempRootDirectory { get; set; } = "/tmp/melody-selftest";

    /// <summary>Gets or sets the target framework moniker for the self-test console app (defaults to <c>net11.0</c>).</summary>
    public string TargetFramework { get; set; } = "net11.0";

    /// <summary>Gets or sets the maximum timeout per step (restore, build, run).</summary>
    public TimeSpan StepTimeout { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>Gets or sets the maximum captured diagnostic output characters.</summary>
    public int MaxOutputChars { get; set; } = 32 * 1024;

    /// <summary>Gets or sets the dedicated, non-root self-test UID (distinct from the demo app).</summary>
    public uint WorkerUid { get; set; } = 65533;

    /// <summary>Gets or sets the dedicated, non-root self-test GID.</summary>
    public uint WorkerGid { get; set; } = 65533;
}

/// <summary>
/// Outcome of an offline, shell-free .NET SDK self-test execution.
/// </summary>
/// <param name="Succeeded">Whether restore, build, and execution all succeeded with the expected marker.</param>
/// <param name="ExitCode">Final process exit code (0 on success).</param>
/// <param name="DurationMs">Total elapsed time in milliseconds.</param>
/// <param name="Output">Bounded combined diagnostic output.</param>
/// <param name="Summary">Short single-line status string suitable for the dashboard and telemetry.</param>
public sealed record DotNetSelfTestResult(
    bool Succeeded,
    int ExitCode,
    long DurationMs,
    string Output,
    string Summary);

/// <summary>
/// Process invocation request passed to <see cref="ISelfTestProcessRunner"/>.
/// </summary>
public sealed record SelfTestProcessInvocation(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    IReadOnlyDictionary<string, string> Environment,
    string WorkingDirectory,
    TimeSpan Timeout,
    int MaxOutputChars);

/// <summary>
/// Abstraction executing a single shell-free .NET CLI command for <see cref="DotNetSelfTestService"/>.
/// </summary>
public interface ISelfTestProcessRunner
{
    /// <summary>Executes <paramref name="invocation"/> without invoking a shell and returns exit code and bounded output.</summary>
    Task<(int ExitCode, string Output, bool TimedOut)> RunAsync(
        SelfTestProcessInvocation invocation,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Runs an offline, shell-free .NET 11 SDK verification inside Melody OS by creating a minimal zero-package
/// BCL console project in an isolated temporary directory, running offline <c>dotnet restore</c> +
/// <c>dotnet build --no-restore</c> + <c>dotnet SelfTest.dll</c>, verifying output, and cleaning up.
/// </summary>
public sealed class DotNetSelfTestService
{
    /// <summary>Expected stdout marker printed by the compiled self-test application.</summary>
    public const string ExpectedOutputMarker = "MELODY_SELFTEST_OK:";

    private readonly DotNetSelfTestOptions _options;
    private readonly ISelfTestProcessRunner _runner;
    private readonly BoundedRingLogger? _logger;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly CapabilityBroker? _broker;
    private readonly string? _generationId;

    /// <summary>
    /// Initializes a new <see cref="DotNetSelfTestService"/>.
    /// </summary>
    /// <param name="options">Optional self-test configuration.</param>
    /// <param name="runner">Optional process runner override for deterministic tests.</param>
    /// <param name="logger">Optional diagnostic ring logger.</param>
    /// <param name="broker">Generation-bound policy broker used by the production confined runner.</param>
    /// <exception cref="ArgumentException">The identity or target framework is invalid.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Timeout or output bounds are invalid.</exception>
    public DotNetSelfTestService(
        DotNetSelfTestOptions? options = null,
        ISelfTestProcessRunner? runner = null,
        BoundedRingLogger? logger = null,
        CapabilityBroker? broker = null)
    {
        _options = SnapshotOptions(options ?? new DotNetSelfTestOptions());
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(_options.MaxOutputChars);
        if (_options.StepTimeout <= TimeSpan.Zero || _options.StepTimeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(options), "Step timeout must be positive and bounded.");
        if (_options.WorkerUid == 0 || _options.WorkerGid == 0)
            throw new ArgumentException("Self-test workers must use non-root identities.", nameof(options));
        if (!IsValidTargetFramework(_options.TargetFramework))
            throw new ArgumentException("Expected a numeric .NET target framework.", nameof(options));
        _broker = broker ?? (runner is null
            ? new CapabilityBroker(DefaultPolicyFactory.LoadOrCreateDefault(ReadinessSignaler.ReadGenerationIdFromEnvironment(), logger: logger))
            : null);
        _generationId = _broker?.ActiveCatalog.GenerationId;
        if (options is null && _broker?.ActiveCatalog.TryGetRule(DefaultPolicyFactory.SelfTestComponentId, out var rule) == true &&
            rule!.Directories.TryGetValue(DefaultPolicyFactory.SelfTestDirectoryName, out var directory))
            _options.TempRootDirectory = directory.HostPath;
        _runner = runner ?? new ConfinedSelfTestProcessRunner(_options, _broker!, _generationId!);
        _logger = logger;
    }

    /// <summary>Gets the configured options.</summary>
    public DotNetSelfTestOptions Options => SnapshotOptions(_options);

    /// <summary>
    /// Returns <see langword="true"/> if an optional <c>.NET SDK</c> directory is installed under <paramref name="dotnetRoot"/>.
    /// Standard Melody OS runtime images ship only <c>host/</c> and <c>shared/</c> without the SDK.
    /// </summary>
    public static bool IsSdkInstalled(string dotnetRoot)
    {
        if (string.IsNullOrWhiteSpace(dotnetRoot))
        {
            return false;
        }

        string sdkDir = Path.Combine(dotnetRoot, "sdk");
        try
        {
            if (!Directory.Exists(sdkDir))
            {
                return false;
            }

            foreach (string versionDir in Directory.EnumerateDirectories(sdkDir))
            {
                if (File.Exists(Path.Combine(versionDir, "dotnet.dll")) &&
                    File.Exists(Path.Combine(versionDir, "MSBuild.dll")))
                {
                    return true;
                }
            }

            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Creates the minimal, network-free SDK self-test capability request.</summary>
    public static ComponentManifest CreateManifest() => new()
    {
        Id = DefaultPolicyFactory.SelfTestComponentId,
        Entry = DefaultPolicyFactory.SelfTestEntryAssembly,
        Use = new ResourceUsageRequest
        {
            Directories = [new DirectoryRequest
            {
                Name = DefaultPolicyFactory.SelfTestDirectoryName,
                Rights = ["read", "write", "create", "delete", "list"],
            }],
        },
        Isolation = new IsolationRequest { Profile = IsolationProfile.App, Network = NetworkIsolationMode.None },
    };

    /// <summary>
    /// Builds the clean, shell-free environment variables for the offline .NET SDK self-test.
    /// Does NOT set <c>DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1</c> so the SDK retains full ICU support.
    /// </summary>
    public IReadOnlyDictionary<string, string> BuildEnvironment(string workDir)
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

        // Validate against EnvironmentAllowlist to guarantee zero forbidden injection variables.
        _ = EnvironmentAllowlist.Build(env);
        return env;
    }

    /// <summary>
    /// Executes the offline .NET SDK self-test and returns a structured <see cref="DotNetSelfTestResult"/>.
    /// Serialized so concurrent clicks or telemetry calls never overlap temp builds.
    /// </summary>
    /// <exception cref="UnauthorizedAccessException">Policy does not authorize the work root or generation.</exception>
    /// <exception cref="OperationCanceledException">The request was canceled after child cleanup.</exception>
    public async Task<DotNetSelfTestResult> RunAsync(CancellationToken cancellationToken = default)
    {
        await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await RunCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _runGate.Release();
        }
    }

    private async Task<DotNetSelfTestResult> RunCoreAsync(CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var log = new StringBuilder(512);

        cancellationToken.ThrowIfCancellationRequested();
        if (_broker is not null)
        {
            _ = GetApprovedGrant(_broker, _generationId!, _options);
        }
        if (_runner is ConfinedSelfTestProcessRunner && !File.Exists(_options.DotnetExecutable))
        {
            string missing = $"SDK MISSING ({_options.DotnetExecutable} not found)";
            _logger?.Warn("selftest", missing);
            return new DotNetSelfTestResult(false, -1, sw.ElapsedMilliseconds, missing, $"FAIL: {missing}");
        }

        if (_runner is ConfinedSelfTestProcessRunner && !IsSdkInstalled(_options.DotnetRoot))
        {
            const string skipped = "SKIPPED (runtime-only OS; optional .NET SDK not installed)";
            _logger?.Info("selftest", skipped);
            return new DotNetSelfTestResult(false, 0, sw.ElapsedMilliseconds, skipped, skipped);
        }

        string tempRoot = Path.GetFullPath(_options.TempRootDirectory);
        string workDir = Path.Combine(tempRoot, "run-" + Guid.NewGuid().ToString("N"));
        string projectDir = Path.Combine(workDir, "proj");
        string outputDir = Path.Combine(workDir, "out");
        string artifactsDir = Path.Combine(workDir, "artifacts");

        try
        {
            // Production roots are created without following links and remain supervisor-owned.
            if (_runner is ConfinedSelfTestProcessRunner)
            {
                using var root = PrivateDirectory.OpenOrCreate(tempRoot);
            }
            Directory.CreateDirectory(projectDir);
            Directory.CreateDirectory(outputDir);
            Directory.CreateDirectory(artifactsDir);

            IReadOnlyDictionary<string, string> env = BuildEnvironment(workDir);
            Directory.CreateDirectory(env["HOME"]);
            Directory.CreateDirectory(env["DOTNET_CLI_HOME"]);
            Directory.CreateDirectory(env["TMPDIR"]);
            Directory.CreateDirectory(env["NUGET_PACKAGES"]);
            Directory.CreateDirectory(env["NUGET_SCRATCH"]);

            string csprojPath = Path.Combine(projectDir, "SelfTest.csproj");
            string programPath = Path.Combine(projectDir, "Program.cs");
            string nugetConfigPath = Path.Combine(projectDir, "NuGet.Config");

            WriteSelfTestProjectFiles(csprojPath, programPath, nugetConfigPath);
            _logger?.Info("selftest", $"Starting offline .NET SDK self-test in '{workDir}'...");

            bool hasFeed = Directory.Exists(_options.PackagesFeedDirectory);

            // Step 1: Offline restore (using only local feed if present, never remote sources).
            var restoreArgs = new List<string>
            {
                "restore",
                csprojPath,
                "--configfile",
                nugetConfigPath,
                "--disable-build-servers",
                "-m:1",
                "--artifacts-path",
                artifactsDir,
                "-p:NuGetAudit=false",
                "-p:DisableImplicitNuGetFallbackFolder=true",
                "-p:ImportDirectoryBuildProps=false",
                "-p:ImportDirectoryBuildTargets=false",
                "-p:ImportDirectoryPackagesProps=false",
            };
            if (hasFeed)
            {
                restoreArgs.Add("--source");
                restoreArgs.Add(_options.PackagesFeedDirectory);
            }

            var (restoreCode, restoreOut, restoreTimedOut) = await _runner.RunAsync(
                new SelfTestProcessInvocation(_options.DotnetExecutable, restoreArgs, env, projectDir, _options.StepTimeout, _options.MaxOutputChars),
                cancellationToken).ConfigureAwait(false);
            AppendBounded(log, "=== restore ===\n", restoreOut, _options.MaxOutputChars);

            if (restoreTimedOut || restoreCode != 0)
            {
                string summary = restoreTimedOut ? "FAIL: RESTORE TIMEOUT" : $"FAIL: RESTORE EXIT {restoreCode}";
                _logger?.Error("selftest", $"{summary} ({sw.ElapsedMilliseconds}ms)");
                return new DotNetSelfTestResult(false, restoreTimedOut ? -1 : restoreCode, sw.ElapsedMilliseconds, log.ToString(), summary);
            }

            // Step 2: Offline build (--no-restore).
            string[] buildArgs =
            [
                "build",
                csprojPath,
                "--no-restore",
                "-c",
                "Release",
                "-o",
                outputDir,
                "--disable-build-servers",
                "-m:1",
                "--artifacts-path",
                artifactsDir,
                "-p:UseSharedCompilation=false",
                "-p:NuGetAudit=false",
                "-p:DisableImplicitNuGetFallbackFolder=true",
                "-p:ImportDirectoryBuildProps=false",
                "-p:ImportDirectoryBuildTargets=false",
                "-p:ImportDirectoryPackagesProps=false",
            ];

            var (buildCode, buildOut, buildTimedOut) = await _runner.RunAsync(
                new SelfTestProcessInvocation(_options.DotnetExecutable, buildArgs, env, projectDir, _options.StepTimeout, _options.MaxOutputChars),
                cancellationToken).ConfigureAwait(false);
            AppendBounded(log, "\n=== build ===\n", buildOut, _options.MaxOutputChars);

            if (buildTimedOut || buildCode != 0)
            {
                string summary = buildTimedOut ? "FAIL: BUILD TIMEOUT" : $"FAIL: BUILD EXIT {buildCode}";
                _logger?.Error("selftest", $"{summary} ({sw.ElapsedMilliseconds}ms)");
                return new DotNetSelfTestResult(false, buildTimedOut ? -1 : buildCode, sw.ElapsedMilliseconds, log.ToString(), summary);
            }

            // Step 3: Execute compiled SelfTest.dll directly via dotnet (no shell, no rebuild).
            string builtDll = Path.Combine(outputDir, "SelfTest.dll");
            string[] runArgs = [builtDll];

            var (runCode, runOut, runTimedOut) = await _runner.RunAsync(
                new SelfTestProcessInvocation(_options.DotnetExecutable, runArgs, env, outputDir, _options.StepTimeout, _options.MaxOutputChars),
                cancellationToken).ConfigureAwait(false);
            AppendBounded(log, "\n=== run ===\n", runOut, _options.MaxOutputChars);

            if (runTimedOut || runCode != 0)
            {
                string summary = runTimedOut ? "FAIL: RUN TIMEOUT" : $"FAIL: RUN EXIT {runCode}";
                _logger?.Error("selftest", $"{summary} ({sw.ElapsedMilliseconds}ms)");
                return new DotNetSelfTestResult(false, runTimedOut ? -1 : runCode, sw.ElapsedMilliseconds, log.ToString(), summary);
            }

            if (!runOut.Contains(ExpectedOutputMarker, StringComparison.Ordinal))
            {
                string summary = "FAIL: MISSING OUTPUT MARKER";
                _logger?.Error("selftest", $"{summary} ({sw.ElapsedMilliseconds}ms)");
                return new DotNetSelfTestResult(false, -2, sw.ElapsedMilliseconds, log.ToString(), summary);
            }

            string okSummary = $"PASS (.NET {Environment.Version.Major}.{Environment.Version.Minor} in {sw.ElapsedMilliseconds}ms)";
            _logger?.Info("selftest", $"Offline .NET SDK self-test succeeded: {okSummary}");
            return new DotNetSelfTestResult(true, 0, sw.ElapsedMilliseconds, log.ToString(), okSummary);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            string summary = $"FAIL: {ex.Message}";
            _logger?.Error("selftest", $"Offline .NET SDK self-test threw: {ex.Message}");
            AppendBounded(log, "\n=== error ===\n", ex.Message, _options.MaxOutputChars);
            return new DotNetSelfTestResult(false, -1, sw.ElapsedMilliseconds, log.ToString(), summary);
        }
        finally
        {
            try
            {
                if (Directory.Exists(workDir))
                {
                    Directory.Delete(workDir, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private void WriteSelfTestProjectFiles(string csprojPath, string programPath, string nugetConfigPath)
    {
        string csproj = $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>{_options.TargetFramework}</TargetFramework>
                <Nullable>enable</Nullable>
                <ImplicitUsings>disable</ImplicitUsings>
                <EnableDefaultItems>false</EnableDefaultItems>
                <NuGetAudit>false</NuGetAudit>
                <DisableImplicitNuGetFallbackFolder>true</DisableImplicitNuGetFallbackFolder>
                <ProduceReferenceAssembly>false</ProduceReferenceAssembly>
              </PropertyGroup>
              <ItemGroup>
                <Compile Include="Program.cs" />
              </ItemGroup>
            </Project>
            """;

        string program = """
            using System;
            Console.WriteLine("MELODY_SELFTEST_OK:" + Environment.Version);
            return 0;
            """;

        string sourcesXml = Directory.Exists(_options.PackagesFeedDirectory)
            ? $"    <add key=\"melody-local\" value=\"{System.Security.SecurityElement.Escape(_options.PackagesFeedDirectory)}\" />"
            : string.Empty;

        string nugetConfig = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
            {sourcesXml}
              </packageSources>
            </configuration>
            """;

        File.WriteAllText(csprojPath, csproj, Encoding.UTF8);
        File.WriteAllText(programPath, program, Encoding.UTF8);
        File.WriteAllText(nugetConfigPath, nugetConfig, Encoding.UTF8);
    }

    private static void AppendBounded(StringBuilder sb, string header, string content, int maxChars)
    {
        if (sb.Length >= maxChars)
        {
            return;
        }

        int remaining = maxChars - sb.Length;
        if (header.Length <= remaining)
        {
            sb.Append(header);
            remaining -= header.Length;
        }

        if (!string.IsNullOrEmpty(content) && remaining > 0)
        {
            sb.Append(content.Length <= remaining ? content : content.AsSpan(0, remaining));
        }
    }

    /// <summary>
    /// Reuses the existing Linux build runner's Landlock, seccomp, private network namespace,
    /// cgroup limits, bounded capture and stop/reap logic. There is no unconfined fallback.
    /// </summary>
    internal sealed class ConfinedSelfTestProcessRunner(
        DotNetSelfTestOptions options,
        CapabilityBroker broker,
        string generationId,
        IBuildProcessRunner? runner = null) : ISelfTestProcessRunner
    {
        private readonly IBuildProcessRunner _runner = runner ?? new LinuxConfinedBuildProcessRunner();

        public async Task<(int ExitCode, string Output, bool TimedOut)> RunAsync(
            SelfTestProcessInvocation invocation,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CapabilityGrant grant = GetApprovedGrant(broker, generationId, options);
            string workDir = Path.GetDirectoryName(invocation.Environment["HOME"])!;
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.TempRootDirectory)) + Path.DirectorySeparatorChar;
            if (!Path.GetFullPath(workDir).StartsWith(root, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("Self-test scratch directory must remain beneath its policy grant.");
            var environment = new Dictionary<string, string>(invocation.Environment, StringComparer.Ordinal)
            {
                ["MELODY_GENERATION"] = grant.GenerationId,
                ["MELODY_COMPONENT"] = grant.ComponentId,
            };
            var build = new BuildProcessInvocation(invocation.ExecutablePath, invocation.Arguments,
                environment, invocation.WorkingDirectory, options.WorkerUid, options.WorkerGid,
                grant.Quota, invocation.Timeout, invocation.MaxOutputChars)
            {
                WritablePaths = [workDir],
                ReadOnlyPaths = Directory.Exists(options.PackagesFeedDirectory)
                    ? [options.DotnetRoot, options.PackagesFeedDirectory] : [options.DotnetRoot],
            };
            BuildProcessResult result = await _runner.RunAsync(build, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            _ = GetApprovedGrant(broker, generationId, options);
            return (result.ExitCode, result.Output, result.TimedOut);
        }
    }

    private static CapabilityGrant GetApprovedGrant(CapabilityBroker broker, string generationId, DotNetSelfTestOptions options)
    {
        PolicyEvaluationResult policy = CapabilityPolicyEvaluator.Evaluate(broker.ActiveCatalog, CreateManifest());
        CapabilityGrant? grant = policy.Grant;
        if (!policy.IsAllowed || grant is null || grant.GenerationId != generationId ||
            !grant.Directories.TryGetValue(DefaultPolicyFactory.SelfTestDirectoryName, out var directory) ||
            directory.Rights != DirectoryRights.ReadWrite || !directory.NoSymlinks || !directory.NoCrossMount ||
            !string.Equals(Path.GetFullPath(options.TempRootDirectory), Path.GetFullPath(directory.HostPath), StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException("Policy does not authorize the self-test working directory and generation.");
        }
        return grant;
    }

    private static DotNetSelfTestOptions SnapshotOptions(DotNetSelfTestOptions source) => new()
    {
        DotnetExecutable = source.DotnetExecutable,
        DotnetRoot = source.DotnetRoot,
        PackagesFeedDirectory = source.PackagesFeedDirectory,
        TempRootDirectory = source.TempRootDirectory,
        TargetFramework = source.TargetFramework,
        StepTimeout = source.StepTimeout,
        MaxOutputChars = source.MaxOutputChars,
        WorkerUid = source.WorkerUid,
        WorkerGid = source.WorkerGid,
    };

    private static bool IsValidTargetFramework(string? framework)
    {
        if (framework is null || !framework.StartsWith("net", StringComparison.Ordinal)) return false;
        ReadOnlySpan<char> version = framework.AsSpan(3);
        int dot = version.IndexOf('.');
        return dot > 0 && dot < version.Length - 1 &&
            version[..dot].IndexOfAnyExceptInRange('0', '9') < 0 &&
            version[(dot + 1)..].IndexOfAnyExceptInRange('0', '9') < 0;
    }
}
