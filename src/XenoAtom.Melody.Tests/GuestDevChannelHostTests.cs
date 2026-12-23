// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class GuestDevChannelHostTests
{
    [TestMethod]
    public void SyncTransaction_FailureDoesNotPublishPartialFiles()
    {
        string root = Directory.CreateTempSubdirectory("melody-transaction-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "first"), "original");
            Directory.CreateDirectory(Path.Combine(root, "occupied"));
            Assert.ThrowsExactly<InvalidDataException>(() => SourceTreeTransaction.Commit(root,
                [("first", "", "replacement"u8.ToArray()), ("occupied", "", "invalid"u8.ToArray())], default));
            Assert.AreEqual("original", File.ReadAllText(Path.Combine(root, "first")));
            Assert.IsTrue(Directory.Exists(Path.Combine(root, "occupied")));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void SyncTransaction_PreservesUnchangedFilesAndHonorsCancellation()
    {
        string root = Directory.CreateTempSubdirectory("melody-transaction-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(root, "untouched"), "keep");
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            Assert.ThrowsExactly<OperationCanceledException>(() => SourceTreeTransaction.Commit(root,
                [("new", "", "new"u8.ToArray())], canceled.Token));
            Assert.IsFalse(File.Exists(Path.Combine(root, "new")));
            SourceTreeTransaction.Commit(root, [("new", "", "new"u8.ToArray())], default);
            Assert.AreEqual("keep", File.ReadAllText(Path.Combine(root, "untouched")));
            Assert.AreEqual("new", File.ReadAllText(Path.Combine(root, "new")));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task InvalidPayloadDoesNotInvokeRebuild_AndWindowsRejectsCaseAliases()
    {
        string root = Directory.CreateTempSubdirectory("melody-wire-validation-").FullName;
        try
        {
            int rebuilds = 0;
            var host = new GuestDevChannelHost(new GuestDevChannelHostOptions
            {
                DevChannelEnabled = true, SourceRootDirectory = root,
                InspectHandler = (_, _) => Task.FromResult(new GuestInspectResult(1, null, null, null, null)),
                RebuildHandler = (_, _, _) => { rebuilds++; return Task.FromResult(new GuestRebuildResult(true, null, 0, null)); },
            });
            await using var pair = await ConnectedTcpPair.CreateAsync();
            Task server = host.ServeStreamAsync(pair.ServerStream);
            using var reply = await SendWireRequestAsync(pair.ClientStream,
                """{"version":1,"id":"bad","op":"rebuild","payload":42}""");
            Assert.IsFalse(reply.RootElement.GetProperty("ok").GetBoolean());
            Assert.AreEqual(0, rebuilds);
            if (OperatingSystem.IsWindows())
            {
                string hash = Convert.ToHexStringLower(SHA256.HashData([]));
                string manifest = ComputeClientManifestSha256(("a", hash, 0), ("A", hash, 0));
                string json = JsonSerializer.Serialize(new
                {
                    version = 1, id = "aliases", op = "sync",
                    payload = new { manifestSha256 = manifest, files = new[]
                    {
                        new { relativePath = "a", sha256 = hash, sizeBytes = 0, contentBase64 = "" },
                        new { relativePath = "A", sha256 = hash, sizeBytes = 0, contentBase64 = "" },
                    }},
                });
                using var duplicate = await SendWireRequestAsync(pair.ClientStream, json);
                Assert.IsFalse(duplicate.RootElement.GetProperty("ok").GetBoolean());
                Assert.AreEqual(0, Directory.GetFileSystemEntries(root).Length);
            }
            pair.ClientStream.Close();
            await server.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task LogsAreReadableWithoutDevelopmentPrivileges()
    {
        var host = new GuestDevChannelHost(new GuestDevChannelHostOptions
        {
            DevChannelEnabled = false,
            InspectHandler = (_, _) => Task.FromResult(new GuestInspectResult(1, null, null, null, null)),
            LogsHandler = (boot, warningsOnly, count, _) => Task.FromResult(new GuestLogsResult($"boot={boot} warnings={warningsOnly} count={count}")),
        });
        await using var pair = await ConnectedTcpPair.CreateAsync();
        Task server = host.ServeStreamAsync(pair.ServerStream);

        Assert.AreEqual("boot=-1 warnings=True count=5", await ReadLogsAsync("""{"version":1,"id":"l-1","op":"logs","payload":{"boot":-1,"warningsOnly":true,"count":5}}"""));
        Assert.AreEqual("boot=-2 warnings=False count=100", await ReadLogsAsync("""{"version":1,"id":"l-2","op":"logs","payload":{"boot":-2}}"""));
        Assert.AreEqual("boot=0 warnings=False count=100", await ReadLogsAsync("""{"version":1,"id":"l-3","op":"logs"}"""));

        pair.ClientStream.Close();
        await server.WaitAsync(TimeSpan.FromSeconds(5));

        async Task<string?> ReadLogsAsync(string request)
        {
            using JsonDocument response = await SendWireRequestAsync(pair.ClientStream, request);
            Assert.IsTrue(response.RootElement.GetProperty("ok").GetBoolean());
            return response.RootElement.GetProperty("payload").GetProperty("text").GetString();
        }
    }

    [TestMethod]
    public async Task LogsWithoutALogServiceAreAnError()
    {
        var host = new GuestDevChannelHost(new GuestDevChannelHostOptions
        {
            InspectHandler = (_, _) => Task.FromResult(new GuestInspectResult(1, null, null, null, null)),
        });
        await using var pair = await ConnectedTcpPair.CreateAsync();
        Task server = host.ServeStreamAsync(pair.ServerStream);

        using (JsonDocument response = await SendWireRequestAsync(pair.ClientStream, """{"version":1,"id":"l-1","op":"logs","payload":{}}"""))
        {
            Assert.IsFalse(response.RootElement.GetProperty("ok").GetBoolean());
            Assert.AreEqual("The guest has no log to read.", response.RootElement.GetProperty("error").GetString());
        }

        pair.ClientStream.Close();
        await server.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [TestMethod]
    public async Task GuestDevChannelHost_EndToEndWireRoundTrip_InspectSyncAndRebuild()
    {
        string tempSrc = Directory.CreateTempSubdirectory("melody-devchan-src-").FullName;
        try
        {
            var host = new GuestDevChannelHost(new GuestDevChannelHostOptions
            {
                DevChannelEnabled = true,
                SourceRootDirectory = tempSrc,
                InspectHandler = (includeUiTree, _) =>
                {
                    JsonElement? ui = includeUiTree
                        ? JsonDocument.Parse("""{"root":"desktop"}""").RootElement.Clone()
                        : null;
                    return Task.FromResult(new GuestInspectResult(
                        ProtocolVersion: 1,
                        Generation: "gen-42",
                        Display: new GuestDisplayInfo(1280, 720, "lavapipe-drm"),
                        Services: [new GuestServiceInfo("melody.system", "running", 2)],
                        UiTree: ui));
                },
                RebuildHandler = (target, restart, _) =>
                    Task.FromResult(new GuestRebuildResult(true, "gen-43", 1250, $"rebuilt {target ?? "default"} restart={restart}")),
            });

            await using var pair = await ConnectedTcpPair.CreateAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task serverTask = host.ServeStreamAsync(pair.ServerStream, cts.Token);

            // 1. guest_inspect round-trip (matches MelodyGuestChannelClient envelope exact wire format).
            JsonDocument inspectResp = await SendWireRequestAsync(
                pair.ClientStream,
                """{"version":1,"id":"g-1","op":"inspect","payload":{"includeUiTree":true}}""",
                cts.Token);
            using (inspectResp)
            {
                JsonElement root = inspectResp.RootElement;
                Assert.AreEqual(1, root.GetProperty("version").GetInt32());
                Assert.AreEqual("g-1", root.GetProperty("id").GetString());
                Assert.IsTrue(root.GetProperty("ok").GetBoolean());
                JsonElement payload = root.GetProperty("payload");
                Assert.AreEqual(1, payload.GetProperty("protocolVersion").GetInt32());
                Assert.AreEqual("gen-42", payload.GetProperty("generation").GetString());
                Assert.AreEqual(1280, payload.GetProperty("display").GetProperty("width").GetInt32());
                Assert.AreEqual("desktop", payload.GetProperty("uiTree").GetProperty("root").GetString());
            }

            // 2. guest_sync round-trip with SHA-256 verification and atomic commit.
            byte[] fileA = Encoding.UTF8.GetBytes("namespace Demo; public class A {}");
            byte[] fileB = Encoding.UTF8.GetBytes("namespace Demo; public class B {}");
            string shaA = Convert.ToHexStringLower(SHA256.HashData(fileA));
            string shaB = Convert.ToHexStringLower(SHA256.HashData(fileB));
            string manifestSha = ComputeClientManifestSha256(("Sub/B.cs", shaB, fileB.LongLength), ("A.cs", shaA, fileA.LongLength));

            string syncReq = JsonSerializer.Serialize(new
            {
                version = 1,
                id = "g-2",
                op = "sync",
                payload = new
                {
                    manifestSha256 = manifestSha,
                    files = new[]
                    {
                        new { relativePath = "Sub/B.cs", sha256 = shaB, sizeBytes = fileB.LongLength, contentBase64 = Convert.ToBase64String(fileB) },
                        new { relativePath = "A.cs", sha256 = shaA, sizeBytes = fileA.LongLength, contentBase64 = Convert.ToBase64String(fileA) },
                    },
                },
            });

            using (JsonDocument syncResp = await SendWireRequestAsync(pair.ClientStream, syncReq, cts.Token))
            {
                Assert.IsTrue(syncResp.RootElement.GetProperty("ok").GetBoolean());
                JsonElement p = syncResp.RootElement.GetProperty("payload");
                Assert.IsTrue(p.GetProperty("committed").GetBoolean());
                Assert.AreEqual(manifestSha, p.GetProperty("manifestSha256").GetString());
                Assert.AreEqual(2, p.GetProperty("fileCount").GetInt32());
                Assert.AreEqual(fileA.LongLength + fileB.LongLength, p.GetProperty("totalBytes").GetInt64());
            }

            Assert.AreEqual("namespace Demo; public class A {}", File.ReadAllText(Path.Combine(tempSrc, "A.cs")));
            Assert.AreEqual("namespace Demo; public class B {}", File.ReadAllText(Path.Combine(tempSrc, "Sub", "B.cs")));

            // 3. guest_rebuild round-trip.
            using (JsonDocument rebuildResp = await SendWireRequestAsync(
                pair.ClientStream,
                """{"version":1,"id":"g-3","op":"rebuild","payload":{"target":"XenoAtom.Melody.System","restartAfterBuild":true}}""",
                cts.Token))
            {
                Assert.IsTrue(rebuildResp.RootElement.GetProperty("ok").GetBoolean());
                JsonElement p = rebuildResp.RootElement.GetProperty("payload");
                Assert.IsTrue(p.GetProperty("succeeded").GetBoolean());
                Assert.AreEqual("gen-43", p.GetProperty("generation").GetString());
                Assert.AreEqual(1250L, p.GetProperty("durationMs").GetInt64());
            }

            pair.ClientStream.Close();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            Directory.Delete(tempSrc, recursive: true);
        }
    }

    [TestMethod]
    public async Task GuestDevChannelHost_RejectsSyncAndRebuildWhenDisabled_AndRejectsTraversalAndBadSha()
    {
        string tempSrc = Directory.CreateTempSubdirectory("melody-devchan-sec-").FullName;
        try
        {
            // 1. Disabled dev channel must still serve inspect, but reject sync and rebuild!
            var disabledHost = new GuestDevChannelHost(new GuestDevChannelHostOptions
            {
                DevChannelEnabled = false,
                SourceRootDirectory = tempSrc,
                InspectHandler = (_, _) => Task.FromResult(new GuestInspectResult(1, "gen-1", null, null, null)),
                RebuildHandler = (_, _, _) => Task.FromResult(new GuestRebuildResult(true, "gen-2", 1, "should-not-run")),
            });

            await using (var pair = await ConnectedTcpPair.CreateAsync())
            {
                Task srv = disabledHost.ServeStreamAsync(pair.ServerStream);

                using (JsonDocument inspect = await SendWireRequestAsync(pair.ClientStream, """{"version":1,"id":"d-1","op":"inspect","payload":{"includeUiTree":false}}"""))
                {
                    Assert.IsTrue(inspect.RootElement.GetProperty("ok").GetBoolean());
                }

                using (JsonDocument syncDenied = await SendWireRequestAsync(pair.ClientStream, """{"version":1,"id":"d-2","op":"sync","payload":{"manifestSha256":"abc","files":[]}}"""))
                {
                    Assert.IsFalse(syncDenied.RootElement.GetProperty("ok").GetBoolean());
                    StringAssert.Contains(syncDenied.RootElement.GetProperty("error").GetString()!, "disabled");
                }

                using (JsonDocument updateDenied = await SendWireRequestAsync(pair.ClientStream, """{"version":1,"id":"d-4","op":"update","payload":{"disk":"/dev/vdb"}}"""))
                {
                    Assert.IsFalse(updateDenied.RootElement.GetProperty("ok").GetBoolean());
                    StringAssert.Contains(updateDenied.RootElement.GetProperty("error").GetString()!, "disabled");
                }

                using (JsonDocument rebuildDenied = await SendWireRequestAsync(pair.ClientStream, """{"version":1,"id":"d-3","op":"rebuild","payload":{"restartAfterBuild":true}}"""))
                {
                    Assert.IsFalse(rebuildDenied.RootElement.GetProperty("ok").GetBoolean());
                    StringAssert.Contains(rebuildDenied.RootElement.GetProperty("error").GetString()!, "disabled");
                }

                pair.ClientStream.Close();
                await srv.WaitAsync(TimeSpan.FromSeconds(5));
            }

            // 2. Enabled dev channel rejects path traversal and SHA-256 mismatch without writing files.
            var enabledHost = new GuestDevChannelHost(new GuestDevChannelHostOptions
            {
                DevChannelEnabled = true,
                SourceRootDirectory = tempSrc,
                InspectHandler = (_, _) => Task.FromResult(new GuestInspectResult(1, "gen-1", null, null, null)),
            });

            await using (var pair = await ConnectedTcpPair.CreateAsync())
            {
                Task srv = enabledHost.ServeStreamAsync(pair.ServerStream);

                byte[] payload = Encoding.UTF8.GetBytes("pwned");
                string sha = Convert.ToHexStringLower(SHA256.HashData(payload));

                // Path traversal "../escape.txt"
                string traversalReq = JsonSerializer.Serialize(new
                {
                    version = 1,
                    id = "s-1",
                    op = "sync",
                    payload = new
                    {
                        manifestSha256 = ComputeClientManifestSha256(("../escape.txt", sha, payload.LongLength)),
                        files = new[] { new { relativePath = "../escape.txt", sha256 = sha, sizeBytes = payload.LongLength, contentBase64 = Convert.ToBase64String(payload) } },
                    },
                });
                using (JsonDocument resp = await SendWireRequestAsync(pair.ClientStream, traversalReq))
                {
                    Assert.IsFalse(resp.RootElement.GetProperty("ok").GetBoolean());
                }

                Assert.IsFalse(File.Exists(Path.GetFullPath(Path.Combine(tempSrc, "..", "escape.txt"))));

                // Rooted path "/etc/passwd"
                string rootedReq = JsonSerializer.Serialize(new
                {
                    version = 1,
                    id = "s-2",
                    op = "sync",
                    payload = new
                    {
                        manifestSha256 = ComputeClientManifestSha256(("/etc/passwd", sha, payload.LongLength)),
                        files = new[] { new { relativePath = "/etc/passwd", sha256 = sha, sizeBytes = payload.LongLength, contentBase64 = Convert.ToBase64String(payload) } },
                    },
                });
                using (JsonDocument resp = await SendWireRequestAsync(pair.ClientStream, rootedReq))
                {
                    Assert.IsFalse(resp.RootElement.GetProperty("ok").GetBoolean());
                }

                // Wrong file SHA-256
                string badShaReq = JsonSerializer.Serialize(new
                {
                    version = 1,
                    id = "s-3",
                    op = "sync",
                    payload = new
                    {
                        manifestSha256 = ComputeClientManifestSha256(("bad.txt", "0000000000000000", payload.LongLength)),
                        files = new[] { new { relativePath = "bad.txt", sha256 = "0000000000000000", sizeBytes = payload.LongLength, contentBase64 = Convert.ToBase64String(payload) } },
                    },
                });
                using (JsonDocument resp = await SendWireRequestAsync(pair.ClientStream, badShaReq))
                {
                    Assert.IsFalse(resp.RootElement.GetProperty("ok").GetBoolean());
                }

                Assert.IsFalse(File.Exists(Path.Combine(tempSrc, "bad.txt")));

                pair.ClientStream.Close();
                await srv.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            Directory.Delete(tempSrc, recursive: true);
        }
    }

    private static string ComputeClientManifestSha256(params (string RelPath, string Sha256, long Size)[] entries)
    {
        var sb = new StringBuilder();
        foreach (var e in entries.OrderBy(static x => x.RelPath, StringComparer.Ordinal))
        {
            sb.Append(e.RelPath).Append(':').Append(e.Sha256).Append(':')
                .Append(e.Size.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static async Task<JsonDocument> SendWireRequestAsync(Stream stream, string requestJson, CancellationToken ct = default)
    {
        byte[] body = Encoding.UTF8.GetBytes(requestJson);
        byte[] prefix = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(prefix, (uint)body.Length);
        await stream.WriteAsync(prefix, ct);
        await stream.WriteAsync(body, ct);
        await stream.FlushAsync(ct);

        byte[] respLenBuf = new byte[4];
        await stream.ReadExactlyAsync(respLenBuf, ct);
        uint respLen = BinaryPrimitives.ReadUInt32LittleEndian(respLenBuf);
        byte[] respBody = new byte[respLen];
        await stream.ReadExactlyAsync(respBody, ct);
        return JsonDocument.Parse(respBody);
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
}
