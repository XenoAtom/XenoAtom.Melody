// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.SystemHost;
using McpClient = XenoAtom.Qmp.McpServer.MelodyGuestChannelClient;
using McpInspectResult = XenoAtom.Qmp.McpServer.GuestInspectResult;
using McpRebuildResult = XenoAtom.Qmp.McpServer.GuestRebuildResult;
using McpSyncResult = XenoAtom.Qmp.McpServer.GuestSyncResult;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class DevelopmentHostTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task AnswerThatIsTooLong_IsAnError_AndNothingEnds()
    {
        await using var pair = await ConnectedTcpPair.CreateAsync();
        using DevelopmentHost host = Create(pair.ServerStream, update: static (_, _, _) => Task.FromResult(new GuestUpdateResult(true, new string('x', 17 * 1024 * 1024))));
        Task<SystemEnd> run = host.RunAsync();
        await using var client = new McpClient(pair.ClientStream, leaveOpen: true);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => client.UpdateAsync("/dev/vdb").WaitAsync(Limit));
        Assert.AreEqual("os-1", (await client.InspectAsync().WaitAsync(Limit)).Generation);
        Assert.IsFalse(run.IsCompleted);
        await EndAsync(host, run);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Rebuild_EndsTheHost_AfterThePcHasTheAnswer(bool hasFailure)
    {
        await using var pair = await ConnectedTcpPair.CreateAsync();
        using var port = new ControlledFlushStream(pair.ServerStream, hasFailure);
        using DevelopmentHost host = Create(port, compile: CompileAsync);
        Task<SystemEnd> run = host.RunAsync();
        await using var client = new McpClient(pair.ClientStream, leaveOpen: true);
        Task<McpRebuildResult> rebuild = client.RebuildAsync(null, true);
        await port.FlushEntered.Task.WaitAsync(Limit);
        Assert.IsFalse(host.ShutdownToken.IsCancellationRequested);
        port.Release.TrySetResult();
        Assert.IsTrue((await rebuild.WaitAsync(Limit)).Succeeded);
        if (hasFailure)
        {
            await port.FlushExited.Task.WaitAsync(Limit);
            await EndAsync(host, run);
        }
        else Assert.AreEqual(SystemEnd.Restart, await run.WaitAsync(Limit));
        Assert.AreEqual(hasFailure ? null : "os-2", host.NextGeneration);
    }

    [TestMethod]
    public async Task OnlyASuccessfulUpdate_RestartsTheMachine()
    {
        await using var pair = await ConnectedTcpPair.CreateAsync();
        using DevelopmentHost host = Create(pair.ServerStream, update: static (disk, extraArguments, _) => Task.FromResult(new GuestUpdateResult(disk == "/dev/vdb", $"{disk} with '{extraArguments}'")));
        Task<SystemEnd> run = host.RunAsync();
        await using var client = new McpClient(pair.ClientStream, leaveOpen: true);

        Assert.IsFalse((await client.UpdateAsync("/dev/vdc").WaitAsync(Limit)).Succeeded);
        Assert.AreEqual("os-1", (await client.InspectAsync().WaitAsync(Limit)).Generation);

        var result = await client.UpdateAsync("/dev/vdb", "melody.recovery=1").WaitAsync(Limit);
        Assert.IsTrue(result.Succeeded);
        Assert.AreEqual("/dev/vdb with 'melody.recovery=1'", result.Message);
        Assert.AreEqual(SystemEnd.Reboot, await run.WaitAsync(Limit));
    }

    [TestMethod]
    public async Task Pc_SeesTheServices_SendsSources_AndAsksForABuild()
    {
        string root = Directory.CreateTempSubdirectory("melody-dev-host-").FullName;
        string pc = Path.Combine(root, "pc");
        string machine = Path.Combine(root, "machine");
        Directory.CreateDirectory(Path.Combine(pc, "Sub"));
        Directory.CreateDirectory(machine);
        File.WriteAllText(Path.Combine(pc, "Program.cs"), "Console.WriteLine(\"Hello Melody\");");
        File.WriteAllText(Path.Combine(pc, "Sub", "Widget.cs"), "namespace Sub; public sealed class Widget {}");
        try
        {
            await using var pair = await ConnectedTcpPair.CreateAsync();
            using DevelopmentHost host = Create(pair.ServerStream, machine, compile: CompileAsync);
            Task<SystemEnd> run = host.RunAsync();
            await using var client = new McpClient(pair.ClientStream, leaveOpen: true);

            McpInspectResult inspect = await client.InspectAsync(includeUiTree: true).WaitAsync(Limit);
            Assert.AreEqual("os-1", inspect.Generation);
            Assert.IsNull(inspect.Display, "System has no screen.");
            CollectionAssert.AreEqual(new[] { "melody.system: running", "test.clock: Ready" }, inspect.Services!.Select(static service => $"{service.Name}: {service.State}").ToArray());

            Assert.AreEqual("boot=-1 warnings=True count=7", (await client.LogsAsync(-1, warningsOnly: true, count: 7).WaitAsync(Limit)).Text);

            McpSyncResult sync = await client.SyncFilesAsync(pc, ["Program.cs", "Sub/Widget.cs"]).WaitAsync(Limit);
            Assert.IsTrue(sync.Committed);
            Assert.AreEqual(2, sync.FileCount);
            Assert.AreEqual("Console.WriteLine(\"Hello Melody\");", File.ReadAllText(Path.Combine(machine, "Program.cs")));
            Assert.AreEqual("namespace Sub; public sealed class Widget {}", File.ReadAllText(Path.Combine(machine, "Sub", "Widget.cs")));

            Assert.IsTrue((await client.RebuildAsync(null, false).WaitAsync(Limit)).Succeeded);
            Assert.IsFalse((await client.RebuildAsync("Unknown.Project", true).WaitAsync(Limit)).Succeeded);
            Assert.AreEqual("os-1", (await client.InspectAsync().WaitAsync(Limit)).Generation);
            Assert.IsFalse(run.IsCompleted);

            McpRebuildResult rebuild = await client.RebuildAsync("XenoAtom.Melody.System", true).WaitAsync(Limit);
            Assert.IsTrue(rebuild.Succeeded);
            Assert.AreEqual("os-2", rebuild.Generation);
            Assert.AreEqual(SystemEnd.Restart, await run.WaitAsync(Limit));
            Assert.AreEqual("os-2", host.NextGeneration);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public async Task MachineThatCompilesNothing_RefusesABuild()
    {
        await using var pair = await ConnectedTcpPair.CreateAsync();
        using DevelopmentHost host = Create(pair.ServerStream);
        Task<SystemEnd> run = host.RunAsync();
        await using var client = new McpClient(pair.ClientStream, leaveOpen: true);
        McpRebuildResult rebuild = await client.RebuildAsync(null, true).WaitAsync(Limit);
        Assert.IsFalse(rebuild.Succeeded);
        Assert.Contains("melody.mode=selfhost", rebuild.Output!);
        await EndAsync(host, run);
    }

    [TestMethod]
    public async Task WithoutTheParameter_ThePortStaysClosed()
    {
        using var host = new DevelopmentHost(new DevelopmentHostOptions
        {
            Config = new BootConfig(),
            GenerationId = "os-1",
            ListServices = static _ => throw new InvalidOperationException(),
            ReadLog = static (_, _, _, _) => throw new InvalidOperationException(),
            Update = static (_, _, _) => throw new InvalidOperationException(),
            OpenPort = static () => throw new InvalidOperationException("Nobody may open the port."),
        });
        Task<SystemEnd> run = host.RunAsync();
        Assert.IsFalse(run.IsCompleted);
        await EndAsync(host, run);
    }

    [TestMethod]
    public async Task End_KeepsTheFirstReason()
    {
        using DevelopmentHost host = Create(static () => new ThrowingReadStream());
        host.RequestShutdown(SystemEnd.Restart, "os-2");
        host.RequestShutdown(SystemEnd.PowerOff);
        host.RequestShutdown(SystemEnd.Restart, "os-3");
        Assert.IsTrue(host.ShutdownToken.IsCancellationRequested);
        Assert.AreEqual(SystemEnd.Restart, await host.RunAsync().WaitAsync(Limit));
        Assert.AreEqual("os-2", host.NextGeneration);
    }

    [TestMethod]
    public async Task PcsCanConnectOneAfterTheOther()
    {
        var replies = new List<string>();
        var hasBoth = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The port is at its end while no PC is connected.
        var script = new Queue<Func<byte[]?>>([
            static () => null,
            static () => EncodeFrame("{\"version\":1,\"id\":\"req-1\",\"op\":\"inspect\",\"payload\":{}}"),
            static () => null,
            static () => null,
            static () => EncodeFrame("{\"version\":1,\"id\":\"req-2\",\"op\":\"inspect\",\"payload\":{}}"),
            static () => null,
        ]);
        int openCount = 0;
        using DevelopmentHost host = Create(() =>
        {
            openCount++;
            return new ScriptedReconnectStream(script, json =>
            {
                replies.Add(json);
                if (replies.Count == 2) hasBoth.TrySetResult();
            });
        });
        Task<SystemEnd> run = host.RunAsync();
        await hasBoth.Task.WaitAsync(Limit);
        await EndAsync(host, run);

        Assert.AreEqual(1, openCount);
        Assert.Contains("\"id\":\"req-1\"", replies[0]);
        Assert.Contains("\"ok\":true", replies[0]);
        Assert.Contains("\"id\":\"req-2\"", replies[1]);
        Assert.Contains("\"ok\":true", replies[1]);
    }

    [TestMethod]
    public async Task PortThatFails_IsOpenedAgain()
    {
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int openCount = 0;
        using DevelopmentHost host = Create(() => ++openCount == 1
            ? new ThrowingReadStream()
            : new ScriptedReconnectStream(new Queue<Func<byte[]?>>([static () => EncodeFrame("{\"version\":1,\"id\":\"after-reopen\",\"op\":\"inspect\",\"payload\":{}}")]), json => reply.TrySetResult(json)));
        Task<SystemEnd> run = host.RunAsync();
        Assert.Contains("\"id\":\"after-reopen\"", await reply.Task.WaitAsync(Limit));
        await EndAsync(host, run);
        Assert.AreEqual(2, openCount);
    }

    private static Task<GuestRebuildResult> CompileAsync(string? target, CancellationToken cancellationToken) =>
        Task.FromResult(target is null or SystemCompiler.Target ? new GuestRebuildResult(true, "os-2", 1250, "compiled") : new GuestRebuildResult(false, "os-1", 0, "unknown project"));

    private static DevelopmentHost Create(Stream port, string sourceFolder = "/melody/src", Func<string?, CancellationToken, Task<GuestRebuildResult>>? compile = null, Func<string, string?, CancellationToken, Task<GuestUpdateResult>>? update = null) =>
        Create(() => port, sourceFolder, compile, update);

    private static DevelopmentHost Create(Func<Stream> openPort, string sourceFolder = "/melody/src", Func<string?, CancellationToken, Task<GuestRebuildResult>>? compile = null, Func<string, string?, CancellationToken, Task<GuestUpdateResult>>? update = null) => new(new DevelopmentHostOptions
    {
        Config = BootConfig.Parse("melody.dev_channel=1"),
        GenerationId = "os-1",
        ListServices = static _ => Task.FromResult<ServiceStatus[]>([new("test.clock", "1.0", ServiceState.Ready, DateTimeOffset.UnixEpoch, 42, 0)]),
        ReadLog = static (boot, warningsOnly, count, _) => Task.FromResult($"boot={boot} warnings={warningsOnly} count={count}"),
        Compile = compile,
        Update = update ?? (static (_, _, _) => throw new InvalidOperationException("Nobody asked for an update.")),
        SourceFolder = sourceFolder,
        OpenPort = openPort,
    });

    private static async Task EndAsync(DevelopmentHost host, Task<SystemEnd> run)
    {
        host.RequestShutdown();
        Assert.AreEqual(SystemEnd.Stop, await run.WaitAsync(Limit));
    }

    private static byte[] EncodeFrame(string json)
    {
        byte[] payload = Encoding.UTF8.GetBytes(json);
        byte[] frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)payload.Length);
        payload.CopyTo(frame.AsSpan(4));
        return frame;
    }

    private sealed class ThrowingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("EPIPE simulated");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => throw new IOException("EPIPE simulated");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
    }

    private sealed class ScriptedReconnectStream(Queue<Func<byte[]?>> script, Action<string> onReply) : Stream
    {
        private byte[]? _currentChunk;
        private int _chunkOffset;
        private readonly MemoryStream _writeAccumulator = new();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => 0;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_currentChunk is null || _chunkOffset >= _currentChunk.Length)
            {
                if (script.Count == 0)
                {
                    return ValueTask.FromResult(0);
                }

                _currentChunk = script.Dequeue()();
                _chunkOffset = 0;
                if (_currentChunk is null)
                {
                    return ValueTask.FromResult(0);
                }
            }

            int toCopy = Math.Min(buffer.Length, _currentChunk.Length - _chunkOffset);
            _currentChunk.AsSpan(_chunkOffset, toCopy).CopyTo(buffer.Span);
            _chunkOffset += toCopy;
            return ValueTask.FromResult(toCopy);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            _writeAccumulator.Write(buffer, offset, count);
            byte[] data = _writeAccumulator.ToArray();
            if (data.Length >= 4)
            {
                int frameLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(data);
                if (data.Length >= 4 + frameLen)
                {
                    string json = Encoding.UTF8.GetString(data, 4, frameLen);
                    _writeAccumulator.SetLength(0);
                    if (data.Length > 4 + frameLen)
                    {
                        _writeAccumulator.Write(data, 4 + frameLen, data.Length - 4 - frameLen);
                    }
                    onReply(json);
                }
            }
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
