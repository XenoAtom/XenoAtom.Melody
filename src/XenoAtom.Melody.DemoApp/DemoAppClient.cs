// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Globalization;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Melody.Graphics.Compositor;
using XenoAtom.Melody.Ipc;
using Sockets = System.Net.Sockets;

namespace XenoAtom.Melody.DemoApp;

/// <summary>
/// Outcome of the confined demo app's negative sandbox self-check verifying that unauthorized paths
/// outside its granted capability directory are denied by the Linux kernel (<c>EACCES</c>/<c>EPERM</c>).
/// </summary>
/// <param name="Passed">Whether access to the forbidden path was denied by the kernel.</param>
/// <param name="ObservedErrno">Linux errno observed (e.g. <c>EACCES</c> = 13).</param>
/// <param name="ProbedPath">The forbidden path probed, or the operation that was not denied.</param>
public readonly record struct SandboxProbeResult(bool Passed, int ObservedErrno, string ProbedPath);

/// <summary>
/// Outcome of executing a complete <see cref="DemoAppClient"/> IPC session with <c>XenoAtom.Melody.System</c>.
/// </summary>
public sealed record DemoAppExecutionResult(
    bool Succeeded,
    uint AssignedClientId,
    SandboxProbeResult SandboxProbe,
    SurfaceValidationError SurfaceValidationError,
    ulong AccountedBytes,
    string Message);

/// <summary>
/// Confined V1b Melody application client that performs a negative sandbox probe, renders each RGBA8 frame
/// (a test pattern, then the frames of an <see cref="IDemoFrameSource"/> in a live session) into an immutably sealed Linux <c>memfd</c>
/// (<c>MFD_CLOEXEC | MFD_ALLOW_SEALING | MFD_NOEXEC_SEAL</c> + <c>F_SEAL_SHRINK | F_SEAL_GROW | F_SEAL_WRITE | F_SEAL_SEAL</c>),
/// transmits a <see cref="ClientSurfaceDescriptor"/> + <c>memfd</c> FD over <see cref="SeqPacketChannel"/>
/// (<c>SCM_RIGHTS</c>), and awaits broker acknowledgment.
/// </summary>
public static class DemoAppClient
{
    /// <summary>
    /// Forbidden paths probed during the negative sandbox self-check: the generations and the tools of the system, the view of
    /// the OS image, which is the same inode as <c>/</c>, and last <c>/</c>, which the broker expects in the report.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultForbiddenPaths =
        Array.AsReadOnly(new[] { "/melody/bin", "/sbin", "/mnt/os/melody/bin", "/mnt/os", "/" });

    /// <summary>
    /// Resolves the inherited IPC socket FD from CLI arguments (<c>--ipc-fd &lt;n&gt;</c>),
    /// <c>MELODY_IPC_FD</c> environment variable, or <see cref="DemoAppProtocol.DefaultIpcFd"/>.
    /// </summary>
    /// <exception cref="ArgumentException">An explicitly supplied FD is invalid or uses a reserved slot.</exception>
    public static int ResolveInheritedIpcFd(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--ipc-fd", StringComparison.Ordinal))
            {
                if (i + 1 < args.Length && int.TryParse(args[i + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int cliFd) &&
                    cliFd >= 4) return cliFd;
                throw new ArgumentException("IPC FD must be at least 4; slot 3 belongs to readiness.", nameof(args));
            }
        }

        string? envRaw = Environment.GetEnvironmentVariable(DemoAppProtocol.IpcFdEnvVar);
        if (envRaw is not null)
        {
            if (int.TryParse(envRaw, NumberStyles.None, CultureInfo.InvariantCulture, out int envFd) && envFd >= 4) return envFd;
            throw new ArgumentException("Invalid inherited IPC FD environment value.");
        }

        return DemoAppProtocol.DefaultIpcFd;
    }

    /// <summary>
    /// Gets the size requested by the host for a live session (<c>--live &lt;width&gt;x&lt;height&gt;</c>).
    /// </summary>
    /// <param name="args">The arguments of the application.</param>
    /// <returns>The size of the surface in pixels, or <see langword="null"/> to submit a single frame.</returns>
    /// <exception cref="ArgumentException">The size is missing or invalid.</exception>
    public static (int Width, int Height)? ResolveLiveSize(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        int index = Array.IndexOf(args, "--live");
        if (index < 0) return null;

        string[] parts = index + 1 < args.Length ? args[index + 1].Split('x') : [];
        if (parts.Length == 2 &&
            int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int width) && width is > 0 and <= 8192 &&
            int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int height) && height is > 0 and <= 8192)
        {
            return (width, height);
        }
        throw new ArgumentException("--live requires a surface size such as 640x360.", nameof(args));
    }

    /// <summary>
    /// Performs the negative sandbox self-check by attempting to open forbidden paths outside the component's
    /// granted directory using Linux <c>openat2(2)</c>. Succeeds ONLY if EVERY probed path is denied by the kernel
    /// with Landlock's <see cref="LinuxError.PermissionDenied"/>.
    /// The default probes directories that exist and that every user can read, not a missing file or a DAC-protected secret.
    /// </summary>
    /// <param name="forbiddenPaths">The paths that must not be opened, or <see langword="null"/> for <see cref="DefaultForbiddenPaths"/>.</param>
    public static SandboxProbeResult RunNegativeSandboxProbe(IReadOnlyList<string>? forbiddenPaths = null)
    {
        IReadOnlyList<string> paths = forbiddenPaths ?? DefaultForbiddenPaths;
        if (paths.Count == 0)
        {
            return new SandboxProbeResult(false, 0, string.Empty);
        }

        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return new SandboxProbeResult(false, 0, paths[0]);
        }

        SandboxProbeResult lastDenied = new(false, 0, paths[0]);
        foreach (string path in paths)
        {
            OpenHow how = OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.CloExec);
            LinuxResult<OwnedFd> res = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), in how);
            if (res.IsSuccess)
            {
                // Sandbox breach! Close the FD immediately and report failure.
                res.Value.Dispose();
                return new SandboxProbeResult(false, 0, path);
            }

            if (res.Error == LinuxError.PermissionDenied)
            {
                lastDenied = new SandboxProbeResult(true, res.Error.Code, path);
                continue;
            }

            return new SandboxProbeResult(false, res.Error.Code, path);
        }

        return lastDenied;
    }

    /// <summary>
    /// Performs <see cref="RunNegativeSandboxProbe(IReadOnlyList{string})"/>, then checks that the app can neither connect to a named
    /// UNIX socket that it did not create, nor use UDP, nor call a syscall denied by its seccomp profile.
    /// </summary>
    /// <param name="listeningSocketPath">The path of a UNIX socket of the host that listens and whose permissions allow the app to connect.</param>
    /// <param name="report">Receives the result of each check.</param>
    /// <returns>The result for the forbidden path when every operation was denied, or the failure of the first one that was not.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="listeningSocketPath"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="listeningSocketPath"/> is empty.</exception>
    /// <exception cref="LinuxException">The UNIX client socket could not be created.</exception>
    /// <exception cref="Sockets.SocketException">The UDP client socket could not be created.</exception>
    public static SandboxProbeResult RunNegativeSandboxProbe(string listeningSocketPath, Action<string>? report)
    {
        ArgumentException.ThrowIfNullOrEmpty(listeningSocketPath);
        SandboxProbeResult result = RunNegativeSandboxProbe();
        report?.Invoke($"open {result.ProbedPath}: {FormatError(new LinuxError(result.ObservedErrno))}");
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return result;
        }

        Check(listeningSocketPath, TryConnectUnixSocket(listeningSocketPath), LinuxError.PermissionDenied);
        Check("udp", TryConnectUdp(), LinuxError.PermissionDenied);
        // Without the filter the null path fails with EFAULT, not the profile's EPERM.
        Check("open_tree_attr", LinuxResult.FromRaw(LinuxSyscall.Syscall5(LinuxSyscallId.OpenTreeAttr, -1, 0, 0, 0, 0)).Error,
            LinuxError.OperationNotPermitted);
        return result;

        void Check(string name, LinuxError actual, LinuxError expected)
        {
            report?.Invoke($"{name}: {FormatError(actual)}");
            if (result.Passed && actual != expected)
            {
                result = new SandboxProbeResult(false, actual.Code, name);
            }
        }

        static string FormatError(LinuxError error) => error == LinuxError.None ? "ALLOWED" : error.ToString();
    }

    private static LinuxError TryConnectUnixSocket(string path)
    {
        using OwnedFd fd = UnixSocket.Socket(SocketType.Stream | SocketType.CloExec | SocketType.NonBlocking)
            .ThrowIfError("create UNIX probe socket");
        using FdLease lease = fd.Borrow();
        return UnixSocket.Connect(lease.Fd, Encoding.UTF8.GetBytes(path)).Error;
    }

    private static LinuxError TryConnectUdp()
    {
        using var socket = new Sockets.Socket(Sockets.AddressFamily.InterNetwork, Sockets.SocketType.Dgram, Sockets.ProtocolType.Udp);
        try
        {
            socket.Connect(global::System.Net.IPAddress.Loopback, 9);
            return LinuxError.None;
        }
        catch (Sockets.SocketException ex)
        {
            return new LinuxError(ex.NativeErrorCode);
        }
    }

    /// <summary>Gets the path of the UNIX socket to probe (<c>--probe-socket &lt;path&gt;</c>).</summary>
    /// <param name="args">The arguments of the application.</param>
    /// <returns>The path, or <see langword="null"/> when the host gave none.</returns>
    /// <exception cref="ArgumentException">The path is missing or not an absolute UNIX path.</exception>
    public static string? ResolveProbeSocketPath(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        int index = Array.IndexOf(args, "--probe-socket");
        if (index < 0) return null;
        return index + 1 < args.Length && args[index + 1].StartsWith('/')
            ? args[index + 1]
            : throw new ArgumentException("--probe-socket requires an absolute UNIX socket path.", nameof(args));
    }

    /// <summary>
    /// Allocates an immutable size-sealed Linux <c>memfd</c> (<c>MFD_CLOEXEC | MFD_ALLOW_SEALING | MFD_NOEXEC_SEAL</c>,
    /// <c>F_SEAL_SHRINK | F_SEAL_GROW | F_SEAL_WRITE | F_SEAL_SEAL</c>) populated with <paramref name="rgbaPixels"/>.
    /// </summary>
    public static OwnedFd CreateSealedSurfaceMemFd(ReadOnlySpan<byte> rgbaPixels)
    {
        LinuxResult<OwnedFd> res = SealedBlobHelper.CreateImmutableBlob("melody-demo-surface"u8, rgbaPixels);
        return res.ThrowIfError("create sealed demo surface memfd");
    }

    /// <summary>
    /// Executes the full V1b confined demo app IPC protocol over <paramref name="channel"/>:
    /// sends <c>Hello</c> (with negative sandbox probe result), awaits <c>HelloAck</c>, renders the
    /// RGBA8 test pattern, creates a sealed <c>memfd</c>, sends <c>SubmitSurface</c> + FD via
    /// <c>SCM_RIGHTS</c>, and awaits <c>SubmitSurfaceAck</c>.
    /// With <paramref name="liveSourceFactory"/>, it then submits the frames of this source, each one after the
    /// acknowledgment of the previous one, until the broker stops.
    /// </summary>
    /// <param name="channel">The channel inherited from the broker.</param>
    /// <param name="timeout">The time allowed for the handshake and the first frame, then for each frame.</param>
    /// <param name="cancellationToken">A token to cancel the session.</param>
    /// <param name="sandboxProbe">Replaces the sandbox self-check in tests.</param>
    /// <param name="surfaceFdFactory">Replaces the creation of the sealed <c>memfd</c> in tests.</param>
    /// <param name="width">Surface width in pixels.</param>
    /// <param name="height">Surface height in pixels.</param>
    /// <param name="liveSourceFactory">Creates the source of the frames after the first one. It is called when the first frame is accepted, as it can be slow.</param>
    /// <exception cref="OperationCanceledException">The request was canceled; locally owned descriptors are released.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The timeout is not positive and bounded.</exception>
    public static async Task<DemoAppExecutionResult> RunProtocolSessionAsync(
        SeqPacketChannel channel,
        TimeSpan timeout,
        CancellationToken cancellationToken = default,
        Func<SandboxProbeResult>? sandboxProbe = null,
        Func<byte[], OwnedFd>? surfaceFdFactory = null,
        int width = DemoSurfacePattern.DefaultWidth,
        int height = DemoSurfacePattern.DefaultHeight,
        Func<IDemoFrameSource>? liveSourceFactory = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        cancellationToken.ThrowIfCancellationRequested();
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        long deadline = Environment.TickCount64 + (long)Math.Max(100, timeout.TotalMilliseconds);
        SandboxProbeResult probe = (sandboxProbe ?? (() => RunNegativeSandboxProbe()))();

        // 1. Send Hello with negative sandbox probe result.
        byte[] helloPayload = DemoAppProtocol.EncodeHello(probe.Passed, probe.ObservedErrno, probe.ProbedPath);
        if (!TrySendWithRetry(channel, DemoAppProtocol.MsgHello, correlationId: 1, helloPayload, ReadOnlySpan<BorrowedFd>.Empty, deadline, cancellationToken))
        {
            return new DemoAppExecutionResult(false, 0, probe, SurfaceValidationError.None, 0, "Failed to send Hello packet.");
        }

        // 2. Receive HelloAck assigning our compositor client ID.
        using SeqPacketMessage? helloAckMsg = await ReceiveNextMessageAsync(channel, deadline, cancellationToken).ConfigureAwait(false);
        if (helloAckMsg is null ||
            helloAckMsg.Header.MessageType != DemoAppProtocol.MsgHelloAck ||
            helloAckMsg.Header.CorrelationId != 1 ||
            helloAckMsg.Header.Flags != 0 || helloAckMsg.ReceivedFds.Count != 0 ||
            !DemoAppProtocol.TryDecodeHelloAck(helloAckMsg.Payload, out DemoAppProtocol.HelloAckPayload helloAck))
        {
            return new DemoAppExecutionResult(false, 0, probe, SurfaceValidationError.None, 0, "Invalid or missing HelloAck from broker.");
        }

        if (!probe.Passed || helloAck.StatusCode != 0 || helloAck.AssignedClientId == 0)
        {
            return new DemoAppExecutionResult(
                false,
                helloAck.AssignedClientId,
                probe,
                SurfaceValidationError.None,
                0,
                $"Broker rejected Hello handshake (status={helloAck.StatusCode}, sandboxProbePassed={probe.Passed}).");
        }

        // 3. Submit the test pattern: it needs no driver, so the sandbox is verified and the surface is visible at once.
        ClientSurfaceDescriptor descriptor = DemoSurfacePattern.CreateDescriptor(
            clientId: helloAck.AssignedClientId,
            surfaceId: DemoSurfacePattern.DefaultSurfaceId,
            width: width,
            height: height);
        byte[] submitPayload = DemoAppProtocol.EncodeSubmitSurface(descriptor);
        surfaceFdFactory ??= static p => CreateSealedSurfaceMemFd(p);

        Task<DemoAppExecutionResult> SubmitAsync(ulong correlationId, byte[] pixels, long frameDeadline) => SubmitFrameAsync(
            channel, correlationId, descriptor, submitPayload, pixels, surfaceFdFactory, probe, frameDeadline, cancellationToken);

        DemoAppExecutionResult result = await SubmitAsync(
            2, DemoSurfacePattern.RenderCheckerboardGradient(width, height), deadline).ConfigureAwait(false);
        if (!result.Succeeded || liveSourceFactory is null)
        {
            return result;
        }

        // 4. Submit live frames. The broker paces them: it acknowledges a frame when it wants the next one.
        using IDemoFrameSource source = liveSourceFactory();
        var clock = Stopwatch.StartNew();
        for (ulong correlationId = 3; result.Succeeded; correlationId++)
        {
            byte[] pixels = source.Render(clock.Elapsed);
            result = await SubmitAsync(correlationId, pixels, Environment.TickCount64 + (long)timeout.TotalMilliseconds).ConfigureAwait(false);
        }
        return result;
    }

    private static async Task<DemoAppExecutionResult> SubmitFrameAsync(
        SeqPacketChannel channel,
        ulong correlationId,
        ClientSurfaceDescriptor descriptor,
        byte[] submitPayload,
        byte[] pixels,
        Func<byte[], OwnedFd> surfaceFdFactory,
        SandboxProbeResult probe,
        long deadline,
        CancellationToken cancellationToken)
    {
        uint clientId = descriptor.ClientId;
        using (OwnedFd surfaceFd = surfaceFdFactory(pixels))
        using (FdLease fdLease = surfaceFd.Borrow())
        {
            Span<BorrowedFd> fds = [fdLease.Fd];
            if (!TrySendWithRetry(channel, DemoAppProtocol.MsgSubmitSurface, correlationId, submitPayload, fds, deadline, cancellationToken))
            {
                return new DemoAppExecutionResult(false, clientId, probe, SurfaceValidationError.None, 0, "Failed to send SubmitSurface packet.");
            }
        }

        using SeqPacketMessage? surfAckMsg = await ReceiveNextMessageAsync(channel, deadline, cancellationToken).ConfigureAwait(false);
        if (surfAckMsg is null ||
            surfAckMsg.Header.MessageType != DemoAppProtocol.MsgSubmitSurfaceAck ||
            surfAckMsg.Header.CorrelationId != correlationId ||
            surfAckMsg.Header.Flags != 0 || surfAckMsg.ReceivedFds.Count != 0 ||
            !DemoAppProtocol.TryDecodeSubmitSurfaceAck(surfAckMsg.Payload, out DemoAppProtocol.SubmitSurfaceAckPayload surfAck))
        {
            return new DemoAppExecutionResult(false, clientId, probe, SurfaceValidationError.None, 0, "Invalid or missing SubmitSurfaceAck from broker.");
        }

        if (surfAck.ValidationError != SurfaceValidationError.None || surfAck.SurfaceId != descriptor.SurfaceId ||
            surfAck.AccountedBytes != (ulong)pixels.Length)
        {
            return new DemoAppExecutionResult(
                false,
                clientId,
                probe,
                surfAck.ValidationError,
                surfAck.AccountedBytes,
                $"Broker rejected surface submission: {surfAck.ValidationError}.");
        }

        return new DemoAppExecutionResult(
            Succeeded: true,
            AssignedClientId: clientId,
            SandboxProbe: probe,
            SurfaceValidationError: SurfaceValidationError.None,
            AccountedBytes: surfAck.AccountedBytes,
            Message: "Surface accepted.");
    }

    /// <summary>
    /// Runs a host-safe local verification (<c>--selftest-local</c>) validating surface pattern rendering,
    /// <see cref="ClientSurfaceValidator"/> acceptance, and binary protocol encode/decode without requiring
    /// an inherited Linux socket FD.
    /// </summary>
    public static bool RunLocalSelfTest(out string summary)
    {
        byte[] pixels = DemoSurfacePattern.RenderCheckerboardGradient();
        ClientSurfaceDescriptor descriptor = DemoSurfacePattern.CreateDescriptor(clientId: 1);
        SurfaceValidationResult validation = ClientSurfaceValidator.Validate(descriptor);
        if (!validation.IsValid)
        {
            summary = $"Local self-test failed surface validation: {validation.Error} ({validation.Message})";
            return false;
        }

        byte[] encodedSurface = DemoAppProtocol.EncodeSubmitSurface(descriptor);
        byte[] encodedHello = DemoAppProtocol.EncodeHello(true, LinuxError.PermissionDenied.Code, "/etc/shadow");
        if (encodedSurface.Length != 48 || encodedHello.Length < 14 || pixels.Length != 128 * 64 * 4)
        {
            summary = "Local self-test failed wire framing size check.";
            return false;
        }

        summary = $"MELODY_DEMOAPP_SELFTEST_OK ({descriptor.Width}x{descriptor.Height}, {validation.ComputedByteSize} bytes)";
        return true;
    }

    private static async Task<SeqPacketMessage?> ReceiveNextMessageAsync(
        SeqPacketChannel channel,
        long deadlineTickMs,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (Environment.TickCount64 < deadlineTickMs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SeqPacketStatus status = channel.TryReceive(out SeqPacketMessage? msg, out _, cancellationToken);
            if (status == SeqPacketStatus.Ok)
            {
                return msg;
            }

            if (status == SeqPacketStatus.WouldBlock)
            {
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
        ReadOnlySpan<BorrowedFd> fds,
        long deadlineTickMs,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (Environment.TickCount64 < deadlineTickMs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SeqPacketStatus status = channel.TrySend(messageType, correlationId, payload, fds, 0, out _);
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
}
