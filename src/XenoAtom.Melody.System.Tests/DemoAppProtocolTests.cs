// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Buffers.Binary;
using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Linux.Net;
using XenoAtom.Melody.DemoApp;
using XenoAtom.Melody.Graphics;
using XenoAtom.Melody.Graphics.Compositor;
using XenoAtom.Melody.Ipc;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class DemoAppProtocolTests
{
    [TestMethod]
    public void Codec_RejectsTruncationUnknownFlagsInvalidUtf8AndUnsupportedBacking()
    {
        byte[] hello = DemoAppProtocol.EncodeHello(true, LinuxError.PermissionDenied.Code, "/");
        byte[] surface = DemoAppProtocol.EncodeSubmitSurface(DemoSurfacePattern.CreateDescriptor(1));
        for (int i = 0; i < hello.Length; i++)
            Assert.IsFalse(DemoAppIpcCodec.TryDecodeHello(hello.AsSpan(0, i), out _));
        for (int i = 0; i < surface.Length; i++)
            Assert.IsFalse(DemoAppIpcCodec.TryDecodeSubmitSurface(surface.AsSpan(0, i), out _));
        Assert.IsFalse(DemoAppIpcCodec.TryDecodeHello([.. hello, 0], out _));
        Assert.IsFalse(DemoAppIpcCodec.TryDecodeSubmitSurface([.. surface, 0], out _));
        BinaryPrimitives.WriteUInt32LittleEndian(hello.AsSpan(4), 2);
        Assert.IsFalse(DemoAppIpcCodec.TryDecodeHello(hello, out _));
        BinaryPrimitives.WriteUInt32LittleEndian(hello.AsSpan(4), 1);
        hello[^1] = 0xFF;
        Assert.IsFalse(DemoAppIpcCodec.TryDecodeHello(hello, out _));
        BinaryPrimitives.WriteUInt32LittleEndian(surface.AsSpan(24), (uint)SurfaceBackingKind.DmaBuf);
        Assert.IsFalse(DemoAppIpcCodec.TryDecodeSubmitSurface(surface, out _));
        Assert.ThrowsExactly<ArgumentException>(() => DemoAppProtocol.EncodeHello(true, 13, new string('é', 129)));
        Assert.ThrowsExactly<ArgumentException>(() => DemoAppProtocol.EncodeHello(true, 13, "/\0"));
        Assert.IsFalse(DemoAppProtocol.TryDecodeHelloAck(DemoAppIpcCodec.EncodeHelloAck(0, 0), out _));
        Assert.IsFalse(DemoAppProtocol.TryDecodeHelloAck(DemoAppIpcCodec.EncodeHelloAck(1, 2), out _));
        Assert.IsFalse(DemoAppProtocol.TryDecodeSubmitSurfaceAck(
            DemoAppIpcCodec.EncodeSubmitSurfaceAck(1, unchecked((SurfaceValidationError)uint.MaxValue), 0), out _));
    }

    [TestMethod]
    public void SandboxProbe_TargetsAreRequired()
    {
        var targets = DemoAppClient.ResolveProbeTargets(
            ["--ipc-fd", "4", "--probe-socket", "/run/host.sock", "--hidden-path", "/sbin", "--hidden-path", "/mnt/os", "--live", "640x360"]);
        Assert.AreEqual("/run/host.sock", targets.ListeningSocketPath);
        CollectionAssert.AreEqual(new[] { "/sbin", "/mnt/os" }, targets.HiddenPaths.ToArray());
        Assert.AreEqual(Environment.CurrentDirectory, targets.DataDirectory);
        Assert.AreEqual(AppContext.BaseDirectory, targets.ReadOnlyDirectory);
        foreach (string[] args in new string[][]
        {
            [], ["--probe-socket", "/a"], ["--hidden-path", "/a"], ["--hidden-path", "/a", "--probe-socket"],
            ["--hidden-path", "/a", "--probe-socket", "--live"], ["--probe-socket", "/a", "--hidden-path", "b"],
        })
        {
            Assert.ThrowsExactly<ArgumentException>(() => DemoAppClient.ResolveProbeTargets(args));
        }
    }

    [TestMethod]
    public void SandboxProbe_FailsWithoutASandbox()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string missing = Path.Combine(root.FullName, "missing");
            var visible = new SandboxProbeTargets([missing, root.FullName], missing, root.FullName, root.FullName);
            if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
            {
                Assert.AreEqual(new SandboxProbeResult(false, 0, "/"), DemoAppClient.RunSandboxProbe(visible));
                return;
            }

            // The first path that the process can open is the failure, whatever the other checks give.
            var report = new List<string>();
            Assert.AreEqual(new SandboxProbeResult(false, 0, root.FullName), DemoAppClient.RunSandboxProbe(visible, report.Add));
            CollectionAssert.Contains(report, $"open {missing}: {LinuxError.NoSuchFileOrDirectory}");
            CollectionAssert.Contains(report, "open /: ALLOWED");
            Assert.IsEmpty(root.EnumerateFileSystemInfos(), "Even a failed probe must not leave a file behind.");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void HiddenPathMustResolveForTheLauncher()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Requires Linux paths.");
        var root = Directory.CreateTempSubdirectory();
        try
        {
            string target = root.CreateSubdirectory("target").FullName;
            string alias = Path.Combine(root.FullName, "alias");
            Directory.CreateSymbolicLink(alias, target);
            DemoAppLauncher.CheckHiddenPaths([alias]);
            Directory.Delete(target);
            var error = Assert.ThrowsExactly<LinuxException>(() => DemoAppLauncher.CheckHiddenPaths([root.FullName, alias]));
            Assert.AreEqual(LinuxError.NoSuchFileOrDirectory, error.Error);
            StringAssert.Contains(error.Message, alias);
        }
        finally { root.Delete(recursive: true); }
    }

    [TestMethod]
    public void ProbeSocketOwnsOnlyThePathItBoundAndRemovesItOnDispose()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
            Assert.Inconclusive("Requires Linux pathname sockets.");

        var root = Directory.CreateTempSubdirectory();
        try
        {
            string path = Path.Combine(root.FullName, "probe.sock");
            using (var listener = DemoAppLauncher.ListenOnProbeSocket(path))
            {
                Assert.ThrowsExactly<global::System.Net.Sockets.SocketException>(() => DemoAppLauncher.ListenOnProbeSocket(path));
                using var client = UnixSocket.Socket(SocketType.Stream | SocketType.CloExec | SocketType.NonBlocking).ThrowIfError();
                using var lease = client.Borrow();
                UnixSocket.Connect(lease.Fd, global::System.Text.Encoding.UTF8.GetBytes(path)).ThrowIfError();
            }

            Assert.IsFalse(File.Exists(path));
            using var next = DemoAppLauncher.ListenOnProbeSocket(path);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void DemoApp_ReadOnlyPathsNeverContainTheRootOrAHiddenPath()
    {
        IReadOnlyList<string> granted = DemoAppLauncher.GetReadOnlyRuntimePaths("/usr/dotnet", "/melody/apps/melody.demo");
        CollectionAssert.AreEquivalent(new[]
        {
            "/usr/dotnet", "/melody/shared", "/usr/lib", "/lib", "/etc", "/usr/share/icu", "/usr/share/vulkan",
            "/proc", "/sys/devices/system/cpu", "/sys/fs/cgroup", "/dev/null", "/dev/zero", "/dev/urandom",
            "/melody/apps/melody.demo",
        }, granted.ToArray());
        foreach (string forbidden in DemoAppLauncher.HiddenPaths.Except(["/proc/sys", "/proc/1"]).Append("/"))
        {
            // A grant opens the granted directory and everything below it.
            Assert.IsFalse(granted.Any(path => path == "/" || path == forbidden || forbidden.StartsWith(path + "/", StringComparison.Ordinal)), forbidden);
        }
    }

    [TestMethod]
    public async Task Cancellation_PropagatesBeforeAnyProbeOrProtocolWork()
    {
        var (brokerTransport, clientTransport) = InMemorySeqPacketPair.Create();
        using var broker = new SeqPacketChannel(brokerTransport);
        using var client = new SeqPacketChannel(clientTransport);
        using var table = new CompositorSurfaceTable();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        bool probed = false;
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            DemoAppClient.RunProtocolSessionAsync(client, () => { probed = true; return default; },
            TimeSpan.FromSeconds(1), cts.Token));
        await Assert.ThrowsExactlyAsync<OperationCanceledException>(() =>
            DemoAppLauncher.HandleClientSessionAsync(broker, table, 1, TimeSpan.FromSeconds(1), cts.Token));
        Assert.IsFalse(probed);
    }

    [TestMethod]
    public async Task UnexpectedAckDescriptor_IsRejectedAndClosed()
    {
        var (brokerTransport, clientTransport) = InMemorySeqPacketPair.Create();
        int closed = 0;
        clientTransport.SetFdTransferFactory(raw => OwnedFd.CreateForTesting(raw, _ => { closed++; return 0; }));
        using var broker = new SeqPacketChannel(brokerTransport);
        using var client = new SeqPacketChannel(clientTransport);
        using var fd = OwnedFd.CreateForTesting(100, _ => 0);
        using (var borrowed = fd.Borrow())
        {
            Assert.AreEqual(SeqPacketStatus.Ok, broker.TrySend(DemoAppIpcCodec.MsgHelloAck, 1,
                DemoAppIpcCodec.EncodeHelloAck(1, 0), [borrowed.Fd], 0, out _));
        }
        DemoAppExecutionResult result = await DemoAppClient.RunProtocolSessionAsync(client, () => new SandboxProbeResult(true, 13, "/"),
            TimeSpan.FromSeconds(1));
        Assert.IsFalse(result.Succeeded);
        Assert.AreEqual(1, closed);
    }

    [TestMethod]
    public async Task SurfaceAckFailure_DoesNotReportSuccess_AndReceivedDescriptorCloses()
    {
        var (brokerTransport, clientTransport) = InMemorySeqPacketPair.Create();
        int closed = 0;
        brokerTransport.SetFdTransferFactory(raw => OwnedFd.CreateForTesting(raw, _ => { closed++; return 0; }));
        brokerTransport.FailMessageType = DemoAppIpcCodec.MsgSubmitSurfaceAck;
        using var broker = new SeqPacketChannel(brokerTransport);
        using var client = new SeqPacketChannel(clientTransport);
        using var table = new CompositorSurfaceTable();
        Assert.AreEqual(SeqPacketStatus.Ok, client.TrySend(DemoAppProtocol.MsgHello, 1,
            DemoAppProtocol.EncodeHello(true, 13, "/"), [], 0, out _));
        using var fd = OwnedFd.CreateForTesting(100, _ => 0);
        using (var borrowed = fd.Borrow())
        {
            Assert.AreEqual(SeqPacketStatus.Ok, client.TrySend(DemoAppProtocol.MsgSubmitSurface, 2,
                DemoAppProtocol.EncodeSubmitSurface(DemoSurfacePattern.CreateDescriptor(1)), [borrowed.Fd], 0, out _));
        }
        DemoAppRunResult result = await DemoAppLauncher.HandleClientSessionCoreAsync(broker, table, 1,
            TimeSpan.FromSeconds(1), CancellationToken.None, null, (_, _) => SurfaceValidationResult.Ok(32768), null);
        Assert.IsFalse(result.Succeeded);
        StringAssert.Contains(result.Summary, "ACK");
        Assert.AreEqual(1, closed);
    }

    [TestMethod]
    public async Task LinuxRealMemFd_RetainsOwnershipAfterMessageDisposal_AndCleansClient()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
            Assert.Inconclusive("Requires Linux memfd and SCM_RIGHTS; managed protocol coverage runs on all hosts.");
        var pair = SeqPacketChannel.CreatePair().ThrowIfError("create test socketpair");
        using var broker = pair.First;
        using var client = pair.Second;
        using var table = new CompositorSurfaceTable();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<DemoAppRunResult> server = DemoAppLauncher.HandleClientSessionAsync(broker, table, 1, TimeSpan.FromSeconds(4), timeout.Token);
        DemoAppExecutionResult result = await DemoAppClient.RunProtocolSessionAsync(client, () => new SandboxProbeResult(true, 13, "/"),
            TimeSpan.FromSeconds(4), timeout.Token);
        Assert.IsTrue(result.Succeeded, result.Message);
        Assert.IsTrue((await server).Succeeded);
        Assert.IsTrue(table.TryGetSurface(1, 1, out ClientSurfaceEntry? entry));
        Assert.IsNotNull(entry);
        using (var lease = entry.BorrowBackingFd(0))
        {
            Assert.IsTrue(SealedBlobHelper.VerifyImmutableBlob(lease.Fd, 32768).IsSuccess);
            byte[] pixel = new byte[4];
            Assert.AreEqual(4, LinuxIO.PRead(lease.Fd, pixel, 0).ThrowIfError("read transferred backing"));
            CollectionAssert.AreEqual(new byte[] { 56, 220, 255, 255 }, pixel);
        }
        Assert.AreEqual(1, table.CleanupClient(1));
        Assert.IsTrue(entry.IsDisposed);
        Assert.AreEqual(0, table.GetUsage().SurfaceCount);
    }

    [TestMethod]
    public void SurfacePatternAndDescriptor_ProduceDistinctPatternAndPassValidation()
    {
        byte[] pixels = DemoSurfacePattern.RenderCheckerboardGradient();
        Assert.AreEqual(DemoSurfacePattern.DefaultWidth * DemoSurfacePattern.DefaultHeight * 4, pixels.Length);

        // Border pixel at (0,0) is Melody cyan (56, 220, 255, 255).
        Assert.AreEqual((byte)56, pixels[0]);
        Assert.AreEqual((byte)220, pixels[1]);
        Assert.AreEqual((byte)255, pixels[2]);
        Assert.AreEqual((byte)255, pixels[3]);

        // Verify pattern has non-uniform interior pixels (checkerboard + gradient).
        int p1 = ((10 * DemoSurfacePattern.DefaultWidth) + 10) * 4;
        int p2 = ((10 * DemoSurfacePattern.DefaultWidth) + 18) * 4;
        Assert.IsFalse(pixels.AsSpan(p1, 4).SequenceEqual(pixels.AsSpan(p2, 4)));

        ClientSurfaceDescriptor descriptor = DemoSurfacePattern.CreateDescriptor(clientId: 7);
        SurfaceValidationResult validation = ClientSurfaceValidator.Validate(descriptor);
        Assert.IsTrue(validation.IsValid, validation.Message);
        Assert.AreEqual((ulong)pixels.Length, validation.ComputedByteSize);
        Assert.AreEqual(DrmPixelFormat.Abgr8888, descriptor.Format);
        Assert.AreEqual(DrmFormatModifiers.Linear, descriptor.Modifier);
        Assert.AreEqual(SurfaceBackingKind.SealedMemFd, descriptor.BackingKind);
        Assert.AreEqual((byte)255, DemoSurfacePattern.GradientChannel(9_000_000, 9_000_001),
            "Gradient arithmetic must not overflow for large dimensions.");
    }

    [TestMethod]
    public void LocalSelfTestAndIpcFdResolution_WorkDeterministically()
    {
        Assert.IsTrue(DemoAppClient.RunLocalSelfTest(out string summary));
        StringAssert.Contains(summary, "MELODY_DEMOAPP_SELFTEST_OK");

        Assert.AreEqual(9, DemoAppClient.ResolveInheritedIpcFd(["--ipc-fd", "9"]));
        Assert.AreEqual(DemoAppProtocol.DefaultIpcFd, DemoAppClient.ResolveInheritedIpcFd([]));
        // Reject stdin/stdout/stderr slots (0..2).
        Assert.ThrowsExactly<ArgumentException>(() => DemoAppClient.ResolveInheritedIpcFd(["--ipc-fd", "2"]));
        Assert.ThrowsExactly<ArgumentException>(() => DemoAppClient.ResolveInheritedIpcFd(["--ipc-fd", "3"]));
        Assert.ThrowsExactly<ArgumentException>(() => DemoAppClient.ResolveInheritedIpcFd(["--ipc-fd"]));
        Assert.ThrowsExactly<ArgumentException>(() => DemoAppClient.ResolveInheritedIpcFd(["--ipc-fd", "invalid"]));
    }

    [TestMethod]
    public async Task EndToEndIpcRoundTrip_DemoClientToBrokerLauncher_ValidatesSandboxAndSurface()
    {
        var (brokerTransport, clientTransport) = InMemorySeqPacketPair.Create();
        using var brokerChannel = new SeqPacketChannel(brokerTransport);
        using var clientChannel = new SeqPacketChannel(clientTransport);
        using var surfaceTable = new CompositorSurfaceTable();

        int clientFdClosed = 0;
        int brokerFdClosed = 0;
        byte[]? capturedPixels = null;

        // Wire broker transport factory BEFORE starting brokerTask so broker receives an independent tracked OwnedFd.
        brokerTransport.SetFdTransferFactory(rawFd =>
            OwnedFd.CreateForTesting(rawFd + 1000, _ => { Interlocked.Increment(ref brokerFdClosed); return 0; }));

        Task<DemoAppRunResult> brokerTask = DemoAppLauncher.HandleClientSessionCoreAsync(
            brokerChannel,
            surfaceTable,
            clientId: 42,
            timeout: TimeSpan.FromSeconds(5),
            cancellationToken: CancellationToken.None,
            checkPeerAlive: null,
            registerSurfaceOverride: (descriptor, receivedFd) =>
            {
                // Validate descriptor strictly with ClientSurfaceValidator using immutable memfd seals.
                ulong expectedSize = (ulong)(DemoSurfacePattern.DefaultWidth * DemoSurfacePattern.DefaultHeight * 4);
                var enriched = descriptor with
                {
                    BackingFileSizes = [expectedSize],
                    MemFdSeals = FileSeals.Shrink | FileSeals.Grow | FileSeals.Write | FileSeals.Seal | FileSeals.Exec,
                };
                Assert.IsFalse(receivedFd.IsClosed);
                return ClientSurfaceValidator.Validate(enriched, surfaceTable.Policy);
            },
            logger: null);

        Task<DemoAppExecutionResult> clientTask = DemoAppClient.RunProtocolSessionAsync(
            clientChannel, () => new SandboxProbeResult(true, LinuxError.PermissionDenied.Code, "/"),
            TimeSpan.FromSeconds(5),
            surfaceFdFactory: pixels =>
            {
                capturedPixels = pixels;
                return OwnedFd.CreateForTesting(100, _ => { Interlocked.Increment(ref clientFdClosed); return 0; });
            });

        DemoAppRunResult brokerResult = await brokerTask;
        DemoAppExecutionResult clientResult = await clientTask;

        Assert.IsTrue(brokerResult.Succeeded, brokerResult.Summary);
        Assert.IsTrue(brokerResult.SandboxProbePassed);
        Assert.AreEqual(LinuxError.PermissionDenied.Code, brokerResult.SandboxProbeErrno);
        Assert.AreEqual("/", brokerResult.ProbedPath);
        Assert.IsTrue(brokerResult.SurfaceValidated);
        Assert.AreEqual(DemoSurfacePattern.DefaultWidth, brokerResult.SurfaceWidth);
        Assert.AreEqual(DemoSurfacePattern.DefaultHeight, brokerResult.SurfaceHeight);
        Assert.AreEqual((ulong)(DemoSurfacePattern.DefaultWidth * DemoSurfacePattern.DefaultHeight * 4), brokerResult.AccountedBytes);

        Assert.IsTrue(clientResult.Succeeded, clientResult.Message);
        Assert.AreEqual(42u, clientResult.AssignedClientId);
        Assert.AreEqual(SurfaceValidationError.None, clientResult.SurfaceValidationError);
        Assert.IsNotNull(capturedPixels);
        Assert.AreEqual(DemoSurfacePattern.DefaultWidth * DemoSurfacePattern.DefaultHeight * 4, capturedPixels.Length);

        // Both client's local memfd handle and broker's received FD must be closed cleanly with zero leaks!
        Assert.AreEqual(1, clientFdClosed);
        Assert.AreEqual(1, brokerFdClosed);
    }

    [TestMethod]
    public void LiveSize_IsParsedStrictly()
    {
        Assert.IsNull(DemoAppClient.ResolveLiveSize(["--ipc-fd", "4"]));
        Assert.AreEqual((640, 360), DemoAppClient.ResolveLiveSize(["--ipc-fd", "4", "--live", "640x360"]));
        foreach (string[] args in new string[][] { ["--live"], ["--live", "640"], ["--live", "0x360"], ["--live", "640x-1"], ["--live", "9000x10"], ["--live", "1x2x3"] })
            Assert.ThrowsExactly<ArgumentException>(() => DemoAppClient.ResolveLiveSize(args));
    }

    [TestMethod]
    public async Task LiveSession_SubmitsFramesAtThePaceOfTheBroker_UntilItStops()
    {
        const int width = 32, height = 16, frameCount = 5;
        var (brokerTransport, clientTransport) = InMemorySeqPacketPair.Create();
        using var broker = new SeqPacketChannel(brokerTransport);
        using var client = new SeqPacketChannel(clientTransport);
        using var table = new CompositorSurfaceTable();
        using var stop = new CancellationTokenSource();
        var source = new CountingFrameSource(width * height * 4);
        var submitted = new List<byte>();
        int open = 0, received = 0;
        brokerTransport.SetFdTransferFactory(raw => { Interlocked.Increment(ref open); return OwnedFd.CreateForTesting(raw, _ => { Interlocked.Decrement(ref open); return 0; }); });
        Func<ClientSurfaceDescriptor, OwnedFd, SurfaceValidationResult> register = (descriptor, _) =>
        {
            Assert.AreEqual((width, height), (descriptor.Width, descriptor.Height));
            return SurfaceValidationResult.Ok(width * height * 4);
        };

        Task<DemoAppExecutionResult> clientTask = DemoAppClient.RunProtocolSessionAsync(client, () => new SandboxProbeResult(true, LinuxError.PermissionDenied.Code, "/"),
            TimeSpan.FromSeconds(5), stop.Token,
            surfaceFdFactory: pixels => { submitted.Add(pixels[0]); return OwnedFd.CreateForTesting(100, _ => 0); },
            width, height, liveSourceFactory: () => source);
        DemoAppRunResult verified = await DemoAppLauncher.HandleClientSessionCoreAsync(broker, table, 1, TimeSpan.FromSeconds(5), stop.Token, null, register, null);
        Assert.IsTrue(verified.Succeeded, verified.Summary);

        long start = Environment.TickCount64;
        await Assert.ThrowsAsync<OperationCanceledException>(() => DemoAppLauncher.RunLiveSessionAsync(broker, table, 1, verified,
            TimeSpan.FromMilliseconds(50), TimeSpan.FromSeconds(5), stop.Token, null, register, frame =>
            {
                received = frame;
                if (frame == frameCount) stop.Cancel();
            }, null));
        Assert.IsGreaterThanOrEqualTo(150L, Environment.TickCount64 - start, "The broker must limit the frame rate.");
        await Assert.ThrowsAsync<OperationCanceledException>(() => clientTask);

        Assert.AreEqual(frameCount, received);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5 }, submitted.Skip(1).Take(frameCount).ToArray());
        Assert.IsTrue(source.IsDisposed);
        Assert.AreEqual(0, open, "Each received descriptor must be closed.");
    }

    [TestMethod]
    public async Task LiveSession_EndsWithTheReason_WhenTheClientStopsOrMisbehaves()
    {
        var verified = new DemoAppRunResult(true, true, 13, "/", true, 32, 16, 2048, 0, "PASS");
        var (brokerTransport, clientTransport) = InMemorySeqPacketPair.Create();
        using var broker = new SeqPacketChannel(brokerTransport);
        using var client = new SeqPacketChannel(clientTransport);
        using var table = new CompositorSurfaceTable();
        Task<DemoAppRunResult> RunAsync(Func<bool>? alive) => DemoAppLauncher.RunLiveSessionAsync(
            broker, table, 1, verified, TimeSpan.Zero, TimeSpan.FromSeconds(5), CancellationToken.None, alive, (_, _) => SurfaceValidationResult.Ok(2048), null, null);

        DemoAppRunResult exited = await RunAsync(() => false);
        Assert.IsFalse(exited.Succeeded);
        StringAssert.Contains(exited.Summary, "STOPPED AFTER 1 FRAMES");

        // The correlation ID of the first frame again
        using var fd = OwnedFd.CreateForTesting(100, _ => 0);
        using (var borrowed = fd.Borrow())
        {
            Assert.AreEqual(SeqPacketStatus.Ok, client.TrySend(DemoAppProtocol.MsgSubmitSurface, 2,
                DemoAppProtocol.EncodeSubmitSurface(DemoSurfacePattern.CreateDescriptor(1)), [borrowed.Fd], 0, out _));
        }
        DemoAppRunResult replayed = await RunAsync(null);
        Assert.IsFalse(replayed.Succeeded);
        StringAssert.Contains(replayed.Summary, "MALFORMED");
    }

    [TestMethod]
    public async Task EndToEndIpcRoundTrip_RejectsSandboxProbeFailureAndUnsealedSurface()
    {
        // Reject both an explicit failure and a claimed success with the wrong errno for Landlock.
        foreach (var probe in new[]
        {
            new SandboxProbeResult(false, 0, "/etc/shadow"),
            new SandboxProbeResult(true, LinuxError.OperationNotPermitted.Code, "/"),
        })
        {
            var (brokerTransport, clientTransport) = InMemorySeqPacketPair.Create();
            using var brokerChannel = new SeqPacketChannel(brokerTransport);
            using var clientChannel = new SeqPacketChannel(clientTransport);
            using var surfaceTable = new CompositorSurfaceTable();

            Task<DemoAppRunResult> brokerTask = DemoAppLauncher.HandleClientSessionCoreAsync(
                brokerChannel, surfaceTable, clientId: 1, TimeSpan.FromSeconds(5), CancellationToken.None, null, null, null);

            Task<DemoAppExecutionResult> clientTask = DemoAppClient.RunProtocolSessionAsync(
                clientChannel,
                () => probe,
                TimeSpan.FromSeconds(5),
                surfaceFdFactory: _ => OwnedFd.CreateForTesting(101, _ => 0));

            DemoAppRunResult brokerResult = await brokerTask;
            DemoAppExecutionResult clientResult = await clientTask;

            Assert.IsFalse(brokerResult.Succeeded);
            Assert.IsFalse(brokerResult.SandboxProbePassed);
            Assert.IsFalse(clientResult.Succeeded);
        }

        // Case 2: Unsealed memfd (missing F_SEAL_SHRINK | F_SEAL_GROW) -> broker rejects surface & closes FD!
        {
            var (brokerTransport, clientTransport) = InMemorySeqPacketPair.Create();
            int brokerFdClosed = 0;
            brokerTransport.SetFdTransferFactory(rawFd =>
                OwnedFd.CreateForTesting(rawFd + 2000, _ => { Interlocked.Increment(ref brokerFdClosed); return 0; }));

            using var brokerChannel = new SeqPacketChannel(brokerTransport);
            using var clientChannel = new SeqPacketChannel(clientTransport);
            using var surfaceTable = new CompositorSurfaceTable();

            Task<DemoAppRunResult> brokerTask = DemoAppLauncher.HandleClientSessionCoreAsync(
                brokerChannel,
                surfaceTable,
                clientId: 2,
                TimeSpan.FromSeconds(5),
                CancellationToken.None,
                null,
                registerSurfaceOverride: (descriptor, _) =>
                {
                    var unsealed = descriptor with
                    {
                        BackingFileSizes = [(ulong)(descriptor.Width * descriptor.Height * 4)],
                        MemFdSeals = FileSeals.None,
                    };
                    return ClientSurfaceValidator.Validate(unsealed, surfaceTable.Policy);
                },
                null);

            Task<DemoAppExecutionResult> clientTask = DemoAppClient.RunProtocolSessionAsync(
                clientChannel,
                () => new SandboxProbeResult(true, LinuxError.PermissionDenied.Code, "/"),
                TimeSpan.FromSeconds(5),
                surfaceFdFactory: _ => OwnedFd.CreateForTesting(102, _ => 0));

            DemoAppRunResult brokerResult = await brokerTask;
            DemoAppExecutionResult clientResult = await clientTask;

            Assert.IsFalse(brokerResult.Succeeded);
            Assert.IsFalse(brokerResult.SurfaceValidated);
            Assert.IsFalse(clientResult.Succeeded);
            Assert.AreEqual(SurfaceValidationError.MissingRequiredMemFdSeals, clientResult.SurfaceValidationError);
            Assert.AreEqual(1, brokerFdClosed);
        }
    }

    private sealed class CountingFrameSource(int size) : IDemoFrameSource
    {
        private readonly byte[] _pixels = new byte[size];

        public bool IsDisposed { get; private set; }

        public string Description => "test";

        public byte[] Render(TimeSpan time)
        {
            _pixels[0]++;
            return _pixels;
        }

        public void Dispose() => IsDisposed = true;
    }

    private sealed class InMemorySeqPacketPair
    {
        private readonly ConcurrentQueue<(byte[] Packet, int[] RawFds)> _aToB = new();
        private readonly ConcurrentQueue<(byte[] Packet, int[] RawFds)> _bToA = new();

        public static (Endpoint A, Endpoint B) Create()
        {
            var pair = new InMemorySeqPacketPair();
            return (
                new Endpoint(pair._aToB, pair._bToA, new UCred(1001, 65534, 65534)),
                new Endpoint(pair._bToA, pair._aToB, new UCred(1000, 0, 0)));
        }

        public sealed class Endpoint(
            ConcurrentQueue<(byte[] Packet, int[] RawFds)> outgoing,
            ConcurrentQueue<(byte[] Packet, int[] RawFds)> incoming,
            UCred peerCred) : ISeqPacketTransport
        {
            private Func<int, OwnedFd> _fdFactory = static raw => OwnedFd.CreateForTesting(raw + 500, _ => 0);
            public ushort? FailMessageType { get; set; }

            public void SetFdTransferFactory(Func<int, OwnedFd> factory) => _fdFactory = factory;

            public LinuxResult<int> Send(ReadOnlySpan<byte> packet, ReadOnlySpan<BorrowedFd> fds, MsgFlags flags)
            {
                if (FailMessageType == BinaryPrimitives.ReadUInt16LittleEndian(packet.Slice(6, 2)))
                    return LinuxError.IOError;
                int[] rawFds = new int[fds.Length];
                for (int i = 0; i < fds.Length; i++)
                {
                    rawFds[i] = fds[i].RawFd;
                }

                outgoing.Enqueue((packet.ToArray(), rawFds));
                return LinuxResult<int>.Success(packet.Length);
            }

            public LinuxResult<SeqPacketRawReceive> Receive(Span<byte> packetBuffer, int maxFds, MsgFlags flags)
            {
                if (!incoming.TryDequeue(out var item))
                {
                    return LinuxError.TryAgain;
                }

                if (item.Packet.Length > packetBuffer.Length || item.RawFds.Length > maxFds)
                {
                    return LinuxError.MessageTooLong;
                }

                item.Packet.CopyTo(packetBuffer);
                var receivedFds = new OwnedFd[item.RawFds.Length];
                for (int i = 0; i < item.RawFds.Length; i++)
                {
                    receivedFds[i] = _fdFactory(item.RawFds[i]);
                }

                return LinuxResult<SeqPacketRawReceive>.Success(
                    new SeqPacketRawReceive(item.Packet.Length, receivedFds, MsgFlags.None));
            }

            public LinuxResult<UCred> GetPeerCredentials() => LinuxResult<UCred>.Success(peerCred);

            public void Dispose()
            {
            }
        }
    }
}
