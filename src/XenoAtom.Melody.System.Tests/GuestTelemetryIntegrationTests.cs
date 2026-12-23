// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Graphics;
using XenoAtom.Melody.Graphics.Vulkan;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.SystemHost;
using McpClient = XenoAtom.Qmp.McpServer.MelodyGuestChannelClient;
using McpInspectResult = XenoAtom.Qmp.McpServer.GuestInspectResult;
using McpRebuildResult = XenoAtom.Qmp.McpServer.GuestRebuildResult;
using McpSyncResult = XenoAtom.Qmp.McpServer.GuestSyncResult;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class GuestTelemetryIntegrationTests
{
    [TestMethod]
    public async Task OversizedRebuildResult_ReplacedByError_DoesNotRequestShutdown()
    {
        await using var pair = await ConnectedTcpPair.CreateAsync();
        using var host = new MelodySystemHost(new MelodySystemHostOptions
        {
            GenerationId = "gen-oversized",
            BootConfig = new BootConfig(devChannelEnabled: true),
            PolicyFilePath = null,
            DevChannelStream = pair.ServerStream,
            SwapchainOverride = LavapipeDrmSwapchain.CreateHeadlessSoftware(320, 200),
            EnableLinuxInputDevices = false,
            RebuildExecutor = (_, _) => Task.FromResult(new GuestRebuildResult(true, "gen-next", 1, new string('x', 17 * 1024 * 1024))),
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<SystemEnd> run = host.RunAsync(timeout.Token);
        try
        {
            await using var client = new McpClient(pair.ClientStream, leaveOpen: true);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => client.RebuildAsync(null, true, timeout.Token));
            McpInspectResult inspect = await client.InspectAsync(false, timeout.Token);
            Assert.AreEqual("gen-oversized", inspect.Generation);
            Assert.AreEqual(SystemEnd.Stop, host.End);
        }
        finally
        {
            host.RequestShutdown();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RebuildShutdown_WaitsForSuccessfulFlushWithoutTimer(bool failFlush)
    {
        await using var pair = await ConnectedTcpPair.CreateAsync();
        using var stream = new ControlledFlushStream(pair.ServerStream, failFlush);
        using var host = new MelodySystemHost(new MelodySystemHostOptions
        {
            GenerationId = "gen-flush",
            BootConfig = new BootConfig(devChannelEnabled: true),
            PolicyFilePath = null,
            DevChannelStream = stream,
            SwapchainOverride = LavapipeDrmSwapchain.CreateHeadlessSoftware(320, 200),
            EnableLinuxInputDevices = false,
            RebuildExecutor = static (_, _) => Task.FromResult(new GuestRebuildResult(true, "gen-next", 1, "ok")),
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<SystemEnd> run = host.RunAsync(timeout.Token);
        try
        {
            await using var client = new McpClient(pair.ClientStream, leaveOpen: true);
            Task<McpRebuildResult> rebuild = client.RebuildAsync(null, true, timeout.Token);
            await stream.FlushEntered.Task.WaitAsync(timeout.Token);
            await Task.Delay(700, timeout.Token); // Longer than the old unsafe 500 ms fallback.
            Assert.IsFalse(run.IsCompleted, "A pending flush must not race host teardown.");
            Assert.IsNotNull(host.Renderer);
            stream.Release.TrySetResult();
            Assert.IsTrue((await rebuild).Succeeded);
            if (failFlush)
            {
                await stream.FlushExited.Task.WaitAsync(timeout.Token);
                Assert.AreEqual(SystemEnd.Stop, host.End);
                host.RequestShutdown();
            }
            Assert.AreEqual(failFlush ? SystemEnd.Stop : SystemEnd.Restart,
                await run.WaitAsync(timeout.Token));
            Assert.AreEqual(failFlush ? null : "gen-next", host.NextGeneration);
        }
        finally
        {
            stream.Release.TrySetResult();
            host.RequestShutdown();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [TestMethod]
    public async Task OnlyASuccessfulUpdateRestartsTheMachine()
    {
        await using var pair = await ConnectedTcpPair.CreateAsync();
        using var host = new MelodySystemHost(new MelodySystemHostOptions
        {
            GenerationId = "gen-update",
            BootConfig = new BootConfig(devChannelEnabled: true),
            PolicyFilePath = null,
            DevChannelStream = pair.ServerStream,
            SwapchainOverride = LavapipeDrmSwapchain.CreateHeadlessSoftware(320, 200),
            EnableLinuxInputDevices = false,
            UpdateExecutor = static (disk, extraArguments, _) => Task.FromResult(new GuestUpdateResult(disk == "/dev/vdb", $"{disk} with '{extraArguments}'")),
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<SystemEnd> run = host.RunAsync(timeout.Token);
        await using var client = new McpClient(pair.ClientStream, leaveOpen: true);

        Assert.IsFalse((await client.UpdateAsync("/dev/vdc", cancellationToken: timeout.Token)).Succeeded);
        Assert.IsNotNull((await client.InspectAsync(cancellationToken: timeout.Token)).Display);

        var result = await client.UpdateAsync("/dev/vdb", "melody.recovery=1", timeout.Token);
        Assert.IsTrue(result.Succeeded);
        Assert.AreEqual("/dev/vdb with 'melody.recovery=1'", result.Message);
        Assert.AreEqual(SystemEnd.Reboot, await run.WaitAsync(timeout.Token));
    }

    [TestMethod]
    public async Task EndToEndWireRoundTrip_McpClientToSystemHost_InspectSyncAndRebuild()
    {
        string tempRoot = Directory.CreateTempSubdirectory("melody-e2e-telemetry-").FullName;
        string hostWorkspace = Path.Combine(tempRoot, "host-ws");
        string guestSrcRoot = Path.Combine(tempRoot, "guest-src");
        Directory.CreateDirectory(hostWorkspace);
        Directory.CreateDirectory(Path.Combine(hostWorkspace, "Sub"));
        Directory.CreateDirectory(guestSrcRoot);

        File.WriteAllText(Path.Combine(hostWorkspace, "Program.cs"), "Console.WriteLine(\"Hello Melody\");");
        File.WriteAllText(Path.Combine(hostWorkspace, "Sub", "Widget.cs"), "namespace Sub; public sealed class Widget {}");

        try
        {
            await using var pair = await ConnectedTcpPair.CreateAsync();
            var swapchain = LavapipeDrmSwapchain.CreateHeadlessSoftware(1024, 600);

            using var host = new MelodySystemHost(new MelodySystemHostOptions
            {
                GenerationId = "gen-e2e-99",
                BootConfig = new BootConfig(mode: MelodyBootMode.SelfHost, devChannelEnabled: true),
                PolicyFilePath = null,
                SourceRootDirectory = guestSrcRoot,
                DevChannelStream = pair.ServerStream,
                SwapchainOverride = swapchain,
                EnableLinuxInputDevices = false,
                ExitOnRebuildRequest = true,
                FrameInterval = TimeSpan.FromMilliseconds(10),
                RebuildExecutor = static (target, _) => Task.FromResult(target == "Unknown.Project"
                    ? new GuestRebuildResult(false, "gen-e2e-99", 0, "unknown project") : new GuestRebuildResult(true, "gen-e2e-100", 1250, "compiled")),
                LogQuery = static (boot, warningsOnly, count, _) => Task.FromResult($"boot={boot} warnings={warningsOnly} count={count}"),
            });

            using var runCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            Task<SystemEnd> hostTask = host.RunAsync(runCts.Token);

            // Wait until the host is ready.
            for (int i = 0; i < 200 && !host.IsReady; i++)
            {
                await Task.Delay(10, runCts.Token);
            }

            Assert.IsTrue(host.IsReady);

            await using var mcpClient = new McpClient(pair.ClientStream, leaveOpen: true);

            // 1. guest_inspect(includeUiTree: true) returns live generation, display, services, and 4 button bounding boxes!
            McpInspectResult inspect = await mcpClient.InspectAsync(includeUiTree: true, runCts.Token);
            Assert.AreEqual(1, inspect.ProtocolVersion);
            Assert.AreEqual("gen-e2e-99", inspect.Generation);
            Assert.IsNotNull(inspect.Display);
            Assert.AreEqual(1024, inspect.Display.Width);
            Assert.AreEqual(600, inspect.Display.Height);
            Assert.IsFalse(string.IsNullOrWhiteSpace(inspect.Display.Backend));
            Assert.IsNotNull(inspect.Services);
            Assert.IsTrue(inspect.Services.Any(static s => s.Name == "melody.system" && s.State == "running"));
            Assert.IsTrue(inspect.Services.Any(static s => s.Name == "melody.broker"));

            Assert.IsTrue(inspect.UiTree.HasValue);
            JsonElement uiTree = inspect.UiTree.Value;
            Assert.AreEqual("melody-diagnostic-dashboard", uiTree.GetProperty("root").GetString());
            Assert.AreEqual(1024, uiTree.GetProperty("width").GetInt32());
            Assert.AreEqual(600, uiTree.GetProperty("height").GetInt32());
            Assert.IsTrue(uiTree.GetProperty("frameCount").GetUInt64() >= 1UL);
            Assert.IsFalse(string.IsNullOrWhiteSpace(uiTree.GetProperty("vulkanBackend").GetString()));
            Assert.IsFalse(string.IsNullOrWhiteSpace(uiTree.GetProperty("gpuDevice").GetString()));
            Assert.IsFalse(string.IsNullOrWhiteSpace(uiTree.GetProperty("drmMode").GetString()));
            StringAssert.Contains(uiTree.GetProperty("runtimeVersion").GetString()!, ".NET");

            JsonElement buttons = uiTree.GetProperty("buttons");
            Assert.AreEqual(4, buttons.GetArrayLength());
            var buttonIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (JsonElement btn in buttons.EnumerateArray())
            {
                string id = btn.GetProperty("id").GetString()!;
                buttonIds.Add(id);
                Assert.IsTrue(btn.GetProperty("width").GetInt32() > 0, $"Button '{id}' must have positive width.");
                Assert.IsTrue(btn.GetProperty("height").GetInt32() > 0, $"Button '{id}' must have positive height.");
            }

            CollectionAssert.AreEquivalent(new[] { "ping", "cycle-theme", "self-test", "rebuild" }, buttonIds.ToArray());

            Assert.AreEqual("boot=-1 warnings=True count=7", (await mcpClient.LogsAsync(-1, warningsOnly: true, count: 7, runCts.Token)).Text);

            // 2. guest_sync stages files atomically with SHA-256 verification.
            McpSyncResult sync = await mcpClient.SyncFilesAsync(
                hostWorkspace,
                ["Program.cs", "Sub/Widget.cs"],
                cancellationToken: runCts.Token);

            Assert.IsTrue(sync.Committed);
            Assert.AreEqual(2, sync.FileCount);
            Assert.AreEqual("Console.WriteLine(\"Hello Melody\");", File.ReadAllText(Path.Combine(guestSrcRoot, "Program.cs")));
            Assert.AreEqual("namespace Sub; public sealed class Widget {}", File.ReadAllText(Path.Combine(guestSrcRoot, "Sub", "Widget.cs")));

            McpRebuildResult noRestart = await mcpClient.RebuildAsync(null, false, runCts.Token);
            Assert.IsTrue(noRestart.Succeeded);
            McpRebuildResult unknownTarget = await mcpClient.RebuildAsync("Unknown.Project", true, runCts.Token);
            Assert.IsFalse(unknownTarget.Succeeded);
            Assert.IsFalse(hostTask.IsCompleted);

            // 3. guest_rebuild returns full response frame AND triggers a clean end for the rebuild!
            McpRebuildResult rebuild = await mcpClient.RebuildAsync(
                target: "XenoAtom.Melody.System",
                restartAfterBuild: true,
                cancellationToken: runCts.Token);

            Assert.IsTrue(rebuild.Succeeded);
            Assert.AreEqual("gen-e2e-100", rebuild.Generation);

            SystemEnd end = await hostTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(SystemEnd.Restart, end);
            Assert.AreEqual("gen-e2e-100", host.NextGeneration);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [TestMethod]
    public async Task DevChannelDisabled_AllowsReadOnlyInspect_AndRejectsSyncAndRebuild()
    {
        string tempRoot = Directory.CreateTempSubdirectory("melody-e2e-disabled-").FullName;
        string hostWorkspace = Path.Combine(tempRoot, "host-ws");
        string guestSrcRoot = Path.Combine(tempRoot, "guest-src");
        Directory.CreateDirectory(hostWorkspace);
        Directory.CreateDirectory(guestSrcRoot);
        File.WriteAllText(Path.Combine(hostWorkspace, "A.cs"), "// blocked");

        try
        {
            await using var pair = await ConnectedTcpPair.CreateAsync();
            using var host = new MelodySystemHost(new MelodySystemHostOptions
            {
                GenerationId = "gen-locked",
                BootConfig = new BootConfig(mode: MelodyBootMode.SelfHost, devChannelEnabled: false),
                PolicyFilePath = null,
                SourceRootDirectory = guestSrcRoot,
                DevChannelStream = pair.ServerStream,
                SwapchainOverride = LavapipeDrmSwapchain.CreateHeadlessSoftware(640, 360),
                EnableLinuxInputDevices = false,
                FrameInterval = TimeSpan.FromMilliseconds(10),
            });

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task<SystemEnd> hostTask = host.RunAsync(cts.Token);

            for (int i = 0; i < 200 && !host.IsReady; i++)
            {
                await Task.Delay(10, cts.Token);
            }

            await using var mcpClient = new McpClient(pair.ClientStream, leaveOpen: true);

            // Inspect succeeds even when admin dev operations are disabled.
            McpInspectResult inspect = await mcpClient.InspectAsync(includeUiTree: false, cts.Token);
            Assert.AreEqual("gen-locked", inspect.Generation);

            // Sync and Rebuild must be strictly denied when melody.dev_channel != 1.
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                mcpClient.SyncFilesAsync(hostWorkspace, ["A.cs"], cancellationToken: cts.Token));
            Assert.IsFalse(File.Exists(Path.Combine(guestSrcRoot, "A.cs")));

            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
                mcpClient.RebuildAsync(target: "XenoAtom.Melody.System", restartAfterBuild: true, cancellationToken: cts.Token));

            host.RequestShutdown();
            SystemEnd end = await hostTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual(SystemEnd.Stop, end);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class ConnectedTcpPair : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly TcpClient _client;
        private readonly TcpClient _server;

        private ConnectedTcpPair(TcpListener listener, TcpClient client, TcpClient server)
        {
            _listener = listener;
            _client = client;
            _server = server;
            ClientStream = client.GetStream();
            ServerStream = server.GetStream();
        }

        public NetworkStream ClientStream { get; }
        public NetworkStream ServerStream { get; }

        public static async Task<ConnectedTcpPair> CreateAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var ep = (IPEndPoint)listener.LocalEndpoint;
            var client = new TcpClient { NoDelay = true };
            Task<TcpClient> acceptTask = listener.AcceptTcpClientAsync();
            await client.ConnectAsync(ep.Address, ep.Port);
            TcpClient server = await acceptTask;
            server.NoDelay = true;
            return new ConnectedTcpPair(listener, client, server);
        }

        public ValueTask DisposeAsync()
        {
            ClientStream.Dispose();
            ServerStream.Dispose();
            _client.Dispose();
            _server.Dispose();
            _listener.Stop();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ControlledFlushStream(Stream inner, bool failFlush) : Stream
    {
        public TaskCompletionSource FlushEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FlushExited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.WriteAsync(buffer, cancellationToken);
        public override void Flush() => throw new NotSupportedException();
        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            FlushEntered.TrySetResult();
            try
            {
                await Release.Task.WaitAsync(cancellationToken);
                if (failFlush) throw new IOException("Flush failed.");
                await inner.FlushAsync(cancellationToken);
            }
            finally { FlushExited.TrySetResult(); }
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
