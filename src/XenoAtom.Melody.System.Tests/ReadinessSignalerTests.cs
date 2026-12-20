// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class ReadinessSignalerTests
{
    [TestMethod]
    public void LinuxReadinessPipe_RemainsOwnedUntilTeardown()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
            Assert.Inconclusive("Requires Linux pipe descriptors.");
        var pipe = LinuxIO.Pipe2(PipeFlags.CloExec | PipeFlags.NonBlocking).ThrowIfError("create readiness pipe");
        using var read = pipe.ReadEnd;
        using var write = pipe.WriteEnd;
        using var signaler = new ReadinessSignaler("gen-test", write.Detach());
        Assert.IsTrue(signaler.SignalReady());
        using var lease = read.Borrow();
        byte[] buffer = new byte[128];
        int count = LinuxIO.Read(lease.Fd, buffer).ThrowIfError("read readiness");
        Assert.AreEqual("MELODY_READY:gen-test\n", Encoding.UTF8.GetString(buffer, 0, count));
        Assert.AreEqual(LinuxError.TryAgain, LinuxIO.Read(lease.Fd, buffer).Error);
        signaler.Dispose();
        Assert.AreEqual(0, LinuxIO.Read(lease.Fd, buffer).ThrowIfError("read EOF after teardown"));
    }

    [TestMethod]
    public void FailedWrite_IsNotReadiness_AndIsNotRetried()
    {
        using var stream = new FailingStream();
        using var signaler = new ReadinessSignaler("gen-test", stream);
        Assert.IsFalse(signaler.SignalReady());
        Assert.IsFalse(signaler.HasSignaled);
        Assert.IsFalse(signaler.SignalReady());
        Assert.AreEqual(1, stream.Attempts);
    }

    [TestMethod]
    public async Task ConcurrentSignals_WriteExactlyOneCompleteToken()
    {
        using var stream = new MemoryStream();
        using var signaler = new ReadinessSignaler("gen-test", stream);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => Assert.IsTrue(signaler.SignalReady()))));
        Assert.AreEqual("MELODY_READY:gen-test\n", Encoding.UTF8.GetString(stream.ToArray()));
    }

    [TestMethod]
    public void DisposedSignaler_CannotWrite_AndInvalidIdentityOrStandardFdIsRejected()
    {
        using var stream = new MemoryStream();
        var signaler = new ReadinessSignaler("gen-test", stream);
        signaler.Dispose();
        Assert.ThrowsExactly<ObjectDisposedException>(() => signaler.SignalReady());
        Assert.AreEqual(0L, stream.Length);
        Assert.ThrowsExactly<ArgumentException>(() => new ReadinessSignaler("gen\nother", stream));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new ReadinessSignaler("gen-test", 1));
    }

    private sealed class FailingStream : MemoryStream
    {
        public int Attempts { get; private set; }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Attempts++;
            throw new IOException("Readiness pipe unavailable.");
        }
    }
}
