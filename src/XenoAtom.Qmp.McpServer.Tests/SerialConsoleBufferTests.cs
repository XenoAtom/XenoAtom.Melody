// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;

namespace XenoAtom.Qmp.McpServer.Tests;

[TestClass]
public sealed class SerialConsoleBufferTests
{
    [TestMethod]
    public async Task Utf8_PreservesPartialCharactersAcrossAppendsAndSmallReads()
    {
        await using var buffer = new SerialConsoleBuffer(256);
        byte[] bytes = Encoding.UTF8.GetBytes("😀éZ");
        buffer.Append(bytes.AsSpan(0, 2));
        Assert.AreEqual(0L, buffer.Read().NextCursor);
        buffer.Append(bytes.AsSpan(2));
        for (int size = 1; size < 4; size++)
        {
            var partial = buffer.Read(0, size);
            Assert.AreEqual(string.Empty, partial.Text);
            Assert.AreEqual(0L, partial.NextCursor);
            Assert.IsTrue(partial.HasMore);
        }
        var first = buffer.Read(0, 4);
        Assert.AreEqual("😀", first.Text);
        var second = buffer.Read(first.NextCursor, 2);
        Assert.AreEqual("é", second.Text);
        Assert.AreEqual("Z", buffer.Read(second.NextCursor).Text);
    }

    [TestMethod]
    public async Task Utf8_EvictedCharacterPrefixIsSkippedWithAccurateDropCount()
    {
        await using var buffer = new SerialConsoleBuffer(256);
        buffer.AppendText("😀" + new string('a', 254));
        var result = buffer.Read();
        Assert.AreEqual(new string('a', 254), result.Text);
        Assert.AreEqual(4L, result.Cursor);
        Assert.AreEqual(4L, result.DroppedBytes);
        Assert.AreEqual(258L, result.NextCursor);
        Assert.IsTrue(result.Truncated);
    }

    [TestMethod]
    public async Task WraparoundAndClear_PreserveByteCursor()
    {
        await using var buffer = new SerialConsoleBuffer(256);
        var expected = new List<byte>();
        var random = new Random(42);
        for (int i = 0; i < 100; i++)
        {
            byte[] data = Enumerable.Repeat((byte)('a' + i % 26), random.Next(1, 400)).ToArray();
            expected.AddRange(data);
            buffer.Append(data);
            var result = buffer.Read(0, 256);
            Assert.AreEqual(Encoding.UTF8.GetString(expected.TakeLast(256).ToArray()), result.Text);
            Assert.AreEqual((long)expected.Count, result.NextCursor);
            Assert.AreEqual((long)Math.Max(0, expected.Count - 256), result.DroppedBytes);
        }
        buffer.Clear();
        var empty = buffer.Read();
        Assert.AreEqual((long)expected.Count, empty.NextCursor);
        Assert.AreEqual((long)expected.Count, empty.DroppedBytes);
        buffer.AppendText("tail");
        Assert.AreEqual("tail", buffer.Read(expected.Count).Text);
    }

    [TestMethod]
    public async Task Attach_RejectsUnreadableStream()
    {
        await using var buffer = new SerialConsoleBuffer(256);
        using var stream = new MemoryStream();
        stream.Dispose();
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => buffer.AttachStreamAsync(stream));
    }

    [TestMethod]
    public async Task AttachWaitingForDetach_CannotReattachAfterDispose()
    {
        var stream = new DelayedDisposeStream();
        var buffer = new SerialConsoleBuffer(256);
        await buffer.AttachStreamAsync(stream);
        using var next = new MemoryStream("next"u8.ToArray());
        Task attach = buffer.AttachStreamAsync(next, leaveOpen: true);
        await stream.Disposing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Task dispose = buffer.DisposeAsync().AsTask();
        stream.AllowDispose.TrySetResult();
        await Assert.ThrowsExactlyAsync<ObjectDisposedException>(() => attach);
        await dispose.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsTrue(next.CanRead);
        Assert.IsFalse(buffer.IsConnected);
    }

    private sealed class DelayedDisposeStream : MemoryStream
    {
        public TaskCompletionSource Disposing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowDispose { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask DisposeAsync()
        {
            Disposing.TrySetResult();
            await AllowDispose.Task;
            await base.DisposeAsync();
        }
    }
}
