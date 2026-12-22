// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;

namespace XenoAtom.Qmp.McpServer.Tests;

[TestClass]
public sealed class PathAndLifecycleTests
{
    [TestMethod]
    public void SafePaths_RejectLinkedWorkspaceRootsAndAncestors()
    {
        string root = Directory.CreateTempSubdirectory("qmp-path-test-").FullName;
        try
        {
            string real = Directory.CreateDirectory(Path.Combine(root, "real")).FullName;
            Directory.CreateDirectory(Path.Combine(real, "sub"));
            File.WriteAllText(Path.Combine(real, "file.txt"), "test");
            File.WriteAllText(Path.Combine(real, "sub", "file.txt"), "test");
            string link = Path.Combine(root, "link");
            Directory.CreateSymbolicLink(link, real);
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => SafePathValidator.ResolveAndValidateRelativeFile(link, "file.txt", out _));
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => SafePathValidator.ResolveAndValidateRelativeFile(Path.Combine(link, "sub"), "file.txt", out _));
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => SafePathValidator.ResolveAndValidateRelativeFile(root, "link/file.txt", out _));
            File.CreateSymbolicLink(Path.Combine(real, "linked.txt"), Path.Combine(real, "file.txt"));
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => SafePathValidator.ResolveAndValidateRelativeFile(real, "linked.txt", out _));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task SafePaths_RejectWindowsJunction()
    {
        if (!OperatingSystem.IsWindows()) return;
        string root = Directory.CreateTempSubdirectory("qmp-junction-test-").FullName;
        try
        {
            string real = Directory.CreateDirectory(Path.Combine(root, "real")).FullName;
            await File.WriteAllTextAsync(Path.Combine(real, "file.txt"), "test");
            string junction = Path.Combine(root, "junction");
            var start = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            start.Arguments = $"/d /c mklink /J \"{junction}\" \"{real}\"";
            using var process = Process.Start(start)!;
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(0, process.ExitCode, await process.StandardError.ReadToEndAsync());
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => SafePathValidator.ResolveAndValidateRelativeFile(root, "junction/file.txt", out _));
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => SafePathValidator.ResolveAndValidateRelativeFile(junction, "file.txt", out _));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task Screenshot_InvalidNativePngFallsBackAndDeletesBothFiles()
    {
        byte[] ppm = "P6 1 1 255\nabc"u8.ToArray();
        byte[] png = PpmToPngConverter.Convert(ppm);
        var files = new List<string>();
        await using var server = new MockTcpQmpServer((_, args) =>
        {
            string path = args!.Value.GetProperty("filename").GetString()!;
            files.Add(path);
            File.WriteAllBytes(path, path.EndsWith(".png", StringComparison.Ordinal) ? png[..33] : ppm);
            return (true, "{}", null);
        });
        await using var session = new QemuSessionManager(new McpServerConfig { QmpEndpoint = server.EndPoint.ToString() });
        ScreenshotCaptureResult capture = await session.CaptureScreenshotAsync();
        Assert.IsTrue(capture.Metadata.ConvertedFromPpm);
        Assert.AreEqual(2, files.Count);
        Assert.IsTrue(files.All(path => !File.Exists(path)));
    }

    [TestMethod]
    public async Task DuplicateStart_DoesNotTearDownActiveSession()
    {
        await using var server = new MockTcpQmpServer((_, _) => (true, """{"running":true,"status":"running"}""", null));
        await using var session = new QemuSessionManager(new McpServerConfig { QmpEndpoint = server.EndPoint.ToString() });
        await session.StartAsync();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => session.StartAsync());
        Assert.IsTrue((await session.GetStatusAsync()).QmpConnected);
    }

    [TestMethod]
    public async Task DisposeDuringScreenshot_CancelsActiveAndQueuedOperationsWithoutRecreatingDirectory()
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        await using var server = new MockTcpQmpServer((_, _) =>
        {
            received.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(5));
            return (true, "{}", null);
        });
        var session = new QemuSessionManager(new McpServerConfig { QmpEndpoint = server.EndPoint.ToString() });
        try
        {
            Task capture = session.CaptureScreenshotAsync();
            await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Several waiters: the capture can hand its lock to one of them before that one sees its own cancellation.
            Task[] queued = [.. Enumerable.Range(0, 64).Select(_ => session.GetStatusAsync())];
            await session.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAsync<OperationCanceledException>(() => capture);
            foreach (Task operation in queued)
                await Assert.ThrowsAsync<OperationCanceledException>(() => operation);
            Assert.IsFalse(Directory.Exists(session.ScreenshotDirectory));
        }
        finally
        {
            release.Set();
            await session.DisposeAsync();
        }
    }

    [TestMethod]
    public async Task PointerFailure_ReleasesPressedButton()
    {
        int batches = 0;
        bool released = false;
        await using var server = new MockTcpQmpServer((_, args) =>
        {
            if (++batches == 3) return (false, "GenericError", "motion failed");
            var first = args!.Value.GetProperty("events")[0];
            if (first.GetProperty("type").GetString() == "btn" && !first.GetProperty("data").GetProperty("down").GetBoolean())
                released = true;
            return (true, "{}", null);
        });
        await using var session = new QemuSessionManager(new McpServerConfig { QmpEndpoint = server.EndPoint.ToString() });
        await Assert.ThrowsExactlyAsync<QmpCommandException>(() => session.SendPointerAsync("drag", 0, 0, toX: 10, toY: 10));
        Assert.IsTrue(released);
    }

    [TestMethod]
    public async Task TypeText_BatchesEndWithAllKeysReleased()
    {
        await using var server = new MockTcpQmpServer((_, args) =>
        {
            int pressed = 0;
            foreach (var item in args!.Value.GetProperty("events").EnumerateArray())
                pressed += item.GetProperty("data").GetProperty("down").GetBoolean() ? 1 : -1;
            Assert.AreEqual(0, pressed, "A batch must not leave a modifier/key held into the next command.");
            return (true, "{}", null);
        });
        await using var session = new QemuSessionManager(new McpServerConfig { QmpEndpoint = server.EndPoint.ToString() });
        await session.TypeTextAsync(new string('a', 31) + "A");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task LiveQemuHeadless_WithAndWithoutAcceleration_ConnectsSerialAndStops(bool accelerate)
    {
        if (QemuBinaryLocator.TryFind(QemuProfileKind.X64Headless) is null)
            Assert.Inconclusive("qemu-system-x86_64 is not installed.");
        await using var session = new QemuSessionManager(new McpServerConfig());
        var status = await session.StartAsync(new QemuLaunchRequest
        {
            Profile = QemuProfileKind.X64Headless,
            MemoryMb = 64,
            CpuCount = 1,
            UseAccelerator = accelerate,
        });
        Assert.IsTrue(status.QmpConnected);
        Assert.IsTrue(status.SerialConnected);
        await session.StopAsync();
        Assert.IsFalse((await session.GetStatusAsync()).ManagedProcessRunning);
    }

    [TestMethod]
    public async Task LiveQemuFailedLaunch_CleansTransportsAndCanRestart()
    {
        if (QemuBinaryLocator.TryFind(QemuProfileKind.X64Headless) is null)
            Assert.Inconclusive("qemu-system-x86_64 is not installed.");
        string root = Directory.CreateTempSubdirectory("qmp-launch-test-").FullName;
        try
        {
            string kernel = Path.Combine(root, "bad-kernel.bin");
            await File.WriteAllTextAsync(kernel, "not a kernel");
            await using var session = new QemuSessionManager(new McpServerConfig());
            var tools = new MelodyMcpTools(session);
            Assert.IsTrue((await tools.VmStartAsync(profile: "x64-headless", memoryMb: 64, cpuCount: 1, kernelPath: kernel)).IsError);
            var failed = await session.GetStatusAsync();
            Assert.IsFalse(failed.ManagedProcessRunning);
            Assert.IsFalse(failed.QmpConnected);
            Assert.IsFalse(failed.SerialConnected);
            Assert.IsTrue((await session.StartAsync(new QemuLaunchRequest { Profile = QemuProfileKind.MinimalNone })).QmpConnected);
            await session.StopAsync();
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [DataRow("file:stream")]
    [DataRow("file.")]
    [DataRow("file ")]
    [DataRow("file\nname")]
    [DataRow("CON")]
    [DataRow("sub/../file")]
    public void SafePaths_RejectNonPortableFileNames(string name)
    {
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => SafePathValidator.ResolveAndValidateRelativeFile(Path.GetTempPath(), name, out _));
        if (!name.Contains('/'))
            Assert.ThrowsExactly<UnauthorizedAccessException>(() => SafePathValidator.CombineOwnedFilePath(Path.GetTempPath(), name));
    }

    [TestMethod]
    public async Task ScreenshotDirectory_ConfiguredParentGetsPrivateOwnedChild()
    {
        string root = Directory.CreateTempSubdirectory("qmp-shot-test-").FullName;
        try
        {
            string keep = Path.Combine(root, "keep.txt");
            await File.WriteAllTextAsync(keep, "keep");
            string child;
            await using (var session = new QemuSessionManager(new McpServerConfig { ScreenshotDirectory = root }))
            {
                child = session.ScreenshotDirectory;
                Assert.AreNotEqual(Path.GetFullPath(root), child);
                Assert.AreEqual(Path.GetFullPath(root), Path.GetDirectoryName(child));
                Assert.IsTrue(Directory.Exists(child));
            }
            Assert.IsFalse(Directory.Exists(child));
            Assert.IsTrue(File.Exists(keep));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task AttachingSameClientsTwice_DoesNotDisposeThem()
    {
        await using var server = new MockTcpQmpServer((_, _) => (true, "{}", null));
        await using var client = await QmpClient.ConnectAsync(server.EndPoint);
        await using var session = new QemuSessionManager(new McpServerConfig());
        await session.AttachClientsAsync(client);
        await session.AttachClientsAsync(client);
        Assert.IsTrue(client.IsConnected);
        await client.ExecuteAsync("ping");
    }

    [TestMethod]
    public async Task StatusCancellation_IsNotSwallowedByAutoAttach()
    {
        await using var session = new QemuSessionManager(new McpServerConfig { QmpEndpoint = "127.0.0.1:1" });
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => session.GetStatusAsync(cts.Token));
    }

    [TestMethod]
    public void LaunchValidation_RejectsUnknownProfile()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new QemuLaunchRequest { Profile = (QemuProfileKind)999 }.Validate());
    }

    [TestMethod]
    public void LaunchPlan_UsesDistinctPortsAndValidAcceleratorFallback()
    {
        QemuLaunchPlan plan = QemuArgumentBuilder.Build(new QemuLaunchRequest
        {
            UseAccelerator = true,
            AttachGuestChannel = true,
        }, Environment.ProcessPath);
        Assert.AreNotEqual(plan.QmpEndPoint.Port, plan.SerialEndPoint!.Port);
        Assert.AreNotEqual(plan.QmpEndPoint.Port, plan.GuestChannelEndPoint!.Port);
        Assert.AreNotEqual(plan.SerialEndPoint.Port, plan.GuestChannelEndPoint.Port);
        Assert.IsFalse(plan.Arguments.Contains("host"), "Host-only CPU selection prevents TCG fallback.");
        for (int i = 0; i < plan.Arguments.Count - 1; i++)
            if (plan.Arguments[i] == "-accel")
                Assert.IsFalse(plan.Arguments[i + 1].Contains(':'), "Each -accel option accepts only one accelerator.");
    }
}
