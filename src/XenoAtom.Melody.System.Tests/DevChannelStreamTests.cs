// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux;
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
    public void FindDevice_ReadsTheNameOfThePort_WithoutUdev()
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

            string? resolved = LinuxDevChannelStream.FindDevice(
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
}
