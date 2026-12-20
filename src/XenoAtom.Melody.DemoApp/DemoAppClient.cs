// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Linux.IO;
using XenoAtom.Melody.Graphics.Compositor;
using XenoAtom.Melody.Ipc;

namespace XenoAtom.Melody.DemoApp;

/// <summary>
/// Outcome of the confined demo app's negative sandbox self-check verifying that unauthorized paths
/// outside its granted capability directory are denied by the Linux kernel (<c>EACCES</c>/<c>EPERM</c>).
/// </summary>
/// <param name="Passed">Whether access to the forbidden path was denied by the kernel.</param>
/// <param name="ObservedErrno">Linux errno observed (e.g. <c>EACCES</c> = 13).</param>
/// <param name="ProbedPath">The forbidden path probed.</param>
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
/// Confined V1b Melody application client that performs a negative sandbox probe, renders a distinct
/// 128x64 RGBA8 test pattern into an immutably sealed Linux <c>memfd</c>
/// (<c>MFD_CLOEXEC | MFD_ALLOW_SEALING | MFD_NOEXEC_SEAL</c> + <c>F_SEAL_SHRINK | F_SEAL_GROW | F_SEAL_WRITE | F_SEAL_SEAL</c>),
/// transmits a <see cref="ClientSurfaceDescriptor"/> + <c>memfd</c> FD over <see cref="SeqPacketChannel"/>
/// (<c>SCM_RIGHTS</c>), and awaits broker acknowledgment.
/// </summary>
public static class DemoAppClient
{
    /// <summary>Forbidden paths probed during the negative sandbox self-check.</summary>
    public static readonly IReadOnlyList<string> DefaultForbiddenPaths = Array.AsReadOnly(new[] { "/" });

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
    /// Performs the negative sandbox self-check by attempting to open forbidden paths outside the component's
    /// granted directory using Linux <c>openat2(2)</c>. Succeeds ONLY if EVERY probed path is denied by the kernel
    /// with <see cref="LinuxError.PermissionDenied"/> or <see cref="LinuxError.OperationNotPermitted"/>.
    /// The default probes the known-existing root directory, not a missing file or a DAC-protected secret.
    /// </summary>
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

            if (IsSandboxDenial(res.Error))
            {
                lastDenied = new SandboxProbeResult(true, res.Error.Code, path);
                continue;
            }

            return new SandboxProbeResult(false, res.Error.Code, path);
        }

        return lastDenied;
    }

    internal static bool IsSandboxDenial(LinuxError error) =>
        error == LinuxError.PermissionDenied || error == LinuxError.OperationNotPermitted;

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
    /// 128x64 RGBA8 test pattern, creates a sealed <c>memfd</c>, sends <c>SubmitSurface</c> + FD via
    /// <c>SCM_RIGHTS</c>, and awaits <c>SubmitSurfaceAck</c>.
    /// </summary>
    /// <exception cref="OperationCanceledException">The request was canceled; locally owned descriptors are released.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The timeout is not positive and bounded.</exception>
    public static async Task<DemoAppExecutionResult> RunProtocolSessionAsync(
        SeqPacketChannel channel,
        TimeSpan timeout,
        CancellationToken cancellationToken = default,
        Func<SandboxProbeResult>? sandboxProbe = null,
        Func<byte[], OwnedFd>? surfaceFdFactory = null,
        int width = DemoSurfacePattern.DefaultWidth,
        int height = DemoSurfacePattern.DefaultHeight)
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

        // 3. Render test pattern and allocate sealed memfd surface.
        byte[] pixels = DemoSurfacePattern.RenderCheckerboardGradient(width, height);
        ClientSurfaceDescriptor descriptor = DemoSurfacePattern.CreateDescriptor(
            clientId: helloAck.AssignedClientId,
            surfaceId: DemoSurfacePattern.DefaultSurfaceId,
            width: width,
            height: height);
        byte[] submitPayload = DemoAppProtocol.EncodeSubmitSurface(descriptor);

        using OwnedFd surfaceFd = (surfaceFdFactory ?? (static p => CreateSealedSurfaceMemFd(p)))(pixels);
        using (FdLease fdLease = surfaceFd.Borrow())
        {
            Span<BorrowedFd> fds = [fdLease.Fd];
            if (!TrySendWithRetry(channel, DemoAppProtocol.MsgSubmitSurface, correlationId: 2, submitPayload, fds, deadline, cancellationToken))
            {
                return new DemoAppExecutionResult(false, helloAck.AssignedClientId, probe, SurfaceValidationError.None, 0, "Failed to send SubmitSurface packet.");
            }
        }

        // 4. Receive SubmitSurfaceAck from broker.
        using SeqPacketMessage? surfAckMsg = await ReceiveNextMessageAsync(channel, deadline, cancellationToken).ConfigureAwait(false);
        if (surfAckMsg is null ||
            surfAckMsg.Header.MessageType != DemoAppProtocol.MsgSubmitSurfaceAck ||
            surfAckMsg.Header.CorrelationId != 2 ||
            surfAckMsg.Header.Flags != 0 || surfAckMsg.ReceivedFds.Count != 0 ||
            !DemoAppProtocol.TryDecodeSubmitSurfaceAck(surfAckMsg.Payload, out DemoAppProtocol.SubmitSurfaceAckPayload surfAck))
        {
            return new DemoAppExecutionResult(false, helloAck.AssignedClientId, probe, SurfaceValidationError.None, 0, "Invalid or missing SubmitSurfaceAck from broker.");
        }

        if (surfAck.ValidationError != SurfaceValidationError.None || surfAck.SurfaceId != descriptor.SurfaceId ||
            surfAck.AccountedBytes != (ulong)pixels.Length)
        {
            return new DemoAppExecutionResult(
                false,
                helloAck.AssignedClientId,
                probe,
                surfAck.ValidationError,
                surfAck.AccountedBytes,
                $"Broker rejected surface submission: {surfAck.ValidationError}.");
        }

        return new DemoAppExecutionResult(
            Succeeded: true,
            AssignedClientId: helloAck.AssignedClientId,
            SandboxProbe: probe,
            SurfaceValidationError: SurfaceValidationError.None,
            AccountedBytes: surfAck.AccountedBytes,
            Message: $"Surface {width}x{height} accepted ({surfAck.AccountedBytes} bytes); sandbox denied '{probe.ProbedPath}' (errno={probe.ObservedErrno}).");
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
