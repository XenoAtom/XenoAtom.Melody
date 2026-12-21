// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Text;
using XenoAtom.Linux;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Graphics.Vulkan;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class DevChannelStreamTests
{
    [TestMethod]
    public async Task IdleNonBlockingRead_CancelsAndReleasesDescriptor()
    {
        int closed = 0;
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var fd = OwnedFd.CreateForTesting(123, _ => { closed++; return 0; });
        using var stream = new LinuxDevChannelStream(fd, read: (_, _) =>
        {
            attempted.TrySetResult();
            return LinuxError.TryAgain;
        });
        using var cts = new CancellationTokenSource();
        Task<int> read = stream.ReadAsync(new byte[4], cts.Token).AsTask();
        await attempted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        bool canceled = false;
        try { await read.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (OperationCanceledException) { canceled = true; }
        Assert.IsTrue(canceled);
        stream.Dispose();
        Assert.AreEqual(1, closed);
    }

    [TestMethod]
    public async Task NonBlockingWrite_RetriesInterruptsAndBackpressure_AndCompletesAllBytes()
    {
        using var fd = OwnedFd.CreateForTesting(123, _ => 0);
        var written = new List<byte>();
        int calls = 0;
        using var stream = new LinuxDevChannelStream(fd, write: (_, bytes) =>
        {
            calls++;
            if (calls == 1) return LinuxError.Interrupted;
            if (calls == 2) return LinuxError.TryAgain;
            int count = Math.Min(2, bytes.Length);
            written.AddRange(bytes[..count].ToArray());
            return LinuxResult<int>.Success(count);
        });
        await stream.WriteAsync(new byte[] { 1, 2, 3, 4, 5 }).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        await stream.FlushAsync();
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4, 5 }, written);
    }

    [TestMethod]
    public async Task ZeroLengthWriteProgress_FailsInsteadOfSpinning()
    {
        using var fd = OwnedFd.CreateForTesting(123, _ => 0);
        using var stream = new LinuxDevChannelStream(fd, write: (_, _) => LinuxResult<int>.Success(0));
        await Assert.ThrowsExactlyAsync<IOException>(() => stream.WriteAsync(new byte[] { 1 }).AsTask());
    }

    [TestMethod]
    public async Task DevChannelDeviceLoop_HandlesInitialEofAndMultipleHostReconnects()
    {
        var replies = new List<string>();
        var secondReplyReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var script = new Queue<Func<byte[]?>>([
            // Before any host peer attaches to virtio-serial, read() returns EOF (null -> 0 bytes).
            static () => null,
            // Host connection #1 sends an inspect request.
            static () => EncodeFrame("{\"version\":1,\"id\":\"req-1\",\"op\":\"inspect\",\"payload\":{}}"),
            // Host connection #1 disconnects (EOF).
            static () => null,
            // Host connection #2 reconnects and sends a second inspect request.
            static () => EncodeFrame("{\"version\":1,\"id\":\"req-2\",\"op\":\"inspect\",\"payload\":{}}"),
            // Host connection #2 disconnects (EOF).
            static () => null,
        ]);

        var stream = new ScriptedReconnectStream(script, replyJson =>
        {
            replies.Add(replyJson);
            if (replies.Count >= 2)
            {
                secondReplyReceived.TrySetResult();
            }
        });

        int openCount = 0;
        using var readyBuffer = new MemoryStream();
        await using var host = new MelodySystemHost(new MelodySystemHostOptions
        {
            GenerationId = "test-gen-reconnect",
            BootConfig = new BootConfig(MelodyBootMode.Dev, devChannelEnabled: true),
            ReadinessStream = readyBuffer,
            PolicyFilePath = null,
            EnableLinuxInputDevices = false,
            SwapchainOverride = LavapipeDrmSwapchain.CreateHeadlessSoftware(320, 200),
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task loop = host.RunDevChannelDeviceLoopAsync(
            "/dev/vport0p1",
            _ =>
            {
                openCount++;
                return stream;
            },
            TimeSpan.FromMilliseconds(5),
            cts.Token);

        await secondReplyReceived.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cts.Cancel();
        await loop.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.AreEqual(1, openCount);
        Assert.AreEqual(2, replies.Count);
        StringAssert.Contains(replies[0], "\"id\":\"req-1\"");
        StringAssert.Contains(replies[0], "\"ok\":true");
        StringAssert.Contains(replies[1], "\"id\":\"req-2\"");
        StringAssert.Contains(replies[1], "\"ok\":true");
    }

    [TestMethod]
    public async Task DevChannelDeviceLoop_ReopensDeviceAfterTransientIoError()
    {
        var replyReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int openCount = 0;

        using var readyBuffer = new MemoryStream();
        await using var host = new MelodySystemHost(new MelodySystemHostOptions
        {
            GenerationId = "test-gen-reopen",
            BootConfig = new BootConfig(MelodyBootMode.Dev, devChannelEnabled: true),
            ReadinessStream = readyBuffer,
            PolicyFilePath = null,
            EnableLinuxInputDevices = false,
            SwapchainOverride = LavapipeDrmSwapchain.CreateHeadlessSoftware(320, 200),
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task loop = host.RunDevChannelDeviceLoopAsync(
            "/dev/vport0p1",
            _ =>
            {
                int attempt = Interlocked.Increment(ref openCount);
                if (attempt == 1)
                {
                    return new ThrowingReadStream();
                }

                var queue = new Queue<Func<byte[]?>>([
                    static () => EncodeFrame("{\"version\":1,\"id\":\"after-reopen\",\"op\":\"inspect\",\"payload\":{}}"),
                    static () => null,
                ]);
                return new ScriptedReconnectStream(queue, json => replyReceived.TrySetResult(json));
            },
            TimeSpan.FromMilliseconds(5),
            cts.Token);

        string reply = await replyReceived.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cts.Cancel();
        await loop.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.IsGreaterThanOrEqualTo(2, openCount);
        StringAssert.Contains(reply, "\"id\":\"after-reopen\"");
        StringAssert.Contains(reply, "\"ok\":true");
    }

    [TestMethod]
    public void ResolveVirtioSerialDevicePath_FallsBackToSysfsPortNameWithoutUdev()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "melody-vport-test-" + Guid.NewGuid().ToString("N")[..8]);
        string sysClassRoot = Path.Combine(tempRoot, "sys", "class", "virtio-ports");
        string devRoot = Path.Combine(tempRoot, "dev");
        try
        {
            Directory.CreateDirectory(Path.Combine(sysClassRoot, "vport4p1"));
            Directory.CreateDirectory(devRoot);
            File.WriteAllText(Path.Combine(sysClassRoot, "vport4p1", "name"), "org.xenoatom.melody.dev\n");
            string expectedDev = Path.Combine(devRoot, "vport4p1");
            File.WriteAllText(expectedDev, string.Empty);

            string? resolved = MelodySystemHost.ResolveVirtioSerialDevicePath(
                Path.Combine(tempRoot, "dev", "virtio-ports", "org.xenoatom.melody.dev"),
                sysClassRoot,
                devRoot);

            Assert.AreEqual(expectedDev, resolved);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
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
}
