// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Services.Testing;
using XenoAtom.Melody.Tests;

namespace XenoAtom.Melody.CrashService.Tests;

/// <summary>The socket of the crash service, with the test in the place of the kernel.</summary>
[TestClass]
[DoNotParallelize] // The time is measured.
public sealed class CrashReceiverTests
{
    private const CoreDumpMode Accepted = CoreDumpMode.Kernel | CoreDumpMode.Wait;

    private static readonly Guid s_boot = Guid.NewGuid();
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(20);

    private readonly string _root = Directory.CreateTempSubdirectory("melody-crash-receiver-").FullName;
    private readonly ConcurrentQueue<CrashReport?> _peers = [];
    private readonly (TimeSpan Read, TimeSpan Release, TimeSpan SystemRelease) _timeouts = (CrashReceiver.ReadTimeout, CrashReceiver.ReleaseTimeout, CrashReceiver.SystemReleaseTimeout);

    public required TestContext TestContext { get; init; }

    private CrashMachine Machine => new(s_boot, "gen-1") { PstoreDirectory = Path.Combine(_root, "none"), ReadPeerOverride = _ => _peers.TryDequeue(out CrashReport? report) ? report : throw new LinuxException(LinuxError.InvalidArgument, "test") };

    [TestInitialize]
    public void Initialize()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Needs Linux.");
    }

    [TestCleanup]
    public void Cleanup()
    {
        (CrashReceiver.ReadTimeout, CrashReceiver.ReleaseTimeout, CrashReceiver.SystemReleaseTimeout) = _timeouts;
        Directory.Delete(_root, recursive: true);
    }

    [TestMethod]
    public async Task TheProcessWaits_UntilItsReportIsOnTheDisk()
    {
        var store = new CrashStore(Path.Combine(_root, "reports"));
        using var kernel = new FakeKernel(CoreDumpBuilder.BuildCore(x64: true, memoryBytes: 64 * 1024 * 1024));
        bool? isStored = null;
        OwnedFd connection = OwnedFd.CreateForTesting(kernel.Server.DangerousGetRawFd(), _ =>
        {
            isStored = Directory.GetFiles(Path.Combine(_root, "reports"), "*.txt").Length == 1;
            kernel.Server.Dispose();
            return 0;
        });
        _peers.Enqueue(CreatePeer(7));
        await CreateReceiver(store).Start(connection).WaitAsync(s_timeout);
        Assert.AreEqual(Accepted, kernel.WaitForEnd());
        Assert.IsTrue(isStored);
        Assert.IsLessThan(4 * 1024 * 1024, kernel.Sent, "The service does not read the memory of the process.");

        CrashInfo info = store.Crashes.Value.Single();
        Assert.AreEqual((s_boot, "sample.demo", 7, "SIGSEGV"), (info.Boot, info.Component, info.ProcessId, info.Signal));
        string text = store.ReadReport(info.Id)!;
        StringAssert.Contains(text, "process     dotnet, pid 7, thread 130, uid 910\ncommand     /usr/dotnet/dotnet /demo/Demo.dll\n");
        StringAssert.Contains(text, "threads     2\n");
        StringAssert.Contains(text, "libtest.so+0x3234");
    }

    [TestMethod]
    [DataRow("sample.demo", 800, 2500)]
    [DataRow("melody.system", 2800, 8000)]
    public async Task ADiskThatHangs_DoesNotHoldTheProcess_AndTheReportComesLater(string component, int minimum, int maximum)
    {
        (CrashReceiver.ReleaseTimeout, CrashReceiver.SystemReleaseTimeout) = (TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3));
        var store = new CrashStore(Path.Combine(_root, "reports"));
        using var disk = new ManualResetEventSlim();
        Task writer = Task.Run(() => store.Add(CrashStoreTests.Dump(1), "first", true, () => disk.Wait(s_timeout)));
        using var kernel = new FakeKernel(CoreDumpBuilder.BuildCore(x64: true));
        _peers.Enqueue(CreatePeer(7, component));
        // The writer has the store when its first look at the disk is over.
        while (!Directory.Exists(Path.Combine(_root, "reports")) && !writer.IsCompleted && !await IsBlockedAsync(store)) await Task.Delay(10);
        long start = Stopwatch.GetTimestamp();
        Task receiving = CreateReceiver(store).Start(kernel.Server);
        Assert.AreEqual(Accepted, kernel.WaitForEnd());
        TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
        Assert.IsTrue(kernel.IsReleased);
        Assert.IsFalse(receiving.IsCompleted);
        Assert.IsGreaterThan(TimeSpan.FromMilliseconds(minimum), elapsed);
        Assert.IsLessThan(TimeSpan.FromMilliseconds(maximum), elapsed);
        Assert.IsEmpty(store.Crashes.Value);

        disk.Set();
        await receiving.WaitAsync(s_timeout);
        await writer.WaitAsync(s_timeout);
        Assert.AreEqual(7, store.Crashes.Value[0].ProcessId);
        Assert.IsFalse(store.HasUnsaved);

        static async Task<bool> IsBlockedAsync(CrashStore store)
        {
            Task look = Task.Run(() => store.Synchronize());
            return await Task.WhenAny(look, Task.Delay(200)) != look;
        }
    }

    [TestMethod]
    public async Task ADiskThatIsFull_KeepsTheReportInMemory()
    {
        File.WriteAllText(Path.Combine(_root, "reports"), "not a directory");
        var store = new CrashStore(Path.Combine(_root, "reports"));
        using var kernel = new FakeKernel(CoreDumpBuilder.BuildCore(x64: true));
        _peers.Enqueue(CreatePeer(7));
        await CreateReceiver(store).Start(kernel.Server).WaitAsync(s_timeout);
        kernel.WaitForEnd();
        Assert.IsTrue(kernel.IsReleased);
        Assert.IsTrue(store.HasUnsaved);
        StringAssert.Contains(store.ReadReport(store.Crashes.Value.Single().Id), "libtest.so+0x3234");
    }

    [TestMethod]
    public async Task AComponentThatKeepsCrashing_IsRefused_ExceptForTheOtherPartOfACrash()
    {
        var store = new CrashStore(Path.Combine(_root, "reports"));
        CrashReceiver receiver = CreateReceiver(store);
        for (int i = 1; i <= 6; i++) Assert.AreEqual(i <= 5 ? Accepted : CoreDumpMode.Reject, await ReceiveAsync(i));
        Assert.HasCount(5, store.Crashes.Value);

        store.Add(new CrashRecord(DateTimeOffset.UtcNow, s_boot, "sample.demo", 8, "SIGABRT", CrashParts.Runtime, "System.Exception"), "stacks", false);
        Assert.AreEqual(Accepted, await ReceiveAsync(8));
        Assert.AreEqual(("System.Exception", "SIGSEGV"), (store.Crashes.Value[0].Exception, store.Crashes.Value[0].Signal));

        async Task<CoreDumpMode> ReceiveAsync(int processId)
        {
            using var kernel = new FakeKernel(CoreDumpBuilder.BuildCore(x64: true));
            _peers.Enqueue(CreatePeer(processId));
            await receiver.Start(kernel.Server).WaitAsync(s_timeout);
            return kernel.WaitForEnd();
        }
    }

    [TestMethod]
    [DataRow("killed")]
    [DataRow("request")]
    [DataRow("mark")]
    [DataRow("cut")]
    [DataRow("damaged")]
    public async Task ADumpThatFails_StillGivesAReport(string how)
    {
        byte[] core = CoreDumpBuilder.BuildCore(x64: true);
        var store = new CrashStore(Path.Combine(_root, "reports"));
        using FakeKernel kernel = how switch
        {
            "killed" => new FakeKernel(null),
            "request" => new FakeKernel(core, requestBytes: 8192, keepOpen: true),
            "mark" => new FakeKernel(core, mark: CoreDumpMark.Unsupported),
            "cut" => new FakeKernel(core[..900]),
            _ => new FakeKernel(new byte[10_000]),
        };
        _peers.Enqueue(CreatePeer(7));
        await CreateReceiver(store).Start(kernel.Server).WaitAsync(s_timeout);
        CrashInfo info = store.Crashes.Value.Single();
        Assert.AreEqual(("sample.demo", "SIGSEGV"), (info.Component, info.Signal), "They come from the kernel, and not from the dump.");
        StringAssert.Contains(store.ReadReport(info.Id), "\nincomplete  ");
    }

    [TestMethod]
    public async Task AConnectionThatIsNoCrash_IsClosed()
    {
        var store = new CrashStore(Path.Combine(_root, "reports"));
        CrashReceiver receiver = CreateReceiver(store);
        using (var kernel = new FakeKernel(null))
        {
            _peers.Enqueue(null);
            await receiver.Start(kernel.Server).WaitAsync(s_timeout);
            Assert.IsTrue(kernel.Server.IsClosed);
        }

        // The kernel cannot say who it is.
        using (var kernel = new FakeKernel(null))
        {
            await receiver.Start(kernel.Server).WaitAsync(s_timeout);
            Assert.IsTrue(kernel.Server.IsClosed);
        }

        Assert.IsEmpty(store.Crashes.Value);
    }

    [TestMethod]
    public async Task SlowDumps_BlockNeitherTheClients_NorOtherCrashes()
    {
        CrashReceiver.ReadTimeout = TimeSpan.FromSeconds(4);
        string path = Path.Combine(_root, "test.sock");
        for (int i = 1; i <= 4; i++) _peers.Enqueue(CreatePeer(i, "sample.slow"));
        await using TestMachine machine = await StartAsync(new TestMachineOptions { Descriptors = new Dictionary<string, OwnedFd> { ["coredump-socket"] = Listen(path) } });
        ICrash crash = machine.Open<ICrash>();
        long start = Stopwatch.GetTimestamp();
        FakeKernel[] slow = [.. Enumerable.Range(0, 4).Select(_ => new FakeKernel(CoreDumpBuilder.BuildCore(x64: true)[..700], keepOpen: true, listener: path))];
        try
        {
            while (!_peers.IsEmpty) await Task.Delay(5);
            _peers.Enqueue(CreatePeer(9));
            using (var kernel = new FakeKernel(CoreDumpBuilder.BuildCore(x64: true), listener: path)) Assert.AreEqual(Accepted, kernel.WaitForEnd());
            Assert.AreEqual(9, (await crash.ListAsync()).Single().ProcessId);
            TimeSpan quick = Stopwatch.GetElapsedTime(start);
            Assert.IsFalse(Array.Exists(slow, static kernel => kernel.IsReleased));

            foreach (FakeKernel kernel in slow)
            {
                Assert.AreEqual(Accepted, kernel.WaitForEnd());
                Assert.IsTrue(kernel.IsReleased);
            }

            TestContext.WriteLine($"The quick crash took {quick.TotalMilliseconds:0} ms beside the slow ones, which were released after {Stopwatch.GetElapsedTime(start).TotalMilliseconds:0} ms.");
            CrashInfo[] crashes = await crash.ListAsync();
            Assert.HasCount(5, crashes);
            var text = new StringBuilder();
            await foreach (string part in crash.ReadReportAsync(crashes[0].Id)) text.Append(part);
            StringAssert.Contains(text.ToString(), "time limit");
        }
        finally
        {
            foreach (FakeKernel kernel in slow) kernel.Dispose();
        }
    }

    [TestMethod]
    public async Task AStop_WaitsForTheReportsOfTheProcessesThatWait()
    {
        CrashReceiver.ReadTimeout = TimeSpan.FromSeconds(1);
        string path = Path.Combine(_root, "test.sock"), state = Path.Combine(_root, "state");
        _peers.Enqueue(CreatePeer(1));
        await using TestMachine machine = await StartAsync(new TestMachineOptions { StateDirectory = state, Descriptors = new Dictionary<string, OwnedFd> { ["coredump-socket"] = Listen(path) } });
        using var kernel = new FakeKernel(CoreDumpBuilder.BuildCore(x64: true)[..700], keepOpen: true, listener: path);
        while (!_peers.IsEmpty) await Task.Delay(5);
        await machine.StopAsync();
        Assert.HasCount(1, Directory.GetFiles(state, "*.txt"));
        kernel.WaitForEnd();
        Assert.IsTrue(kernel.IsReleased);
    }

    private Task<TestMachine> StartAsync(TestMachineOptions options) => TestMachine.StartAsync(options, context => new CrashService(context) { Machine = Machine });

    [TestMethod]
    public void AGroup_IsFoundByItsNumber()
    {
        foreach (string group in new[] { "melody/system/sample.demo/nested", "melody/melody.system-0a1b2c3d", "melody-last/melody.log-12", "other/sample.demo", "melody/none" }) Directory.CreateDirectory(Path.Combine(_root, group));
        foreach ((string group, string? component) in new[]
        {
            ("melody/system/sample.demo", "sample.demo"), ("melody/system/sample.demo/nested", "sample.demo"), ("melody/melody.system-0a1b2c3d", "melody.system"), ("melody-last/melody.log-12", "melody.log"),
            ("other/sample.demo", null), ("melody/none", null), ("melody", null), ("melody/system", null),
        })
        {
            LinuxFs(Path.Combine(_root, group), out ulong id);
            Assert.AreEqual(component, CrashMachine.FindComponent(_root, id), group);
        }

        Assert.IsNull(CrashMachine.FindComponent(_root, ulong.MaxValue));

        static void LinuxFs(string path, out ulong id)
        {
            XenoAtom.Melody.Linux.FileSystem.LinuxFs.Statx(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), 0, XenoAtom.Melody.Linux.FileSystem.StatxMask.Ino, out XenoAtom.Melody.Linux.FileSystem.StatxBuffer stat).ThrowIfError();
            id = stat.Inode;
        }
    }

    private static CrashReport CreatePeer(int processId, string component = "sample.demo") => new() { Component = component, Pid = processId, Uid = 910, Signal = 11, SignalCode = 1, Time = DateTimeOffset.UtcNow, GenerationId = "gen-1" };

    private CrashReceiver CreateReceiver(CrashStore store) => new(Machine, store, new CrashRateLimit(), TimeProvider.System);

    private static OwnedFd Listen(string path)
    {
        OwnedFd listener = UnixSocket.Socket(SocketType.Stream | SocketType.CloExec | SocketType.NonBlocking).ThrowIfError();
        using FdLease lease = listener.Borrow();
        UnixSocket.Bind(lease.Fd, Encoding.UTF8.GetBytes(path)).ThrowIfError();
        UnixSocket.Listen(lease.Fd, 16).ThrowIfError();
        return listener;
    }
}
