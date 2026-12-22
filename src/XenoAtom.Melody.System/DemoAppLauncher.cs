// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Linux.Process;
using XenoAtom.Melody.Capabilities;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Graphics.Compositor;
using XenoAtom.Melody.Ipc;
using XenoAtom.Melody.Runtime;
using Sockets = System.Net.Sockets;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Configuration options for <see cref="DemoAppLauncher"/>.
/// </summary>
public sealed class DemoAppLauncherOptions
{
    /// <summary>Gets or sets the path to the pinned .NET CLI executable (defaults to <c>/usr/dotnet/dotnet</c>).</summary>
    public string DotnetExecutable { get; set; } = "/usr/dotnet/dotnet";

    /// <summary>Gets or sets the <c>DOTNET_ROOT</c> directory (defaults to <c>/usr/dotnet</c>).</summary>
    public string DotnetRoot { get; set; } = "/usr/dotnet";

    /// <summary>Gets or sets the path to <c>XenoAtom.Melody.DemoApp.dll</c> (overrides discovery in <see cref="AppsRootDirectory"/>).</summary>
    public string? DemoAppAssemblyPath { get; set; }

    /// <summary>Gets or sets the root directory of installed Melody applications (defaults to <c>/melody/apps</c>).</summary>
    public string AppsRootDirectory { get; set; } = MelodySharedFrameworkInfo.DefaultAppsDirectory;

    /// <summary>Gets or sets the unprivileged UID assigned to the confined demo app (default 65534).</summary>
    public uint UnprivilegedUid { get; set; } = 65534;

    /// <summary>Gets or sets the unprivileged GID assigned to the confined demo app (default 65534).</summary>
    public uint UnprivilegedGid { get; set; } = 65534;

    /// <summary>Gets or sets the overall timeout for the demo app handshake, surface submission, and clean exit.</summary>
    public TimeSpan SessionTimeout { get; set; } = TimeSpan.FromSeconds(15);
}

/// <summary>
/// Structured outcome of running the confined V1b <c>XenoAtom.Melody.DemoApp</c> session.
/// </summary>
/// <param name="Succeeded">Whether policy authorization, confinement, sandbox probe, IPC handshake, surface validation, and clean exit all succeeded.</param>
/// <param name="SandboxProbePassed">Whether the confined app confirmed that unauthorized path access was denied by the kernel.</param>
/// <param name="SandboxProbeErrno">Linux errno observed by the sandbox probe.</param>
/// <param name="ProbedPath">Forbidden path probed by the confined app.</param>
/// <param name="SurfaceValidated">Whether the submitted sealed <c>memfd</c> surface passed <see cref="CompositorSurfaceTable"/> validation.</param>
/// <param name="SurfaceWidth">Validated surface width in pixels.</param>
/// <param name="SurfaceHeight">Validated surface height in pixels.</param>
/// <param name="AccountedBytes">Surface bytes accounted in <see cref="CompositorSurfaceTable"/>.</param>
/// <param name="ExitCode">Child exit code (0 on clean completion).</param>
/// <param name="Summary">Short single-line status summary for dashboard and telemetry.</param>
public sealed record DemoAppRunResult(
    bool Succeeded,
    bool SandboxProbePassed,
    int SandboxProbeErrno,
    string? ProbedPath,
    bool SurfaceValidated,
    int SurfaceWidth,
    int SurfaceHeight,
    ulong AccountedBytes,
    int ExitCode,
    string Summary);

/// <summary>
/// Keeps the demo app running after its verification, to show its frames.
/// </summary>
/// <param name="Width">Width in pixels of the surface requested from the app.</param>
/// <param name="Height">Height in pixels of the surface requested from the app.</param>
/// <param name="FrameInterval">Minimum time between two frames: the app waits for the acknowledgment of a frame before it renders the next one.</param>
/// <param name="Verified">Called once, with the client ID of the app and the result of the verification, when the first surface is accepted. The app is still running.</param>
public sealed record DemoAppLiveSession(int Width, int Height, TimeSpan FrameInterval, Action<uint, DemoAppRunResult> Verified);

/// <summary>
/// Launches <c>XenoAtom.Melody.DemoApp</c> strictly confined under <see cref="CapabilityBroker"/> and
/// <see cref="ComponentSupervisor"/> (its own file view + Landlock + seccomp + isolated namespaces + cgroup v2 +
/// <c>SOCK_SEQPACKET</c> capability FD), verifies the result of its sandbox probe, validates its submitted
/// sealed <c>memfd</c> <see cref="ClientSurfaceDescriptor"/> in <see cref="CompositorSurfaceTable"/>,
/// and enforces clean teardown and lease revocation.
/// </summary>
public sealed class DemoAppLauncher
{
    /// <summary>
    /// Paths of the system that the app must not find: the generations, the tools, the view of the OS image, which has the same inodes as
    /// <c>/</c>, and what its own <c>/proc</c> leaves out. The launcher checks that they exist, so that the app proves its view.
    /// </summary>
    internal static readonly IReadOnlyList<string> HiddenPaths =
        ["/melody/bin", "/sbin", "/mnt/os", "/mnt/os/melody/bin", "/dev/shm", "/proc/sys", "/proc/1"];

    /// <summary>The surface of the demo app shown by the host.</summary>
    public const uint SurfaceId = 1;

    private readonly CapabilityBroker _broker;
    private readonly ComponentSupervisor _supervisor;
    private readonly CompositorSurfaceTable _surfaceTable;
    private readonly DemoAppLauncherOptions _options;
    private readonly BoundedRingLogger? _logger;
    private readonly object _activeLock = new();
    private Task<DemoAppRunResult>? _activeSession;
    private CancellationTokenSource? _activeSessionCts;
    private readonly string _generationId;
    private uint _nextClientId;

    /// <summary>
    /// Initializes a new <see cref="DemoAppLauncher"/>.
    /// </summary>
    public DemoAppLauncher(
        CapabilityBroker broker,
        ComponentSupervisor supervisor,
        CompositorSurfaceTable surfaceTable,
        DemoAppLauncherOptions? options = null,
        BoundedRingLogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(broker);
        ArgumentNullException.ThrowIfNull(supervisor);
        ArgumentNullException.ThrowIfNull(surfaceTable);

        _broker = broker;
        _supervisor = supervisor;
        _surfaceTable = surfaceTable;
        options ??= new DemoAppLauncherOptions();
        _options = new DemoAppLauncherOptions
        {
            DotnetExecutable = options.DotnetExecutable,
            DotnetRoot = options.DotnetRoot,
            DemoAppAssemblyPath = options.DemoAppAssemblyPath,
            AppsRootDirectory = string.IsNullOrWhiteSpace(options.AppsRootDirectory)
                ? MelodySharedFrameworkInfo.DefaultAppsDirectory
                : options.AppsRootDirectory,
            UnprivilegedUid = options.UnprivilegedUid,
            UnprivilegedGid = options.UnprivilegedGid,
            SessionTimeout = options.SessionTimeout,
        };
        if (_options.UnprivilegedUid == 0 || _options.UnprivilegedGid == 0)
            throw new ArgumentException("Demo app must use a non-root identity.", nameof(options));
        if (_options.SessionTimeout <= TimeSpan.Zero || _options.SessionTimeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(options), "Session timeout must be positive and bounded.");
        _generationId = broker.ActiveCatalog.GenerationId;
        _logger = logger;
    }

    /// <summary>
    /// Builds the least-privilege <see cref="ComponentManifest"/> requested by <c>melody.demo</c>.
    /// </summary>
    public static ComponentManifest CreateDemoAppManifest() => new()
    {
        Id = DefaultPolicyFactory.DemoComponentId,
        Entry = DefaultPolicyFactory.DemoEntryAssembly,
        Use = new ResourceUsageRequest
        {
            Directories =
            [
                new DirectoryRequest
                {
                    Name = DefaultPolicyFactory.DemoDirectoryName,
                    Rights = ["read", "write", "create", "delete", "list"],
                },
            ],
            Devices = [],
            Services = [DefaultPolicyFactory.GraphicsServiceName],
        },
        Isolation = new IsolationRequest
        {
            Profile = IsolationProfile.App,
            Network = NetworkIsolationMode.None,
            MemoryMiB = 256,
        },
    };

    /// <summary>
    /// Stops and reaps any currently running confined demo app process (called during Stage 2 shutdown).
    /// </summary>
    public void StopActiveProcess()
    {
        Task? active;
        CancellationTokenSource? cts;
        lock (_activeLock)
        {
            active = _activeSession;
            cts = _activeSessionCts;
        }
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
        if (active is not null)
        {
            try
            {
                active.GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    /// <summary>
    /// Launches <c>XenoAtom.Melody.DemoApp</c> confined on Linux, conducts the IPC handshake and surface
    /// validation, waits for clean exit, and revokes/cleans up all resources.
    /// </summary>
    public Task<DemoAppRunResult> LaunchAndVerifyAsync(CancellationToken cancellationToken = default) =>
        LaunchAndVerifyAsync(null, cancellationToken);

    /// <summary>
    /// Launches and verifies the demo app as <see cref="LaunchAndVerifyAsync(CancellationToken)"/>. With <paramref name="live"/>,
    /// the app then keeps submitting frames until it is stopped by <paramref name="cancellationToken"/> or
    /// <see cref="StopActiveProcess"/>: the returned task only completes earlier when the app stops by itself, which is a failure.
    /// </summary>
    /// <param name="live">The live session, or <see langword="null"/> to verify a single frame and the clean exit of the app.</param>
    /// <param name="cancellationToken">A token to stop the app.</param>
    public Task<DemoAppRunResult> LaunchAndVerifyAsync(DemoAppLiveSession? live, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_activeLock)
        {
            if (_activeSession is { IsCompleted: false }) return _activeSession;
            var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _activeSessionCts = linked;
            return _activeSession = Task.Run(async () =>
            {
                try { return await LaunchCoreAsync(live, linked.Token).ConfigureAwait(false); }
                finally
                {
                    lock (_activeLock)
                    {
                        _activeSessionCts = null;
                        linked.Dispose();
                    }
                }
            });
        }
    }

    private async Task<DemoAppRunResult> LaunchCoreAsync(DemoAppLiveSession? live, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ComponentManifest manifest = CreateDemoAppManifest();
        PolicyCatalog catalog = _broker.ActiveCatalog;
        PolicyEvaluationResult preCheck = CapabilityPolicyEvaluator.Evaluate(catalog, manifest);
        if (!preCheck.IsAllowed || preCheck.Grant is null || catalog.GenerationId != _generationId ||
            !preCheck.Grant.Directories.TryGetValue(DefaultPolicyFactory.DemoDirectoryName, out var grantedDirectory) ||
            grantedDirectory.Rights != DirectoryRights.ReadWrite || !grantedDirectory.NoSymlinks || !grantedDirectory.NoCrossMount)
        {
            string reason = string.Join("; ", preCheck.DenialReasons);
            _logger?.Error("demo", $"Policy denied launch of '{manifest.Id}': {reason}");
            return new DemoAppRunResult(false, false, 0, null, false, 0, 0, 0, -1, $"DENIED BY POLICY: {reason}");
        }

        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            const string msg = "SKIPPED (Linux confinement host required)";
            _logger?.Info("demo", msg);
            return new DemoAppRunResult(false, false, 0, null, false, 0, 0, 0, -1, msg);
        }

        string? demoDll = ResolveDemoAssemblyPath(out string? resolveError);
        if (demoDll is null)
        {
            string msg = resolveError ?? $"UNAVAILABLE ({DefaultPolicyFactory.DemoEntryAssembly} not found)";
            _logger?.Warn("demo", msg);
            return new DemoAppRunResult(false, false, 0, null, false, 0, 0, 0, -1, msg);
        }

        // Ensure granted app-data directory exists and is owned by the unprivileged demo identity.
        string appDataDir = grantedDirectory.HostPath;
        using var appDataFd = PrivateDirectory.OpenOrCreate(appDataDir, _options.UnprivilegedUid, _options.UnprivilegedGid);

        var pairRes = UnixSocket.SocketPair(SocketType.SeqPacket | SocketType.CloExec | SocketType.NonBlocking);
        if (pairRes.IsError)
        {
            string msg = $"IPC SOCKETPAIR FAILED ({pairRes.Error})";
            _logger?.Error("demo", msg);
            return new DemoAppRunResult(false, false, 0, null, false, 0, 0, 0, -1, msg);
        }

        OwnedFd brokerSocketFd = pairRes.Value.First;
        OwnedFd childSocketFd = pairRes.Value.Second;
        OwnedFd? stderrReadFd = null;
        OwnedFd? stderrWriteFd = null;
        SeqPacketChannel? brokerChannel = null;
        SupervisedProcess? process = null;
        ComponentInstanceBinding? binding = null;
        ServiceEndpoint? graphicsEndpoint = null;
        uint clientId = Interlocked.Increment(ref _nextClientId);
        if (clientId == 0)
        {
            clientId = Interlocked.Increment(ref _nextClientId);
        }

        try
        {
            var stderrPipeRes = LinuxIO.Pipe2(PipeFlags.CloExec | PipeFlags.NonBlocking);
            if (stderrPipeRes.IsSuccess)
            {
                (stderrReadFd, stderrWriteFd) = stderrPipeRes.Value;
            }

            CheckHiddenPaths(HiddenPaths);
            // Mount just the socket, not its parent. The listener owns the pathname, even on a failed launch.
            string probePath = $"/run/melody-demo-probe-{Guid.NewGuid():N}.sock";
            using var probeSocket = ListenOnProbeSocket(probePath);

            string demoDir = Path.GetDirectoryName(Path.GetFullPath(demoDll)) ?? "/melody/bin";
            var env = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["DOTNET_ROOT"] = _options.DotnetRoot,
                ["PATH"] = _options.DotnetRoot,
                ["HOME"] = appDataDir,
                ["TMPDIR"] = appDataDir,
                ["DOTNET_EnableWriteXorExecute"] = "1",
            };

            using (FdPin childPin = childSocketFd.Pin())
            using (FdPin? stderrWritePin = stderrWriteFd?.Pin())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ReferenceEquals(catalog, _broker.ActiveCatalog))
                    throw new UnauthorizedAccessException("Policy changed before demo launch.");
                var fdMappings = new List<FdMapping>
                {
                    new(childPin.Fd, DemoAppIpcCodec.DefaultIpcFd, KeepCloExec: false),
                };
                if (stderrWritePin is not null)
                {
                    fdMappings.Add(new FdMapping(stderrWritePin.Fd, 2, KeepCloExec: false));
                }

                var launchSpec = new ComponentLaunchSpec
                {
                    Grant = preCheck.Grant,
                    ExecutablePath = _options.DotnetExecutable,
                    Arguments =
                    [
                        _options.DotnetExecutable,
                        demoDll,
                        "--ipc-fd",
                        DemoAppIpcCodec.DefaultIpcFd.ToString(CultureInfo.InvariantCulture),
                        "--probe-socket",
                        probePath,
                        .. HiddenPaths.SelectMany(static path => new[] { "--hidden-path", path }),
                        .. live is null ? Array.Empty<string>() : ["--live", string.Create(CultureInfo.InvariantCulture, $"{live.Width}x{live.Height}")],
                    ],
                    Environment = env,
                    ReadOnlyRuntimePaths = [.. GetReadOnlyRuntimePaths(_options.DotnetRoot, demoDir), probePath],
                    Uid = _options.UnprivilegedUid,
                    Gid = _options.UnprivilegedGid,
                    WorkingDirectory = appDataDir,
                    ExtraFdMappings = fdMappings,
                };

                process = _supervisor.Launch(launchSpec);
                _logger?.Info("demo", $"DemoApp started (pid={process.Pid}).");
                if (_logger is not null) LogFileView(_logger, process);
            }

            // Close parent's copy of child's socket and stderr write ends immediately after spawn.
            childSocketFd.Dispose();
            stderrWriteFd?.Dispose();
            stderrWriteFd = null;

            // Bind live PID to CapabilityBroker and authorize melody.graphics service.
            PolicyEvaluationResult reg = _broker.RegisterComponent(
                manifest,
                process.Pid,
                _options.UnprivilegedUid,
                _options.UnprivilegedGid,
                out binding);
            if (!reg.IsAllowed || binding is null || !ReferenceEquals(catalog, _broker.ActiveCatalog) ||
                binding.Grant.GenerationId != _generationId)
            {
                string msg = $"BROKER REGISTRATION DENIED: {string.Join("; ", reg.DenialReasons)}";
                _logger?.Error("demo", msg);
                return new DemoAppRunResult(false, false, 0, null, false, 0, 0, 0, -1, msg);
            }

            if (!_broker.TryAuthorizeService(binding.Lease.LeaseId, DefaultPolicyFactory.GraphicsServiceName, out graphicsEndpoint) ||
                graphicsEndpoint is null)
            {
                const string msg = "BROKER DENIED melody.graphics SERVICE";
                _logger?.Error("demo", msg);
                return new DemoAppRunResult(false, false, 0, null, false, 0, 0, 0, -1, msg);
            }

            brokerChannel = new SeqPacketChannel(brokerSocketFd);
            brokerSocketFd = null!; // Ownership transferred to brokerChannel.

            // Handle the IPC handshake and surface submission on the broker channel.
            Func<bool> checkPeerAlive = () => !process.TryPollExit(out _) && ReferenceEquals(catalog, _broker.ActiveCatalog) &&
                !binding.Lease.IsRevoked;
            DemoAppRunResult ipcResult = await HandleClientSessionAsync(
                brokerChannel,
                _surfaceTable,
                clientId,
                _options.SessionTimeout,
                cancellationToken,
                checkPeerAlive,
                logger: _logger).ConfigureAwait(false);

            probeSocket.Dispose(); // The probe runs before Hello, not throughout the live session.

            if (ipcResult.Succeeded && live is not null)
            {
                ipcResult = ipcResult with { Summary = FormatVerifiedSummary(ipcResult) };
                _logger?.Info("demo", $"DemoApp verification completed: {ipcResult.Summary}");
                live.Verified(clientId, ipcResult);
                ipcResult = await RunLiveSessionAsync(
                    brokerChannel,
                    _surfaceTable,
                    clientId,
                    ipcResult,
                    live.FrameInterval,
                    _options.SessionTimeout,
                    cancellationToken,
                    checkPeerAlive,
                    registerSurfaceOverride: null,
                    frameReceived: frame =>
                    {
                        // What the app reports about its rendering, without waiting for its exit
                        if (frame % 30 == 1 && ReadBoundedPipeText(stderrReadFd, maxBytes: 1024) is { Length: > 0 } text)
                        {
                            _logger?.Info("demo", $"DemoApp: {text}");
                        }
                    },
                    _logger).ConfigureAwait(false);
            }

            // Wait briefly for the confined demo app to exit cleanly with code 0.
            int exitCode = await WaitForChildExitAsync(process, TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            string stderrSnippet = ReadBoundedPipeText(stderrReadFd, maxBytes: 4096);
            bool allOk = ipcResult.Succeeded && exitCode == 0 && ReferenceEquals(catalog, _broker.ActiveCatalog) && !binding.Lease.IsRevoked;
            if (!allOk && !string.IsNullOrWhiteSpace(stderrSnippet))
            {
                _logger?.Warn("demo", $"DemoApp stderr: {stderrSnippet}");
            }

            string finalSummary = allOk ? FormatVerifiedSummary(ipcResult) : $"{ipcResult.Summary} (exit={exitCode})";

            _logger?.Info("demo", live is null ? $"DemoApp verification completed: {finalSummary}" : $"DemoApp stopped: {finalSummary}");
            return ipcResult with { Succeeded = allOk, ExitCode = exitCode, Summary = finalSummary };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.Error("demo", $"DemoApp launch failed: {ex.Message}");
            return new DemoAppRunResult(false, false, 0, null, false, 0, 0, 0, -1, $"FAIL: {ex.Message}");
        }
        finally
        {
            // Even a cleanly exited parent can leave descendants in its cgroup.
            // Stop/reap first; neither a lease nor a duplicated surface FD revokes a child.
            try
            {
                process?.StopAndReap(TimeSpan.FromSeconds(2));
            }
            finally
            {
                if (binding is not null)
                {
                    _broker.RevokeLease(binding.Lease.LeaseId);
                }
                _surfaceTable.CleanupClient(clientId);
                graphicsEndpoint?.Dispose();
                brokerChannel?.Dispose();
                brokerSocketFd?.Dispose();
                childSocketFd.Dispose();
                stderrReadFd?.Dispose();
                stderrWriteFd?.Dispose();
                process?.Dispose();
            }
        }
    }

    internal static void CheckHiddenPaths(IReadOnlyList<string> paths)
    {
        // Follow the last link as the app will. Path.Exists also counts a dangling link.
        var how = OpenHow.Create(OpenFlags.Path | OpenFlags.CloExec);
        foreach (string path in paths)
        {
            LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), in how)
                .ThrowIfError($"open sandbox check path '{path}' on the system").Dispose();
        }
    }

    // What the kernel shows for the process, not what the app says of itself.
    private static void LogFileView(BoundedRingLogger logger, SupervisedProcess process)
    {
        try
        {
            string proc = $"/proc/{process.Pid}";
            string mounts = string.Join("; ", File.ReadLines(proc + "/mountinfo").Select(static line => line.Split(' '))
                .Select(static fields => $"{fields[4]} {fields[5].Replace(",relatime", "", StringComparison.Ordinal)}"));
            string names = string.Join(' ', Directory.EnumerateFileSystemEntries(proc + "/root/").Select(Path.GetFileName).Order(StringComparer.Ordinal));
            // An auto-reaped app can already have exited and its numeric PID can be reused.
            if (process.TryPollExit(out _)) return;
            logger.Info("demo", $"DemoApp mounts: {mounts}");
            logger.Info("demo", $"DemoApp root: {names}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.Warn("demo", $"DemoApp file view is not available: {ex.Message}");
        }
    }

    internal static Sockets.Socket ListenOnProbeSocket(string path)
    {
        // A bound UnixDomainSocketEndPoint owns its pathname until Dispose, including on setup failure.
        var socket = new Sockets.Socket(Sockets.AddressFamily.Unix, Sockets.SocketType.Stream, Sockets.ProtocolType.Unspecified);
        try
        {
            socket.Bind(new Sockets.UnixDomainSocketEndPoint(path));
            // DAC must allow the demo user to connect so that the probe measures Landlock.
            LinuxFs.FchmodAt(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), 0x1B6 /* 0666 */).ThrowIfError("chmod demo probe socket");
            socket.Listen(1);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Gets what the app may read besides its own data: the runtime, its libraries and data, and its own directory.
    /// The app sees nothing else.
    /// </summary>
    internal static IReadOnlyList<string> GetReadOnlyRuntimePaths(string dotnetRoot, string appDirectory) =>
    [
        dotnetRoot,
        MelodySharedFrameworkInfo.PersistentSharedFrameworksRoot,
        "/usr/lib",
        "/lib",
        "/etc",
        "/usr/share/icu",
        "/usr/share/vulkan", // Manifests of the Vulkan drivers: without device access, only Lavapipe works
        "/proc",
        "/sys/devices/system/cpu",
        "/sys/fs/cgroup",
        "/dev/null",
        "/dev/zero",
        "/dev/urandom",
        appDirectory,
    ];

    private static string FormatVerifiedSummary(DemoAppRunResult result) =>
        $"PASS ({result.SurfaceWidth}x{result.SurfaceHeight} sealed memfd, sandbox denial verified)";

    private static string ReadBoundedPipeText(OwnedFd? pipeReadFd, int maxBytes)
    {
        if (pipeReadFd is null || maxBytes <= 0 || !LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return string.Empty;
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            int total = 0;
            using FdLease lease = pipeReadFd.Borrow();
            while (total < maxBytes)
            {
                LinuxResult<int> read = LinuxIO.Read(lease.Fd, buffer.AsSpan(total, maxBytes - total));
                if (read.IsSuccess)
                {
                    if (read.Value <= 0)
                    {
                        break;
                    }

                    total += read.Value;
                    continue;
                }

                if (read.Error == LinuxError.Interrupted)
                {
                    continue;
                }

                break;
            }

            return total == 0 ? string.Empty : System.Text.Encoding.UTF8.GetString(buffer, 0, total).Trim();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Drives the broker side of the V1b demo IPC protocol (<c>Hello</c> -> <c>HelloAck</c> ->
    /// <c>SubmitSurface</c> + sealed <c>memfd</c> -> <c>SubmitSurfaceAck</c>) over any <see cref="SeqPacketChannel"/>.
    /// Factored out so host unit tests can exercise the exact protocol and <see cref="CompositorSurfaceTable"/>
    /// validation deterministically on Windows and Linux.
    /// </summary>
    public static Task<DemoAppRunResult> HandleClientSessionAsync(
        SeqPacketChannel channel,
        CompositorSurfaceTable surfaceTable,
        uint clientId,
        TimeSpan timeout,
        CancellationToken cancellationToken = default,
        Func<bool>? checkPeerAlive = null,
        BoundedRingLogger? logger = null) =>
        HandleClientSessionCoreAsync(
            channel,
            surfaceTable,
            clientId,
            timeout,
            cancellationToken,
            checkPeerAlive,
            registerSurfaceOverride: null,
            logger);

    internal static async Task<DemoAppRunResult> HandleClientSessionCoreAsync(
        SeqPacketChannel channel,
        CompositorSurfaceTable surfaceTable,
        uint clientId,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Func<bool>? checkPeerAlive,
        Func<ClientSurfaceDescriptor, OwnedFd, SurfaceValidationResult>? registerSurfaceOverride,
        BoundedRingLogger? logger)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(surfaceTable);
        ArgumentOutOfRangeException.ThrowIfZero(clientId);
        cancellationToken.ThrowIfCancellationRequested();
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        long deadline = Environment.TickCount64 + (long)Math.Max(100, timeout.TotalMilliseconds);

        // 1. Receive Hello carrying the result of the sandbox probe.
        using SeqPacketMessage? helloMsg = await ReceiveNextMessageAsync(channel, deadline, checkPeerAlive, cancellationToken).ConfigureAwait(false);
        if (helloMsg is null)
        {
            return new DemoAppRunResult(false, false, 0, null, false, 0, 0, 0, -1, "FAIL: TIMEOUT OR PEER CLOSED BEFORE HELLO");
        }

        if (helloMsg.Header.MessageType != DemoAppIpcCodec.MsgHello ||
            helloMsg.Header.CorrelationId != 1 || helloMsg.Header.Flags != 0 ||
            helloMsg.ReceivedFds.Count != 0 ||
            !DemoAppIpcCodec.TryDecodeHello(helloMsg.Payload, out DemoAppIpcCodec.HelloPayload hello))
        {
            return new DemoAppRunResult(false, false, 0, null, false, 0, 0, 0, -1, "FAIL: MALFORMED HELLO PACKET");
        }

        // Send HelloAck (status 0 = ok, 1 = sandbox probe failed).
        bool sandboxPassed = hello.SandboxProbePassed && hello.ProbedPath == "/" &&
            hello.SandboxProbeErrno == LinuxError.PermissionDenied.Code;
        uint helloStatus = sandboxPassed ? 0u : 1u;
        byte[] helloAckPayload = DemoAppIpcCodec.EncodeHelloAck(clientId, helloStatus);
        if (!TrySendWithRetry(channel, DemoAppIpcCodec.MsgHelloAck, helloMsg.Header.CorrelationId, helloAckPayload, deadline, cancellationToken))
        {
            return new DemoAppRunResult(false, hello.SandboxProbePassed, hello.SandboxProbeErrno, hello.ProbedPath, false, 0, 0, 0, -1, "FAIL: COULD NOT SEND HELLO ACK");
        }

        if (!sandboxPassed)
        {
            logger?.Error("demo", $"Sandbox probe of the demo app FAILED for '{hello.ProbedPath}' (errno={hello.SandboxProbeErrno})!");
            return new DemoAppRunResult(false, false, hello.SandboxProbeErrno, hello.ProbedPath, false, 0, 0, 0, -1, $"FAIL: SANDBOX PROBE FAILED FOR '{hello.ProbedPath}' (errno={hello.SandboxProbeErrno})");
        }

        // 2. Receive SubmitSurface with 1 sealed memfd descriptor via SCM_RIGHTS.
        return await ReceiveSurfaceAsync(
            channel,
            surfaceTable,
            clientId,
            correlationId: 2,
            new DemoAppRunResult(false, true, hello.SandboxProbeErrno, hello.ProbedPath, false, 0, 0, 0, -1, string.Empty),
            deadline,
            cancellationToken,
            checkPeerAlive,
            registerSurfaceOverride,
            logger).ConfigureAwait(false);
    }

    /// <summary>
    /// Receives the frames after the first one, each one replacing the surface of the previous one, until the client stops.
    /// </summary>
    /// <returns>Why the client stopped. A cancellation throws instead.</returns>
    internal static async Task<DemoAppRunResult> RunLiveSessionAsync(
        SeqPacketChannel channel,
        CompositorSurfaceTable surfaceTable,
        uint clientId,
        DemoAppRunResult verified,
        TimeSpan frameInterval,
        TimeSpan frameTimeout,
        CancellationToken cancellationToken,
        Func<bool>? checkPeerAlive,
        Func<ClientSurfaceDescriptor, OwnedFd, SurfaceValidationResult>? registerSurfaceOverride,
        Action<int>? frameReceived,
        BoundedRingLogger? logger)
    {
        // The client starts its Vulkan driver before the first of these frames, which is slow on an emulated CPU
        TimeSpan firstFrameTimeout = TimeSpan.FromSeconds(Math.Max(60, frameTimeout.TotalSeconds));
        for (int frame = 1; ; frame++)
        {
            long start = Environment.TickCount64;
            DemoAppRunResult result = await ReceiveSurfaceAsync(
                channel,
                surfaceTable,
                clientId,
                correlationId: (ulong)frame + 2,
                verified,
                start + (long)(frame == 1 ? firstFrameTimeout : frameTimeout).TotalMilliseconds,
                cancellationToken,
                checkPeerAlive,
                registerSurfaceOverride,
                logger).ConfigureAwait(false);
            if (!result.Succeeded)
            {
                return result with { Summary = $"STOPPED AFTER {frame} FRAMES: {result.Summary}" };
            }

            frameReceived?.Invoke(frame);

            // The client has at most one frame waiting, so not receiving it is what limits its frame rate
            long remaining = (long)frameInterval.TotalMilliseconds - (Environment.TickCount64 - start);
            if (remaining > 0)
            {
                await Task.Delay((int)remaining, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<DemoAppRunResult> ReceiveSurfaceAsync(
        SeqPacketChannel channel,
        CompositorSurfaceTable surfaceTable,
        uint clientId,
        ulong correlationId,
        DemoAppRunResult session,
        long deadline,
        CancellationToken cancellationToken,
        Func<bool>? checkPeerAlive,
        Func<ClientSurfaceDescriptor, OwnedFd, SurfaceValidationResult>? registerSurfaceOverride,
        BoundedRingLogger? logger)
    {
        DemoAppRunResult failed = session with { Succeeded = false, SurfaceValidated = false, SurfaceWidth = 0, SurfaceHeight = 0, AccountedBytes = 0, ExitCode = -1 };
        using SeqPacketMessage? surfMsg = await ReceiveNextMessageAsync(channel, deadline, checkPeerAlive, cancellationToken).ConfigureAwait(false);
        if (surfMsg is null)
        {
            return failed with { Summary = "FAIL: TIMEOUT OR PEER CLOSED BEFORE SURFACE" };
        }

        if (surfMsg.Header.MessageType != DemoAppIpcCodec.MsgSubmitSurface ||
            surfMsg.Header.CorrelationId != correlationId || surfMsg.Header.Flags != 0 ||
            surfMsg.ReceivedFds.Count != 1 ||
            !DemoAppIpcCodec.TryDecodeSubmitSurface(surfMsg.Payload, out DemoAppIpcCodec.SubmitSurfacePayload submit))
        {
            return failed with { Summary = "FAIL: MALFORMED SURFACE SUBMISSION" };
        }

        var descriptor = new ClientSurfaceDescriptor(
            ClientId: clientId,
            SurfaceId: submit.SurfaceId,
            Width: submit.Width,
            Height: submit.Height,
            Format: submit.Format,
            Modifier: submit.Modifier,
            BackingKind: submit.BackingKind,
            Planes: submit.Planes);

        SurfaceValidationResult validation;
        if (registerSurfaceOverride is not null)
        {
            validation = registerSurfaceOverride(descriptor, surfMsg.ReceivedFds[0]);
        }
        else
        {
            // Verify immutable, non-executable regular-file backing BEFORE registration;
            // a writable or executable object must never become visible to the compositor.
            using (var received = surfMsg.ReceivedFds[0].Borrow())
            {
                var immutable = SealedBlobHelper.VerifyImmutableBlob(received.Fd, (long)Math.Min(surfaceTable.Policy.MaxBytesPerClient, (ulong)long.MaxValue));
                validation = immutable.IsSuccess ? SurfaceValidationResult.Ok(0) :
                    SurfaceValidationResult.Fail(SurfaceValidationError.MissingRequiredMemFdSeals, "Demo backing must be an immutable non-executable memfd.");
            }
            if (validation.IsValid)
            {
                // The table consumes ownership on success, rejection, and exceptions.
                OwnedFd transferredFd = new(surfMsg.ReceivedFds[0].Detach());
                validation = surfaceTable.TryRegisterSurface(
                    descriptor, [transferredFd], acquireFence: null, releaseFence: null, out _);
            }
        }

        byte[] surfAckPayload = DemoAppIpcCodec.EncodeSubmitSurfaceAck(
            submit.SurfaceId,
            validation.Error,
            validation.ComputedByteSize);
        bool acknowledged;
        try
        {
            acknowledged = TrySendWithRetry(channel, DemoAppIpcCodec.MsgSubmitSurfaceAck, surfMsg.Header.CorrelationId, surfAckPayload, deadline, cancellationToken);
        }
        catch
        {
            surfaceTable.RemoveSurface(clientId, submit.SurfaceId);
            throw;
        }
        failed = failed with { SurfaceWidth = submit.Width, SurfaceHeight = submit.Height };
        if (!acknowledged)
        {
            surfaceTable.RemoveSurface(clientId, submit.SurfaceId);
            return failed with { SurfaceValidated = validation.IsValid, Summary = "FAIL: COULD NOT SEND SURFACE ACK" };
        }

        if (!validation.IsValid)
        {
            logger?.Warn("demo", $"DemoApp surface rejected by CompositorSurfaceTable: {validation.Error} ({validation.Message})");
            return failed with { ExitCode = 0, Summary = $"FAIL: SURFACE REJECTED ({validation.Error})" };
        }

        return session with
        {
            Succeeded = true,
            SurfaceValidated = true,
            SurfaceWidth = submit.Width,
            SurfaceHeight = submit.Height,
            AccountedBytes = validation.ComputedByteSize,
            ExitCode = 0,
            Summary = $"PASS ({submit.Width}x{submit.Height}, {validation.ComputedByteSize} B, sandbox denied '{session.ProbedPath}')",
        };
    }

    private static async Task<SeqPacketMessage?> ReceiveNextMessageAsync(
        SeqPacketChannel channel,
        long deadlineTickMs,
        Func<bool>? checkPeerAlive,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (Environment.TickCount64 < deadlineTickMs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (checkPeerAlive is not null && !checkPeerAlive()) return null;
            SeqPacketStatus status = channel.TryReceive(out SeqPacketMessage? msg, out _, cancellationToken);
            if (status == SeqPacketStatus.Ok)
            {
                return msg;
            }

            if (status == SeqPacketStatus.WouldBlock)
            {
                if (checkPeerAlive is not null && !checkPeerAlive())
                {
                    // One final non-blocking read in case the peer wrote and exited immediately.
                    if (channel.TryReceive(out SeqPacketMessage? finalMsg, out _, cancellationToken) == SeqPacketStatus.Ok)
                    {
                        return finalMsg;
                    }

                    return null;
                }

                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return null;
    }

    private static bool TrySendWithRetry(
        SeqPacketChannel channel,
        ushort messageType,
        ulong correlationId,
        ReadOnlySpan<byte> payload,
        long deadlineTickMs,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (Environment.TickCount64 < deadlineTickMs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SeqPacketStatus status = channel.TrySend(messageType, correlationId, payload, ReadOnlySpan<BorrowedFd>.Empty, 0, out _);
            if (status == SeqPacketStatus.Ok)
            {
                return true;
            }

            if (status == SeqPacketStatus.WouldBlock)
            {
                Thread.Sleep(5);
                continue;
            }

            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return false;
    }

    private static async Task<int> WaitForChildExitAsync(
        SupervisedProcess process,
        TimeSpan waitTimeout,
        CancellationToken cancellationToken)
    {
        long deadline = Environment.TickCount64 + (long)waitTimeout.TotalMilliseconds;
        cancellationToken.ThrowIfCancellationRequested();
        while (Environment.TickCount64 < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.TryPollExit(out ProcessExitStatus status))
            {
                return status.ExitCode;
            }

            await Task.Delay(15, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return -1;
    }

    internal string? ResolveDemoAssemblyPath(out string? error)
    {
        error = null;
        if (!string.IsNullOrWhiteSpace(_options.DemoAppAssemblyPath))
        {
            if (!File.Exists(_options.DemoAppAssemblyPath))
            {
                error = $"UNAVAILABLE ({Path.GetFileName(_options.DemoAppAssemblyPath)} not found)";
                return null;
            }

            return _options.DemoAppAssemblyPath;
        }

        string installedAppDir = Path.Combine(_options.AppsRootDirectory, DefaultPolicyFactory.DemoComponentId);
        if (Directory.Exists(installedAppDir))
        {
            // Installed package directory MUST satisfy the authoritative melody-app.json manifest contract (fail closed).
            string manifestPath = Path.Combine(installedAppDir, MelodySharedFrameworkInfo.ManifestFileName);
            if (!File.Exists(manifestPath))
            {
                error = $"INVALID APP PACKAGE (missing {MelodySharedFrameworkInfo.ManifestFileName} in '{installedAppDir}')";
                return null;
            }

            MelodyAppManifest manifest;
            try
            {
                manifest = MelodyAppManifest.Load(manifestPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                error = $"INVALID APP PACKAGE ({ex.Message})";
                return null;
            }

            if (!string.Equals(manifest.Id, DefaultPolicyFactory.DemoComponentId, StringComparison.Ordinal))
            {
                error = $"INVALID APP PACKAGE (manifest id '{manifest.Id}' does not match '{DefaultPolicyFactory.DemoComponentId}')";
                return null;
            }

            if (!string.Equals(manifest.EntryAssembly, DefaultPolicyFactory.DemoEntryAssembly, StringComparison.Ordinal))
            {
                error = $"INVALID APP PACKAGE (manifest entry '{manifest.EntryAssembly}' does not match '{DefaultPolicyFactory.DemoEntryAssembly}')";
                return null;
            }

            string entryPath = manifest.ResolveEntryAssemblyPath(installedAppDir);
            if (!IsRegularNonSymlinkFile(entryPath))
            {
                error = $"INVALID APP PACKAGE (entry assembly '{manifest.EntryAssembly}' missing or symlink)";
                return null;
            }

            string entryBase = manifest.EntryAssembly[..^4];
            string runtimeConfigPath = Path.Combine(installedAppDir, entryBase + ".runtimeconfig.json");
            string depsPath = Path.Combine(installedAppDir, entryBase + ".deps.json");
            if (!IsRegularNonSymlinkFile(runtimeConfigPath) || !IsRegularNonSymlinkFile(depsPath))
            {
                error = $"INVALID APP PACKAGE (missing runtimeconfig.json or deps.json in '{installedAppDir}')";
                return null;
            }

            if (!ValidateRuntimeConfigMatchesManifest(runtimeConfigPath, manifest, out string? fwMismatch))
            {
                error = $"INVALID APP PACKAGE ({fwMismatch})";
                return null;
            }

            return entryPath;
        }

        // Legacy/dev compatibility fallback only when no installed app package exists under AppsRootDirectory.
        string fallback = Path.Combine(AppContext.BaseDirectory, DefaultPolicyFactory.DemoEntryAssembly);
        if (!File.Exists(fallback))
        {
            error = $"UNAVAILABLE ({DefaultPolicyFactory.DemoEntryAssembly} not found)";
            return null;
        }

        return fallback;
    }

    private static bool IsRegularNonSymlinkFile(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            FileAttributes attrs = File.GetAttributes(path);
            return (attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool ValidateRuntimeConfigMatchesManifest(string runtimeConfigPath, MelodyAppManifest manifest, out string? error)
    {
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(runtimeConfigPath));
            if (!doc.RootElement.TryGetProperty("runtimeOptions", out var rtOpts) ||
                !rtOpts.TryGetProperty("framework", out var fw) ||
                !fw.TryGetProperty("name", out var nameProp) ||
                !fw.TryGetProperty("version", out var verProp))
            {
                error = "runtimeconfig.json missing runtimeOptions.framework";
                return false;
            }

            string? rcName = nameProp.GetString();
            string? rcVer = verProp.GetString();
            if (!string.Equals(rcName, manifest.FrameworkName, StringComparison.Ordinal) ||
                !string.Equals(rcVer, manifest.FrameworkVersion, StringComparison.Ordinal))
            {
                error = $"runtimeconfig framework '{rcName} {rcVer}' disagrees with manifest '{manifest.FrameworkName} {manifest.FrameworkVersion}'";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            error = $"malformed runtimeconfig.json: {ex.Message}";
            return false;
        }
    }

}
