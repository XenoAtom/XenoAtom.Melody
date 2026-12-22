// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace XenoAtom.Qmp.McpServer.Tests;

[TestClass]
public sealed class McpToolsTests
{
    [TestMethod]
    public async Task VmScreenshot_NativePngAndPpmFallback_ReturnsImageBlockAndCleansTempFiles()
    {
        bool rejectNativePng = false;
        string? lastDumpPath = null;

        byte[] samplePpm = BuildSamplePpm(4, 3);
        byte[] samplePng = PpmToPngConverter.Convert(samplePpm);

        await using var qmpServer = new MockTcpQmpServer((cmd, args) =>
        {
            if (cmd == "screendump")
            {
                string filename = args!.Value.GetProperty("filename").GetString()!;
                lastDumpPath = filename;
                bool wantsPng = args.Value.TryGetProperty("format", out JsonElement fmt) && fmt.GetString() == "png";

                if (wantsPng && rejectNativePng)
                {
                    return (false, "GenericError", "PNG screendump not supported by this QEMU build");
                }

                File.WriteAllBytes(filename, wantsPng ? samplePng : samplePpm);
                return (true, "{}", null);
            }

            if (cmd == "query-status")
            {
                return (true, """{"running": true, "singlestep": false, "status": "running"}""", null);
            }

            return (true, "{}", null);
        });

        await using var session = new QemuSessionManager(new McpServerConfig
        {
            QmpEndpoint = $"{qmpServer.EndPoint.Address}:{qmpServer.EndPoint.Port}",
        });
        var tools = new MelodyMcpTools(session);

        // 1. Native PNG path.
        CallToolResult nativeResult = await tools.VmScreenshotAsync();
        Assert.IsFalse(nativeResult.IsError == true);
        Assert.AreEqual(2, nativeResult.Content.Count);

        var imageBlock = nativeResult.Content[0] as ImageContentBlock;
        Assert.IsNotNull(imageBlock);
        Assert.AreEqual("image/png", imageBlock.MimeType);
        byte[] decodedNative = imageBlock.DecodedData.ToArray();
        Assert.IsTrue(PpmToPngConverter.TryReadPngDimensions(decodedNative, out int w1, out int h1));
        Assert.AreEqual(4, w1);
        Assert.AreEqual(3, h1);

        var textBlock = nativeResult.Content[1] as TextContentBlock;
        Assert.IsNotNull(textBlock);
        using (JsonDocument meta = JsonDocument.Parse(textBlock.Text))
        {
            Assert.IsFalse(meta.RootElement.GetProperty("convertedFromPpm").GetBoolean());
            Assert.AreEqual(4, meta.RootElement.GetProperty("width").GetInt32());
            Assert.AreEqual(3, meta.RootElement.GetProperty("height").GetInt32());
        }

        // Verify runner-owned directory containment and cleanup.
        Assert.IsNotNull(lastDumpPath);
        Assert.IsTrue(lastDumpPath.StartsWith(session.ScreenshotDirectory, StringComparison.OrdinalIgnoreCase));
        Assert.IsFalse(File.Exists(lastDumpPath), "Temporary screenshot file should have been deleted.");

        // 2. Fallback PPM -> PNG path.
        rejectNativePng = true;
        CallToolResult fallbackResult = await tools.VmScreenshotAsync();
        Assert.IsFalse(fallbackResult.IsError == true);

        var fallbackImg = fallbackResult.Content[0] as ImageContentBlock;
        Assert.IsNotNull(fallbackImg);
        Assert.AreEqual("image/png", fallbackImg.MimeType);
        Assert.IsTrue(PpmToPngConverter.TryReadPngDimensions(fallbackImg.DecodedData.Span, out int w2, out int h2));
        Assert.AreEqual(4, w2);
        Assert.AreEqual(3, h2);

        var fallbackText = fallbackResult.Content[1] as TextContentBlock;
        Assert.IsNotNull(fallbackText);
        using (JsonDocument meta = JsonDocument.Parse(fallbackText.Text))
        {
            Assert.IsTrue(meta.RootElement.GetProperty("convertedFromPpm").GetBoolean());
        }

        // Session display dimensions should now reflect the captured screenshot.
        Assert.AreEqual(4, session.DisplayWidth);
        Assert.AreEqual(3, session.DisplayHeight);
    }

    [TestMethod]
    public async Task VmInputTools_KeyTypeAndPointer_SendExpectedQmpEvents()
    {
        var recordedBatches = new List<JsonElement>();

        await using var qmpServer = new MockTcpQmpServer((cmd, args) =>
        {
            if (cmd == "input-send-event")
            {
                recordedBatches.Add(args!.Value.Clone());
            }

            return (true, "{}", null);
        });

        await using var session = new QemuSessionManager(new McpServerConfig
        {
            QmpEndpoint = $"{qmpServer.EndPoint.Address}:{qmpServer.EndPoint.Port}",
            DefaultDisplayWidth = 1000,
            DefaultDisplayHeight = 500,
        });
        var tools = new MelodyMcpTools(session);

        // vm_key combo
        CallToolResult keyRes = await tools.VmKeyAsync(["ctrl", "alt", "delete"]);
        Assert.IsFalse(keyRes.IsError == true);
        Assert.AreEqual(1, recordedBatches.Count);
        Assert.AreEqual(6, recordedBatches[0].GetProperty("events").GetArrayLength());

        // vm_type ASCII
        CallToolResult typeRes = await tools.VmTypeAsync("Ab");
        Assert.IsFalse(typeRes.IsError == true);
        Assert.AreEqual(2, recordedBatches.Count);
        // 'A' (4 events with shift) + 'b' (2 events) = 6 events
        Assert.AreEqual(6, recordedBatches[1].GetProperty("events").GetArrayLength());

        // vm_type rejects non-ASCII
        CallToolResult badType = await tools.VmTypeAsync("hello €");
        Assert.IsTrue(badType.IsError == true);

        // vm_pointer drag with display-aware scaling
        recordedBatches.Clear();
        CallToolResult dragRes = await tools.VmPointerAsync(action: "drag", x: 0, y: 0, button: "left", toX: 999, toY: 499);
        Assert.IsFalse(dragRes.IsError == true);
        Assert.AreEqual(4, recordedBatches.Count);

        // Batch 0: move to (0, 0)
        Assert.AreEqual(0, recordedBatches[0].GetProperty("events")[0].GetProperty("data").GetProperty("value").GetInt32());
        Assert.AreEqual(0, recordedBatches[0].GetProperty("events")[1].GetProperty("data").GetProperty("value").GetInt32());
        // Batch 1: left button down
        Assert.IsTrue(recordedBatches[1].GetProperty("events")[0].GetProperty("data").GetProperty("down").GetBoolean());
        // Batch 2: move to (999, 499) => (32767, 32767)
        Assert.AreEqual(32767, recordedBatches[2].GetProperty("events")[0].GetProperty("data").GetProperty("value").GetInt32());
        Assert.AreEqual(32767, recordedBatches[2].GetProperty("events")[1].GetProperty("data").GetProperty("value").GetInt32());
        // Batch 3: left button up
        Assert.IsFalse(recordedBatches[3].GetProperty("events")[0].GetProperty("data").GetProperty("down").GetBoolean());
    }

    [TestMethod]
    public async Task VmConsoleRead_CursorPaginationTruncationAndLiveTcpStream()
    {
        await using var session = new QemuSessionManager(new McpServerConfig
        {
            SerialBufferCapacityBytes = 256,
        });
        var tools = new MelodyMcpTools(session);

        // Write 300 bytes (> 256 ring capacity) => oldest 44 bytes evicted.
        string payload = new string('A', 44) + new string('B', 200) + new string('C', 56);
        session.SerialBuffer.AppendText(payload);

        // Reading from cursor 0 must report truncation with droppedBytes == 44.
        CallToolResult firstRead = tools.VmConsoleRead(cursor: 0, maxBytes: 100);
        Assert.IsFalse(firstRead.IsError == true);
        var text1 = ((TextContentBlock)firstRead.Content[0]).Text;
        using (JsonDocument doc = JsonDocument.Parse(text1))
        {
            Assert.IsTrue(doc.RootElement.GetProperty("truncated").GetBoolean());
            Assert.AreEqual(44, doc.RootElement.GetProperty("droppedBytes").GetInt64());
            Assert.AreEqual(44, doc.RootElement.GetProperty("cursor").GetInt64());
            Assert.AreEqual(144, doc.RootElement.GetProperty("nextCursor").GetInt64());
            Assert.IsTrue(doc.RootElement.GetProperty("hasMore").GetBoolean());
            Assert.AreEqual(new string('B', 100), doc.RootElement.GetProperty("text").GetString());
        }

        // Incremental read from nextCursor (144) must NOT report truncation.
        CallToolResult secondRead = tools.VmConsoleRead(cursor: 144, maxBytes: 500);
        var text2 = ((TextContentBlock)secondRead.Content[0]).Text;
        using (JsonDocument doc = JsonDocument.Parse(text2))
        {
            Assert.IsFalse(doc.RootElement.GetProperty("truncated").GetBoolean());
            Assert.AreEqual(0, doc.RootElement.GetProperty("droppedBytes").GetInt64());
            Assert.AreEqual(300, doc.RootElement.GetProperty("nextCursor").GetInt64());
            Assert.IsFalse(doc.RootElement.GetProperty("hasMore").GetBoolean());
            Assert.AreEqual(new string('B', 100) + new string('C', 56), doc.RootElement.GetProperty("text").GetString());
        }

        // Verify live TCP serial stream ingestion.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serialEp = (IPEndPoint)listener.LocalEndpoint;

        Task sendTask = Task.Run(async () =>
        {
            using TcpClient accepted = await listener.AcceptTcpClientAsync();
            await using NetworkStream ns = accepted.GetStream();
            await ns.WriteAsync("melody-boot-ok\n"u8.ToArray());
            await ns.FlushAsync();
        });

        await session.SerialBuffer.ConnectAsync(serialEp);
        await sendTask.WaitAsync(TimeSpan.FromSeconds(5));

        // Poll briefly for background reader to ingest the bytes.
        DateTime deadline = DateTime.UtcNow.AddSeconds(3);
        while (session.SerialBuffer.TotalBytesWritten < 315 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        SerialConsoleReadResult tail = session.ReadConsole(cursor: 300);
        Assert.AreEqual("melody-boot-ok\n", tail.Text);
    }

    [TestMethod]
    public async Task GuestChannel_DevChannelGating_PathTraversalRejection_AndSha256Sync()
    {
        string tempWorkspace = Path.Combine(Path.GetTempPath(), $"melody-ws-{Guid.NewGuid():N}");
        string outsideFile = Path.Combine(Path.GetTempPath(), $"melody-secret-{Guid.NewGuid():N}.txt");
        Directory.CreateDirectory(Path.Combine(tempWorkspace, "src"));
        await File.WriteAllTextAsync(Path.Combine(tempWorkspace, "src", "App.cs"), "Console.WriteLine(\"Melody\");");
        await File.WriteAllTextAsync(outsideFile, "TOP_SECRET");

        bool tamperGuestSha = false;

        await using var guestServer = new MockGuestChannelServer((op, payload) =>
        {
            if (op == "inspect")
            {
                return (true, """{"protocolVersion":1,"generation":"gen-42","display":{"width":1920,"height":1080,"backend":"lavapipe"},"services":[{"name":"broker","state":"running","pid":2}]}""", null);
            }

            if (op == "logs")
            {
                Assert.AreEqual(-1, payload!.Value.GetProperty("boot").GetInt32());
                Assert.IsTrue(payload.Value.GetProperty("warningsOnly").GetBoolean());
                Assert.AreEqual(20, payload.Value.GetProperty("count").GetInt32());
                return (true, """{"text":"The boot of 2026-12-22 ended normally.\n[melody.init] a warning"}""", null);
            }

            if (op == "sync")
            {
                string manifestSha = payload!.Value.GetProperty("manifestSha256").GetString()!;
                var acks = new List<string>();
                long totalBytes = 0;
                foreach (JsonElement file in payload.Value.GetProperty("files").EnumerateArray())
                {
                    string rel = file.GetProperty("relativePath").GetString()!;
                    byte[] raw = Convert.FromBase64String(file.GetProperty("contentBase64").GetString()!);
                    string sha = tamperGuestSha ? "0000000000000000000000000000000000000000000000000000000000000000" : Convert.ToHexStringLower(SHA256.HashData(raw));
                    totalBytes += raw.Length;
                    acks.Add($"{{\"relativePath\":{JsonSerializer.Serialize(rel)},\"sha256\":{JsonSerializer.Serialize(sha)},\"sizeBytes\":{raw.Length}}}");
                }

                string ackJson = $"{{\"committed\":true,\"manifestSha256\":{JsonSerializer.Serialize(manifestSha)},\"fileCount\":{acks.Count},\"totalBytes\":{totalBytes},\"files\":[{string.Join(',', acks)}]}}";
                return (true, ackJson, null);
            }

            if (op == "rebuild")
            {
                return (true, """{"succeeded":true,"generation":"gen-43","durationMs":125,"output":"Build succeeded."}""", null);
            }

            return (false, "{}", $"Unknown op {op}");
        });

        try
        {
            // 1. Dev channel DISABLED by default: guest_inspect and guest_logs work, guest_sync and guest_rebuild MUST be rejected!
            await using (var lockedSession = new QemuSessionManager(new McpServerConfig
            {
                GuestChannelEndpoint = $"{guestServer.EndPoint.Address}:{guestServer.EndPoint.Port}",
                WorkspaceRoot = tempWorkspace,
                EnableDevChannel = false,
            }))
            {
                var lockedTools = new MelodyMcpTools(lockedSession);

                CallToolResult inspectRes = await lockedTools.GuestInspectAsync(includeUiTree: true);
                Assert.IsFalse(inspectRes.IsError == true);
                StringAssert.Contains(((TextContentBlock)inspectRes.Content[0]).Text, "gen-42");
                Assert.AreEqual(1920, lockedSession.DisplayWidth);
                Assert.AreEqual(1080, lockedSession.DisplayHeight);

                CallToolResult logs = await lockedTools.GuestLogsAsync(boot: -1, warningsOnly: true, count: 20);
                Assert.IsFalse(logs.IsError == true);
                Assert.AreEqual("The boot of 2026-12-22 ended normally.\n[melody.init] a warning", ((TextContentBlock)logs.Content[0]).Text);
                Assert.IsTrue((await lockedTools.GuestLogsAsync(boot: 1)).IsError == true, "There is no boot after this one.");

                CallToolResult blockedSync = await lockedTools.GuestSyncAsync(["src/App.cs"]);
                Assert.IsTrue(blockedSync.IsError == true);
                StringAssert.Contains(((TextContentBlock)blockedSync.Content[0]).Text, "--enable-dev-channel");

                CallToolResult blockedRebuild = await lockedTools.GuestRebuildAsync();
                Assert.IsTrue(blockedRebuild.IsError == true);
                StringAssert.Contains(((TextContentBlock)blockedRebuild.Content[0]).Text, "--enable-dev-channel");
            }

            // 2. Dev channel ENABLED: traversal escapes rejected, valid sync + SHA256 verification succeeds, tampered SHA rejected!
            await using (var devSession = new QemuSessionManager(new McpServerConfig
            {
                GuestChannelEndpoint = $"{guestServer.EndPoint.Address}:{guestServer.EndPoint.Port}",
                WorkspaceRoot = tempWorkspace,
                EnableDevChannel = true,
                MaxSyncTotalBytes = 1024,
            }))
            {
                var devTools = new MelodyMcpTools(devSession);

                // Path traversal & rooted path attacks MUST be rejected.
                string[] hostilePaths =
                [
                    "../" + Path.GetFileName(outsideFile),
                    "src/../../" + Path.GetFileName(outsideFile),
                    outsideFile,
                    "/etc/passwd",
                    "src/./App.cs",
                    "src//App.cs",
                    "src/App.cs\0.txt",
                ];

                foreach (string hostile in hostilePaths)
                {
                    CallToolResult attackRes = await devTools.GuestSyncAsync([hostile]);
                    Assert.IsTrue(attackRes.IsError == true, $"Expected hostile path '{hostile}' to be rejected.");
                }

                // Valid sync succeeds with verified SHA-256.
                CallToolResult syncOk = await devTools.GuestSyncAsync(["src/App.cs"]);
                Assert.IsFalse(syncOk.IsError == true);
                StringAssert.Contains(((TextContentBlock)syncOk.Content[0]).Text, "\"committed\":true");

                // Tampered guest SHA-256 acknowledgment is detected and rejected!
                tamperGuestSha = true;
                CallToolResult tampered = await devTools.GuestSyncAsync(["src/App.cs"]);
                Assert.IsTrue(tampered.IsError == true);
                StringAssert.Contains(((TextContentBlock)tampered.Content[0]).Text, "SHA-256");

                // Rebuild succeeds when dev channel is enabled.
                CallToolResult rebuildOk = await devTools.GuestRebuildAsync(target: "system", restartAfterBuild: true);
                Assert.IsFalse(rebuildOk.IsError == true);
                StringAssert.Contains(((TextContentBlock)rebuildOk.Content[0]).Text, "gen-43");
            }
        }
        finally
        {
            if (Directory.Exists(tempWorkspace)) Directory.Delete(tempWorkspace, recursive: true);
            if (File.Exists(outsideFile)) File.Delete(outsideFile);
        }
    }

    [TestMethod]
    public void EndpointParser_AndQemuProfileValidation()
    {
        Assert.IsInstanceOfType<IPEndPoint>(EndpointParser.Parse("127.0.0.1:4444"));
        Assert.IsInstanceOfType<IPEndPoint>(EndpointParser.Parse("tcp://127.0.0.1:4444"));
        Assert.IsInstanceOfType<IPEndPoint>(EndpointParser.Parse("[::1]:4444"));
        Assert.IsInstanceOfType<DnsEndPoint>(EndpointParser.Parse("localhost:4444"));
        Assert.IsInstanceOfType<UnixDomainSocketEndPoint>(EndpointParser.Parse("unix:/tmp/qmp.sock"));
        Assert.IsInstanceOfType<UnixDomainSocketEndPoint>(EndpointParser.Parse("unix:///tmp/qmp.sock"));
        Assert.IsInstanceOfType<UnixDomainSocketEndPoint>(EndpointParser.Parse("/tmp/qmp.sock"));

        Assert.ThrowsExactly<ArgumentException>(() => EndpointParser.Parse("not-an-endpoint"));
        Assert.ThrowsExactly<ArgumentException>(() => EndpointParser.Parse("127.0.0.1:99999"));

        Assert.AreEqual(QemuProfileKind.MinimalNone, QemuLaunchRequest.ParseProfile("minimal-none"));
        Assert.AreEqual(QemuProfileKind.X64Headless, QemuLaunchRequest.ParseProfile("x64-headless"));
        Assert.AreEqual(QemuProfileKind.X64VirtioGpu, QemuLaunchRequest.ParseProfile("x64-virtio-gpu"));
        Assert.AreEqual(QemuProfileKind.Arm64Virt, QemuLaunchRequest.ParseProfile("arm64-virt"));
        Assert.ThrowsExactly<ArgumentException>(() => QemuLaunchRequest.ParseProfile("arbitrary-shell"));
    }

    [TestMethod]
    public async Task LiveQemuMcpLifecycle_StartStatusAndStop()
    {
        if (QemuBinaryLocator.TryFind(QemuProfileKind.MinimalNone) is null)
        {
            Assert.Inconclusive("qemu-system-x86_64 not found on this machine; skipping live MCP lifecycle smoke test.");
            return;
        }

        await using var session = new QemuSessionManager(new McpServerConfig
        {
            DefaultProfile = QemuProfileKind.MinimalNone,
        });
        var tools = new MelodyMcpTools(session);

        CallToolResult startRes = await tools.VmStartAsync(profile: "minimal-none");
        Assert.IsFalse(startRes.IsError == true, ((TextContentBlock)startRes.Content[0]).Text);
        using (JsonDocument doc = JsonDocument.Parse(((TextContentBlock)startRes.Content[0]).Text))
        {
            Assert.IsTrue(doc.RootElement.GetProperty("qmpConnected").GetBoolean());
            Assert.IsTrue(doc.RootElement.GetProperty("managedProcessRunning").GetBoolean());
        }

        CallToolResult statusRes = await tools.VmStatusAsync();
        Assert.IsFalse(statusRes.IsError == true);

        CallToolResult stopRes = await tools.VmStopAsync();
        Assert.IsFalse(stopRes.IsError == true);

        CallToolResult afterStop = await tools.VmStatusAsync();
        using (JsonDocument doc = JsonDocument.Parse(((TextContentBlock)afterStop.Content[0]).Text))
        {
            Assert.IsFalse(doc.RootElement.GetProperty("qmpConnected").GetBoolean());
            Assert.IsFalse(doc.RootElement.GetProperty("managedProcessRunning").GetBoolean());
        }
    }

    private static byte[] BuildSamplePpm(int width, int height)
    {
        byte[] header = Encoding.ASCII.GetBytes($"P6\n{width} {height}\n255\n");
        byte[] pixels = new byte[width * height * 3];
        for (int i = 0; i < pixels.Length; i++)
        {
            pixels[i] = (byte)((i * 37) & 0xFF);
        }

        return [.. header, .. pixels];
    }
}
