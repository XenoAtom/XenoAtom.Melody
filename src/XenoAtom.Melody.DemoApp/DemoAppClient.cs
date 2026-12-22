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
/// Outcome of <see cref="DemoAppClient.RunSandboxProbe"/>, the check of its own sandbox by the confined demo app.
/// </summary>
/// <param name="Passed">Whether every operation gave the expected result.</param>
/// <param name="ObservedErrno">Linux errno observed (e.g. <c>EACCES</c> = 13), or 0 when the operation was allowed.</param>
/// <param name="ProbedPath"><c>/</c>, or the path or the operation that gave another result than expected.</param>
public readonly record struct SandboxProbeResult(bool Passed, int ObservedErrno, string ProbedPath);

/// <summary>
/// What the host prepared for <see cref="DemoAppClient.RunSandboxProbe"/>.
/// </summary>
/// <param name="HiddenPaths">Paths that exist for the host and that the app was not granted.</param>
/// <param name="ListeningSocketPath">A UNIX socket of the host that listens where the app can see it, with permissions that allow the app to connect.</param>
/// <param name="DataDirectory">The directory granted to the app for its data.</param>
/// <param name="ReadOnlyDirectory">A directory granted to the app for reading only.</param>
public sealed record SandboxProbeTargets(
    IReadOnlyList<string> HiddenPaths, string ListeningSocketPath, string DataDirectory, string ReadOnlyDirectory);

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
/// Confined V1b Melody application client that checks its own sandbox, renders each RGBA8 frame
/// (a test pattern, then the frames of an <see cref="IDemoFrameSource"/> in a live session) into an immutably sealed Linux <c>memfd</c>
/// (<c>MFD_CLOEXEC | MFD_ALLOW_SEALING | MFD_NOEXEC_SEAL</c> + <c>F_SEAL_SHRINK | F_SEAL_GROW | F_SEAL_WRITE | F_SEAL_SEAL</c>),
/// transmits a <see cref="ClientSurfaceDescriptor"/> + <c>memfd</c> FD over <see cref="SeqPacketChannel"/>
/// (<c>SCM_RIGHTS</c>), and awaits broker acknowledgment.
/// </summary>
public static class DemoAppClient
{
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
    /// Checks each layer of the sandbox by an operation that no other layer refuses, or with an error that only this layer gives:
    /// <list type="bullet">
    /// <item><description>The mount namespace: a path that exists for the host does not exist here (<c>ENOENT</c>, where Landlock
    /// gives <c>EACCES</c>), and a read-only grant is a read-only mount (<c>EROFS</c>).</description></item>
    /// <item><description>Landlock: <c>/</c> and a listening socket of the host are visible, with permissions that allow the app,
    /// and refused (<c>EACCES</c>), as is UDP.</description></item>
    /// <item><description>seccomp: a denied syscall (<c>EPERM</c>).</description></item>
    /// </list>
    /// It also checks that the app can write its own data.
    /// </summary>
    /// <param name="targets">What the host prepared for the checks.</param>
    /// <param name="report">Receives the result of each check.</param>
    /// <returns>The result for <c>/</c> when every check gave the expected result, or the first check that did not.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="targets"/> is <see langword="null"/>.</exception>
    /// <exception cref="LinuxException">The UNIX client socket could not be created.</exception>
    /// <exception cref="Sockets.SocketException">The UDP client socket could not be created.</exception>
    public static SandboxProbeResult RunSandboxProbe(SandboxProbeTargets targets, Action<string>? report = null)
    {
        ArgumentNullException.ThrowIfNull(targets);
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            return new SandboxProbeResult(false, 0, "/");
        }

        SandboxProbeResult? failure = null;
        foreach (string path in targets.HiddenPaths)
        {
            Check($"open {path}", path, TryOpen(path, OpenFlags.ReadOnly), LinuxError.NoSuchFileOrDirectory);
        }

        CheckCreate(targets.ReadOnlyDirectory, LinuxError.ReadOnlyFileSystem);
        CheckCreate(targets.DataDirectory, LinuxError.None);

        Check($"connect {targets.ListeningSocketPath}", targets.ListeningSocketPath,
            TryConnectUnixSocket(targets.ListeningSocketPath), LinuxError.PermissionDenied);
        Check("udp", "udp", TryConnectUdp(), LinuxError.PermissionDenied);
        // Without the filter the null path fails with EFAULT, not the profile's EPERM.
        Check("open_tree_attr", "open_tree_attr", LinuxResult.FromRaw(LinuxSyscall.Syscall5(LinuxSyscallId.OpenTreeAttr, -1, 0, 0, 0, 0)).Error,
            LinuxError.OperationNotPermitted);
        LinuxError root = TryOpen("/", OpenFlags.ReadOnly);
        Check("open /", "/", root, LinuxError.PermissionDenied);
        return failure ?? new SandboxProbeResult(true, root.Code, "/");

        void CheckCreate(string directory, LinuxError expected)
        {
            string path = Path.Combine(directory, $"sandbox-probe-{Guid.NewGuid():N}");
            LinuxError created = TryOpen(path, OpenFlags.WriteOnly | OpenFlags.Create | OpenFlags.Exclusive);
            // Remove only what we created, even if the read-only check unexpectedly succeeded.
            LinuxError deleted = created == LinuxError.None ? LinuxFs.UnlinkAt(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path)).Error : default;
            Check($"create {path}", path, created, expected);
            if (created == LinuxError.None) Check($"delete {path}", path, deleted, LinuxError.None);
        }

        void Check(string operation, string target, LinuxError actual, LinuxError expected)
        {
            report?.Invoke($"{operation}: {(actual == LinuxError.None ? "ALLOWED" : actual.ToString())}");
            if (actual != expected) failure ??= new SandboxProbeResult(false, actual.Code, target);
        }
    }

    private static LinuxError TryOpen(string path, OpenFlags flags)
    {
        OpenHow how = OpenHow.Create(flags | OpenFlags.CloExec, mode: flags.HasFlag(OpenFlags.Create) ? 0x180u /* 0600 */ : 0u);
        LinuxResult<OwnedFd> opened = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), in how);
        if (opened.IsSuccess) opened.Value.Dispose();
        return opened.Error;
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

    /// <summary>
    /// Gets what the host prepared for the checks of the sandbox: <c>--probe-socket &lt;path&gt;</c> and one
    /// <c>--hidden-path &lt;path&gt;</c> or more. The app starts in its data directory.
    /// </summary>
    /// <param name="args">The arguments of the application.</param>
    /// <exception cref="ArgumentException">An argument is missing or is not an absolute path.</exception>
    public static SandboxProbeTargets ResolveProbeTargets(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? socket = null;
        var hidden = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] is not ("--probe-socket" or "--hidden-path")) continue;
            string option = args[i];
            if (++i == args.Length || !args[i].StartsWith('/')) throw new ArgumentException($"{option} requires an absolute path.", nameof(args));
            if (option == "--hidden-path") hidden.Add(args[i]);
            else socket = args[i];
        }
        if (socket is null || hidden.Count == 0) throw new ArgumentException("--probe-socket and --hidden-path are required.", nameof(args));
        return new SandboxProbeTargets(hidden, socket, DataDirectory: Environment.CurrentDirectory, ReadOnlyDirectory: AppContext.BaseDirectory);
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
    /// sends <c>Hello</c> (with the result of <paramref name="sandboxProbe"/>), awaits <c>HelloAck</c>, renders the
    /// RGBA8 test pattern, creates a sealed <c>memfd</c>, sends <c>SubmitSurface</c> + FD via
    /// <c>SCM_RIGHTS</c>, and awaits <c>SubmitSurfaceAck</c>.
    /// With <paramref name="liveSourceFactory"/>, it then submits the frames of this source, each one after the
    /// acknowledgment of the previous one, until the broker stops.
    /// </summary>
    /// <param name="channel">The channel inherited from the broker.</param>
    /// <param name="sandboxProbe">The check of the sandbox.</param>
    /// <param name="timeout">The time allowed for the handshake and the first frame, then for each frame.</param>
    /// <param name="cancellationToken">A token to cancel the session.</param>
    /// <param name="surfaceFdFactory">Replaces the creation of the sealed <c>memfd</c> in tests.</param>
    /// <param name="width">Surface width in pixels.</param>
    /// <param name="height">Surface height in pixels.</param>
    /// <param name="liveSourceFactory">Creates the source of the frames after the first one. It is called when the first frame is accepted, as it can be slow.</param>
    /// <exception cref="OperationCanceledException">The request was canceled; locally owned descriptors are released.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The timeout is not positive and bounded.</exception>
    public static async Task<DemoAppExecutionResult> RunProtocolSessionAsync(
        SeqPacketChannel channel,
        Func<SandboxProbeResult> sandboxProbe,
        TimeSpan timeout,
        CancellationToken cancellationToken = default,
        Func<byte[], OwnedFd>? surfaceFdFactory = null,
        int width = DemoSurfacePattern.DefaultWidth,
        int height = DemoSurfacePattern.DefaultHeight,
        Func<IDemoFrameSource>? liveSourceFactory = null)
    {
        ArgumentNullException.ThrowIfNull(channel);
        ArgumentNullException.ThrowIfNull(sandboxProbe);
        cancellationToken.ThrowIfCancellationRequested();
        if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(timeout));

        long deadline = Environment.TickCount64 + (long)Math.Max(100, timeout.TotalMilliseconds);
        SandboxProbeResult probe = sandboxProbe();

        // 1. Send Hello with the result of the sandbox probe.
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
