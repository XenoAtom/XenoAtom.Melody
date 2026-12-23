using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text;
using Stopwatch = System.Diagnostics.Stopwatch;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Linux.Security;

namespace XenoAtom.Melody.Linux.Tests;

/// <summary>
/// Live Linux kernel integration tests exercising real syscalls and <c>libxenoatom_melody_linux.so</c>.
/// Cleanly marked inconclusive/skipped on non-Linux hosts (Windows/macOS).
/// </summary>
[TestClass]
public sealed class LinuxIntegrationTests
{
    [TestMethod]
    public void Linux_Spawn_PreservesLandlockRulesetAcrossTargetCollision()
    {
        RequireLinux();
        var abi = Landlock.ProbeAbiVersion();
        if (abi.IsError) Assert.Inconclusive($"Landlock unavailable: {abi.Error}");
        var access = LandlockAccessFs.ReadFile | LandlockAccessFs.Execute;
        using var ruleset = Landlock.CreateRuleset(new LandlockRulesetAttr { HandledAccessFs = access }, abi.Value).ThrowIfError();
        using var root = LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, "/"u8,
            OpenHow.Create(OpenFlags.Path | OpenFlags.Directory | OpenFlags.CloExec)).ThrowIfError();
        using var memory = MemFd.Create("landlock-collision"u8).ThrowIfError();
        using var rulesLease = ruleset.Borrow();
        using var rootLease = root.Borrow();
        using var memoryLease = memory.Borrow();
        Landlock.AddPathBeneathRule(rulesLease.Fd, rootLease.Fd, access).ThrowIfError();
        using var child = LinuxSpawn.Spawn(new SpawnOptions
        {
            ExecutablePath = "/bin/true",
            Arguments = ["/bin/true"],
            LandlockRulesetFd = rulesLease.Fd,
            FdMappings = [new(memoryLease.Fd, rulesLease.RawFd)],
        });
        Assert.IsTrue(child.IsSuccess, $"{child.FailedStage}: {child.Error}");
        using var pid = child.PidFd!.Borrow();
        Assert.AreEqual(0, PidFd.WaitId(pid.Fd).ThrowIfError().Status);
    }

    [TestMethod]
    public void Linux_Netlink_ReceiveWorksWithOrWithoutBufferPrivilege()
    {
        RequireLinux();
        using var receiver = NetlinkSocket.Create(NetlinkProtocol.KObjectUevent).ThrowIfError();
        using var lease = receiver.Borrow();
        LinuxResult resize = NetlinkSocket.SetReceiveBufferSize(lease.Fd, 8 * 1024 * 1024);
        Assert.IsTrue(resize.IsSuccess || resize.Error == LinuxError.OperationNotPermitted);
        Assert.AreEqual(LinuxError.TryAgain, NetlinkSocket.Receive(lease.Fd, stackalloc byte[16], out _).Error);
    }

    [TestMethod]
    public unsafe void Linux_Netlink_AFullQueueIsReportedOnceThenReadUntilEmpty()
    {
        RequireLinux();
        const uint group = 1;
        var userSock = (NetlinkProtocol)2; // NETLINK_USERSOCK: multicast messages between processes, with the same queues as uevents.
        var created = NetlinkSocket.Create(userSock, group);
        if (created.Error == LinuxError.OperationNotPermitted) Assert.Inconclusive("Requires CAP_NET_ADMIN.");
        using var receiver = created.ThrowIfError();
        using var sender = NetlinkSocket.Create(userSock).ThrowIfError();
        using var receiverLease = receiver.Borrow();
        using var senderLease = sender.Borrow();
        int receiverFd = receiverLease.RawFd;
        int senderFd = senderLease.RawFd;
        byte[] buffer = new byte[1024];
        byte[] message = new byte[2048];

        Assert.AreEqual(LinuxError.TryAgain, Receive().Error);

        NetlinkSocket.SetReceiveBufferSize(receiverLease.Fd, 64 * 1024).ThrowIfError();
        int smallCount = Overrun();
        NetlinkSocket.SetReceiveBufferSize(receiverLease.Fd, 1024 * 1024).ThrowIfError();
        Assert.IsTrue(Overrun() > 4 * smallCount);

        // Only one large packet fits. Peeking at the truncated packet leaves it queued.
        NetlinkSocket.SetReceiveBufferSize(receiverLease.Fd, 1024).ThrowIfError();
        Send(2048);
        Send(2048);
        Assert.AreEqual(LinuxError.NoBufferSpace, Receive().Error);
        Assert.AreEqual(LinuxError.MessageTooLong, NetlinkSocket.Receive(receiverLease.Fd, buffer, out var from, MsgFlags.Peek).Error);
        Assert.AreNotEqual(0u, from.Pid);
        Assert.AreEqual(LinuxError.MessageTooLong, NetlinkSocket.Receive(receiverLease.Fd, buffer, out var truncated).Error);
        Assert.AreEqual(from.Pid, truncated.Pid);

        // The last dequeue cleared congestion. A new broadcast can arrive before we see EAGAIN.
        Send(16);
        Assert.AreEqual(16, Receive().ThrowIfError());

        LinuxResult<int> Receive() => NetlinkSocket.Receive(new BorrowedFd(receiverFd), buffer, out _);

        int Overrun()
        {
            for (int i = 0; i < 20_000; i++) Send(512);
            Assert.AreEqual(LinuxError.NoBufferSpace, Receive().Error);

            // Until the queue was read empty, what is sent is lost without another error.
            Assert.AreEqual(512, Receive().ThrowIfError());
            Send(16);
            int count = 1;
            LinuxResult<int> received;
            while ((received = Receive()).IsSuccess)
            {
                Assert.AreEqual(512, received.Value);
                count++;
            }

            Assert.AreEqual(LinuxError.TryAgain, received.Error);
            Send(16);
            Assert.AreEqual(16, Receive().ThrowIfError());
            return count;
        }

        void Send(int length)
        {
            var destination = new SockAddrNl { Family = (ushort)SocketDomain.Netlink, Groups = group };
            fixed (byte* data = message)
            {
                nint raw = LinuxSyscall.Syscall6(LinuxSyscallId.SendTo, senderFd, (nint)data, length, 0, (nint)(&destination), sizeof(SockAddrNl));

                // The message is also sent to port 0, the kernel, which does not listen to this protocol.
                Assert.IsTrue(LinuxError.TryGetError(raw, out var error) && error == LinuxError.ConnectionRefused, $"{raw}");
            }
        }
    }

    [TestMethod]
    public void Linux_FsConfig_EmptyStringIsNotANullPointer()
    {
        RequireLinux();
        // A positive invalid fsFd keeps this non-mutating (negative fds are rejected
        // even before value validation). A valid empty C string reaches
        // fd lookup (EBADF), whereas a null SetString value is rejected as EINVAL.
        Assert.AreEqual(LinuxError.BadFileDescriptor,
            LinuxFs.FsConfig(new BorrowedFd(int.MaxValue), FsConfigCommand.SetString, "key"u8, []).Error);
    }

    [TestMethod]
    public unsafe void Linux_IoUring_RegisteredResourcesRemainValidUntilCompletion()
    {
        RequireLinux();
        var created = IoUring.TryCreate(8);
        if (created.IsError) Assert.Inconclusive($"io_uring unavailable: {created.Error}");
        using var ring = created.Value;
        using var memory = MemFd.Create("registered-files"u8).ThrowIfError();
        using var pin = memory.Pin();
        LinuxIO.Write(pin.Fd, "hello"u8).ThrowIfError();
        nint buffer = (nint)System.Runtime.InteropServices.NativeMemory.Alloc(4096);
        bool pending = false;
        bool buffersRegistered = false;
        try
        {
            ring.RegisterBuffers([new IoVec { Base = buffer, Length = 4096 }]).ThrowIfError();
            buffersRegistered = true;
            ring.RegisterFiles([pin.RawFd]).ThrowIfError();
            memory.Dispose();
            pin.Dispose(); // The kernel's fixed file table now holds the only FD reference.
            Assert.IsTrue(ring.TryQueueSqe(new IoUringSqe
            {
                Opcode = IoUringOpcode.ReadFixed,
                Flags = IoUringSqeFlags.FixedFile,
                Fd = 0,
                Addr = (ulong)buffer,
                Len = 5,
                UserData = 99,
            }));
            pending = true;
            ring.SubmitAndWait(1).ThrowIfError();
            Assert.IsTrue(ring.TryDequeueCompletion(out var cqe));
            pending = false;
            Assert.AreEqual(5, cqe.Res);
            Assert.IsTrue(new ReadOnlySpan<byte>((void*)buffer, 5).SequenceEqual("hello"u8));
            ring.UnregisterBuffers().ThrowIfError();
            buffersRegistered = false;
            ring.UnregisterFiles().ThrowIfError();
        }
        finally
        {
            // On test failure, never free a buffer the kernel might still be using.
            // Process teardown will reclaim it; ring close alone is not a completion barrier.
            if (!pending && !buffersRegistered) System.Runtime.InteropServices.NativeMemory.Free((void*)buffer);
        }
    }

    [TestMethod]
    public void Linux_IoUring_SqPollUsesWakeupAndCompletionOrdering()
    {
        RequireLinux();
        var created = IoUring.TryCreate(8, IoUringSetupFlags.SqPoll);
        if (created.IsError) Assert.Inconclusive($"SQPOLL unavailable: {created.Error}");
        using var ring = created.Value;
        Assert.IsTrue(ring.TryQueueNop(123));
        ring.SubmitAndWait(1).ThrowIfError();
        Assert.IsTrue(ring.TryDequeueCompletion(out var completion));
        Assert.AreEqual(123UL, completion.UserData);
    }

    [TestMethod]
    public void Linux_UnixSocket_TellsItsTypeAndRefusesDescriptors()
    {
        RequireLinux();
        var (first, second) = UnixSocket.SocketPair().ThrowIfError();
        using var a = first;
        using var b = second;
        using var memory = MemFd.Create("pass-rights"u8).ThrowIfError();
        using var aLease = a.Borrow();
        using var bLease = b.Borrow();
        using var memoryLease = memory.Borrow();
        Assert.AreEqual(SocketType.SeqPacket, UnixSocket.GetSocketType(aLease.Fd).ThrowIfError());
        Assert.AreEqual(LinuxError.NotASocket, UnixSocket.GetSocketType(memoryLease.Fd).Error);
        Assert.AreEqual(SocketDomain.Unix, UnixSocket.GetSocketDomain(aLease.Fd).ThrowIfError());
        Assert.AreEqual(LinuxError.NotASocket, UnixSocket.GetSocketDomain(memoryLease.Fd).Error);

        LinuxResult refuse = UnixSocket.SetPassRights(bLease.Fd, isAllowed: false);
        if (refuse.IsError && refuse.Error == LinuxError.ProtocolNotAvailable) Assert.Inconclusive("Needs Linux 6.16.");
        refuse.ThrowIfError();
        Assert.AreEqual(LinuxError.OperationNotPermitted, UnixSocket.SendMsg(aLease.Fd, "test"u8, [memoryLease.Fd]).Error);
        UnixSocket.SendMsg(aLease.Fd, "test"u8).ThrowIfError();

        UnixSocket.SetPassRights(bLease.Fd, isAllowed: true).ThrowIfError();
        UnixSocket.SendMsg(aLease.Fd, "test"u8, [memoryLease.Fd]).ThrowIfError();
    }

    [TestMethod]
    public void Linux_UnixSocket_PeeksAtPacketsAndRemovesThemLater()
    {
        RequireLinux();
        var (first, second) = UnixSocket.SocketPair().ThrowIfError();
        using var a = first;
        using var b = second;
        using var memory = MemFd.Create("peek"u8).ThrowIfError();
        using var aLease = a.Borrow();
        using var bLease = b.Borrow();
        using var memoryLease = memory.Borrow();
        using var copy = new OwnedFd((int)LinuxIO.Fcntl(bLease.Fd, FcntlCommand.DupFdCloExec).ThrowIfError());
        using var copyLease = copy.Borrow();
        var receiver = bLease.Fd;
        Span<byte> buffer = stackalloc byte[4];

        Assert.AreEqual(UnixSocket.GetCookie(receiver).ThrowIfError(), UnixSocket.GetCookie(copyLease.Fd).ThrowIfError());
        Assert.AreNotEqual(UnixSocket.GetCookie(receiver).ThrowIfError(), UnixSocket.GetCookie(aLease.Fd).ThrowIfError());

        UnixSocket.SetPeekOffset(receiver, 0).ThrowIfError();
        Assert.AreEqual(LinuxError.TryAgain, UnixSocket.PeekPacket(receiver, buffer).Error);
        UnixSocket.SendMsg(aLease.Fd, "one"u8).ThrowIfError();
        UnixSocket.SendMsg(aLease.Fd, "a long one"u8, [memoryLease.Fd]).ThrowIfError();
        UnixSocket.SendMsg(aLease.Fd, []).ThrowIfError();
        UnixSocket.SendMsg(aLease.Fd, "four"u8).ThrowIfError();

        Assert.AreEqual(3, UnixSocket.PeekPacket(receiver, buffer).ThrowIfError());
        Assert.IsTrue(buffer[..3].SequenceEqual("one"u8));
        Assert.AreEqual(10, UnixSocket.PeekPacket(receiver, buffer).ThrowIfError());
        Assert.IsTrue(buffer.SequenceEqual("a lo"u8));
        UnixSocket.SetPeekOffset(receiver, 3 + 10).ThrowIfError();
        Assert.AreEqual(0, UnixSocket.PeekPacket(receiver, buffer).ThrowIfError());
        Assert.AreEqual(4, UnixSocket.PeekPacket(copyLease.Fd, buffer).ThrowIfError(), "The copy goes on where the socket is.");
        Assert.IsTrue(buffer.SequenceEqual("four"u8));
        Assert.AreEqual(LinuxError.TryAgain, UnixSocket.PeekPacket(receiver, buffer).Error);
        Assert.AreEqual(3 + 10 + 4, UnixSocket.GetWaitingBytes(copyLease.Fd).ThrowIfError());

        // A packet that comes later is still found, before and after the first ones are removed.
        UnixSocket.SendMsg(aLease.Fd, "five"u8).ThrowIfError();
        foreach (int length in new[] { 3, 10 }) Assert.AreEqual(length, UnixSocket.RemovePacket(receiver).ThrowIfError());
        Assert.AreEqual(4, UnixSocket.PeekPacket(receiver, buffer).ThrowIfError());
        Assert.IsTrue(buffer.SequenceEqual("five"u8));
        foreach (int length in new[] { 0, 4 }) Assert.AreEqual(length, UnixSocket.RemovePacket(receiver).ThrowIfError());

        // Another reader begins again with what was not removed.
        UnixSocket.SetPeekOffset(copyLease.Fd, 0).ThrowIfError();
        Assert.AreEqual(4, UnixSocket.PeekPacket(copyLease.Fd, buffer).ThrowIfError());
        Assert.IsTrue(buffer.SequenceEqual("five"u8));
        UnixSocket.Shutdown(aLease.Fd, ShutdownHow.ReadWrite).ThrowIfError();
        Assert.AreEqual(0, UnixSocket.PeekPacket(receiver, buffer).ThrowIfError());
        Assert.AreEqual(4, UnixSocket.RemovePacket(receiver).ThrowIfError());
        Assert.AreEqual(0, UnixSocket.RemovePacket(receiver).ThrowIfError());
        Assert.AreEqual(0, UnixSocket.GetWaitingBytes(receiver).ThrowIfError());
    }

    /// <summary>The other side sends its last packet and closes while this one asks for it. In some of these rounds, the kernel reports the end before the packet.</summary>
    [TestMethod]
    [DataRow(false, DisplayName = "Receive")]
    [DataRow(true, DisplayName = "Peek")]
    public void Linux_UnixSocket_ReportsTheEndAfterTheLastPacket(bool isPeek)
    {
        RequireLinux();
        if (Environment.ProcessorCount == 1) Assert.Inconclusive("Needs two processors.");
        OwnedFd? other = null;
        int asked = 0, closed = 0;
        var sender = new Thread(() =>
        {
            for (int round = 1; ; round++)
            {
                int now;
                while ((now = Volatile.Read(ref asked)) == round - 1) Thread.SpinWait(1);
                if (now < 0) return;
                for (int i = 0; i < round % 97; i++) Thread.SpinWait(1);
                using (FdLease lease = other!.Borrow()) _ = UnixSocket.SendMsg(lease.Fd, "reason"u8);
                other.Dispose();
                Volatile.Write(ref closed, round);
            }
        }) { IsBackground = true };
        sender.Start();

        int rounds = 0, lost = 0;
        Span<byte> buffer = stackalloc byte[16];
        for (long start = Stopwatch.GetTimestamp(); Stopwatch.GetElapsedTime(start) < TimeSpan.FromMilliseconds(500);)
        {
            (OwnedFd one, other) = UnixSocket.SocketPair().ThrowIfError();
            using (one)
            using (FdLease lease = one.Borrow())
            {
                Volatile.Write(ref asked, ++rounds);
                LinuxResult<int> result;
                do result = isPeek ? UnixSocket.PeekPacket(lease.Fd, buffer) : Receive(lease.Fd, buffer);
                while (result.Error == LinuxError.TryAgain);
                if (result.ThrowIfError() == 0) lost++;
                while (Volatile.Read(ref closed) != rounds) Thread.SpinWait(1);
            }
        }
        Volatile.Write(ref asked, -1);
        sender.Join();
        Assert.AreEqual(0, lost, $"{lost} of {rounds} packets are lost.");

        static LinuxResult<int> Receive(BorrowedFd socket, Span<byte> buffer)
        {
            LinuxResult<UnixRecvResult> result = UnixSocket.ReceivePacket(socket, buffer);
            return result.IsError ? result.Error : LinuxResult<int>.Success(result.Value.BytesReceived);
        }
    }

    [TestMethod]
    public void Linux_RecvMsg_TruncationAndCapacityRejectionCloseEveryReceivedFd()
    {
        RequireLinux();
        var (first, second) = UnixSocket.SocketPair().ThrowIfError();
        using var a = first;
        using var b = second;
        using var memory = MemFd.Create("receive-cleanup"u8).ThrowIfError();
        using var aLease = a.Borrow();
        using var bLease = b.Borrow();
        using var memoryLease = memory.Borrow();

        foreach (var (capacity, payloadSize) in new[] { (1, 4), (0, 4), (2, 1) })
        {
            UnixSocket.SendMsg(aLease.Fd, "test"u8, [memoryLease.Fd, memoryLease.Fd]).ThrowIfError();
            var received = UnixSocket.RecvMsg(bLease.Fd, new byte[payloadSize], capacity);
            Assert.IsTrue(received.IsError);
            Assert.IsTrue(SpinWait.SpinUntil(static () => CountDescriptors() == 1, TimeSpan.FromSeconds(30)), "The thread pool closes them.");
        }

        UnixSocket.SendMsg(aLease.Fd, "test"u8, [memoryLease.Fd]).ThrowIfError();
        using var success = UnixSocket.RecvMsg(bLease.Fd, new byte[4], 1).ThrowIfError();
        using var receivedLease = success.ReceivedFds[0].Borrow();
        Assert.AreEqual((nint)1, LinuxIO.Fcntl(receivedLease.Fd, FcntlCommand.GetFd).ThrowIfError() & 1);
        Assert.AreEqual(2, CountDescriptors());

        // Only those of the file that is sent. The test runner has others, which come and go.
        static int CountDescriptors() => Directory.GetFileSystemEntries("/proc/self/fd").Count(static path => new FileInfo(path).LinkTarget?.StartsWith("/memfd:receive-cleanup", StringComparison.Ordinal) == true);
    }

    [TestMethod]
    public void Linux_IoUring_RetriesPublishedEntriesAfterShortSubmission()
    {
        RequireLinux();
        var created = IoUring.TryCreate(8);
        if (created.IsError) Assert.Inconclusive($"io_uring unavailable: {created.Error}");
        using var ring = created.Value;
        Assert.IsTrue(ring.TryQueueNop(1));
        Assert.IsTrue(ring.TryQueueSqe(new IoUringSqe { Opcode = (IoUringOpcode)255, Fd = -1, UserData = 2 }));
        Assert.IsTrue(ring.TryQueueNop(3));
        int submitted = ring.SubmitAndWait().ThrowIfError();
        Assert.AreEqual(2, submitted);
        Assert.AreEqual(1, ring.SubmitAndWait().ThrowIfError());
        Span<IoUringCqe> completions = stackalloc IoUringCqe[3];
        Assert.AreEqual(3, ring.DequeueCompletions(completions));
        Assert.AreEqual(3UL, completions[2].UserData);
    }

    [TestMethod]
    public void Linux_IoUring_FlushesOverflowWithoutNewSubmissions()
    {
        RequireLinux();
        var created = IoUring.TryCreate(2);
        if (created.IsError) Assert.Inconclusive($"io_uring unavailable: {created.Error}");
        using var ring = created.Value;
        if ((ring.Features & IoUringFeatures.NoDrop) == 0) Assert.Inconclusive("Kernel lacks IORING_FEAT_NODROP.");
        int total = (int)ring.CompletionQueueEntries + 2;
        for (int i = 0; i < total; i++)
        {
            Assert.IsTrue(ring.TryQueueNop((ulong)i));
            ring.SubmitAndWait().ThrowIfError();
        }
        Assert.IsTrue(ring.HasCompletionOverflow);
        var completions = new IoUringCqe[total];
        int received = ring.DequeueCompletions(completions);
        ring.SubmitAndWait().ThrowIfError();
        received += ring.DequeueCompletions(completions.AsSpan(received));
        Assert.AreEqual(total, received);
    }

    [TestMethod]
    public void Linux_MemoryMapping_DisposalInvalidatesViews()
    {
        RequireLinux();
        var mapping = LinuxIO.MapOwned((nuint)LinuxRuntimeInfo.PageSize,
            MemoryProtection.Read | MemoryProtection.Write,
            MemoryMapFlags.Private | MemoryMapFlags.Anonymous, BorrowedFd.Invalid).ThrowIfError();
        Assert.IsTrue(mapping.IsMapped);
        mapping.AsSpan()[0] = 42;
        Assert.AreEqual((byte)42, mapping.AsSpan()[0]);
        mapping.Dispose();
        mapping.Dispose();
        Assert.IsFalse(mapping.IsMapped);
        Assert.ThrowsExactly<ObjectDisposedException>(() => mapping.AsSpan());
    }

    private static void RequireLinux()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget)
        {
            Assert.Inconclusive("Skipped on non-Linux host; run on 64-bit Linux (x86_64 or aarch64) with libxenoatom_melody_linux.so.");
        }
    }

    [TestMethod]
    public void Linux_LibraryWithAnotherInterface_IsRefusedWithAdvice()
    {
        RequireLinux();

        // Another copy of the assembly, because this process has loaded the right library already.
        var context = new AssemblyLoadContext("other library", isCollectible: true);
        try
        {
            Type syscalls = context.LoadFromAssemblyPath(typeof(LinuxSyscall).Assembly.Location).GetType(typeof(LinuxSyscall).FullName!)!;
            string library = Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "libSystem.Native.so");
            syscalls.GetMethod(nameof(LinuxSyscall.SetNativeLibraryPath))!.Invoke(null, [library]);
            var getVersion = syscalls.GetMethod(nameof(LinuxSyscall.GetAbiVersion))!.CreateDelegate<Func<uint>>();
            DllNotFoundException exception = Assert.ThrowsExactly<DllNotFoundException>(() => getVersion());
            StringAssert.Contains(exception.Message, $"'{library}' has no interface, and XenoAtom.Melody.Linux needs version {LinuxSyscall.ExpectedAbiVersion}.");
        }
        finally { context.Unload(); }
    }

    [TestMethod]
    public void Linux_KernelFeatureProbe_AndBasicProcessSyscalls()
    {
        RequireLinux();

        Assert.AreEqual(LinuxSyscall.ExpectedAbiVersion, LinuxSyscall.GetAbiVersion());
        Assert.AreEqual(Environment.ProcessId, LinuxProcess.GetPid());

        var uts = LinuxProcess.Uname().ThrowIfError("uname");
        Assert.AreEqual("Linux", uts.SysName);
        Assert.IsFalse(string.IsNullOrEmpty(uts.Release));

        // The same name again, so that nothing on this machine changes.
        LinuxResult named = LinuxProcess.SetHostName(Encoding.UTF8.GetBytes(uts.NodeName));
        Assert.AreEqual(Environment.IsPrivilegedProcess ? LinuxError.None : LinuxError.OperationNotPermitted, named.Error);
        Assert.AreEqual(uts.NodeName, LinuxProcess.Uname().ThrowIfError("uname").NodeName);

        var info = LinuxProcess.SysInfo().ThrowIfError("sysinfo");
        Assert.IsGreaterThan(0UL, info.TotalRam);

        Span<byte> rand = stackalloc byte[32];
        int got = LinuxProcess.GetRandom(rand).ThrowIfError("getrandom");
        Assert.AreEqual(32, got);

        var features = KernelFeatureProbe.Probe();
        Assert.IsTrue(features.OpenAt2Supported);
        Assert.IsTrue(features.Clone3Supported);
        Assert.IsTrue(features.PidFdSupported);
    }

    [TestMethod]
    public void Linux_Spawn_JoinsTheMountNamespaceBeforeItResolvesPaths()
    {
        RequireLinux();
        string root = Directory.CreateTempSubdirectory("xenoatom-view-").FullName;
        try
        {
            Directory.CreateDirectory(root + "/work");
            var created = LinuxFs.OpenTree(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(root), OpenTreeFlags.Namespace | OpenTreeFlags.CloExec);
            bool supported = KernelFeatureProbe.Probe().OpenTreeNamespaceSupported;
            Assert.AreEqual(!supported, created.Error == LinuxError.InvalidArgument, created.Error.ToString());
            if (created.IsError) Assert.Inconclusive($"OPEN_TREE_NAMESPACE requires Linux 7.0 and CAP_SYS_ADMIN: {created.Error}");
            using OwnedFd view = created.Value;
            using FdPin pin = view.Pin();
            Assert.AreEqual((SpawnStage.Exec, LinuxError.NoSuchFileOrDirectory), Spawn("/work"));
            Assert.AreEqual((SpawnStage.Chdir, LinuxError.NoSuchFileOrDirectory), Spawn(root));

            (SpawnStage, LinuxError) Spawn(string workingDirectory)
            {
                using var child = LinuxSpawn.Spawn(new SpawnOptions
                {
                    ExecutablePath = "/bin/true", Arguments = ["/bin/true"], MountNamespaceFd = pin.Fd, WorkingDirectory = workingDirectory,
                });
                return (child.FailedStage, child.Error);
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    public void Linux_Spawn_StartsInTheWorkingDirectory()
    {
        RequireLinux();
        string root = Directory.CreateTempSubdirectory("xenoatom-cwd-").FullName;
        try
        {
            using var child = LinuxSpawn.Spawn(new SpawnOptions
            {
                ExecutablePath = "/bin/sh", Arguments = ["/bin/sh", "-c", "echo > started"], WorkingDirectory = root,
            });
            Assert.IsTrue(child.IsSuccess, $"{child.FailedStage}: {child.Error}");
            using var pid = child.PidFd!.Borrow();
            PidFd.WaitId(pid.Fd).ThrowIfError();
            Assert.IsTrue(File.Exists(root + "/started"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [TestMethod]
    [DataRow(1UL << (int)LinuxCapability.SysTime, new uint[] { 27, 98 }, "0000000002000000", "27 98")]
    [DataRow(1UL << (int)LinuxCapability.CheckpointRestore | 1UL << (int)LinuxCapability.Chown, new uint[] { 97 }, "0000010000000001", "97")]
    [DataRow(0UL, new uint[0], "0000000000000000", "")]
    public void Linux_Spawn_GivesAUserExactlyTheCapabilitiesAndTheGroups(ulong capabilities, uint[] groups, string expectedSet, string expectedGroups)
    {
        RequireLinux();
        if (LinuxProcess.GetEuid() != 0) Assert.Inconclusive("Requires root.");
        using OwnedFd output = MemFd.Create("status"u8).ThrowIfError();
        using FdLease outputLease = output.Borrow();
        // The shell starts another program, which must have the same capabilities.
        using var child = LinuxSpawn.Spawn(new SpawnOptions
        {
            ExecutablePath = "/bin/sh", Arguments = ["/bin/sh", "-c", "cat /proc/self/status; exit 0"], Environment = ["PATH=/usr/bin:/bin"],
            Flags = SpawnFlags.CloseOtherFds | SpawnFlags.SetNoNewPrivs | SpawnFlags.ResetSignals | SpawnFlags.SetUidGid | SpawnFlags.DropCapabilities | SpawnFlags.DropSupplementaryGroups,
            Uid = 900, Gid = 900, KeepCapabilitiesMask = capabilities, SupplementaryGroups = groups, FdMappings = [new(outputLease.Fd, 1)],
        });
        Assert.IsTrue(child.IsSuccess, $"{child.FailedStage}: {child.Error}");
        using var pid = child.PidFd!.Borrow();
        Assert.AreEqual(0, PidFd.WaitId(pid.Fd).ThrowIfError().Status);

        Dictionary<string, string> status = File.ReadLines($"/proc/self/fd/{outputLease.RawFd}").Select(static line => line.Split(':', 2)).ToDictionary(static pair => pair[0], static pair => pair[1].Trim());
        Assert.AreEqual("900\t900\t900\t900", status["Uid"]);
        Assert.AreEqual("900\t900\t900\t900", status["Gid"]);
        Assert.AreEqual(expectedGroups, status["Groups"]);
        foreach (string set in new[] { "CapEff", "CapPrm", "CapInh", "CapBnd", "CapAmb" }) Assert.AreEqual(expectedSet, status[set], set);
    }

    [TestMethod]
    public void Linux_Spawn_FailsWithoutTheRequestedCapability()
    {
        RequireLinux();
        if (LinuxProcess.GetEuid() != 0) Assert.Inconclusive("Requires root.");
        using var child = LinuxSpawn.Spawn(new SpawnOptions
        {
            ExecutablePath = "/bin/true", Arguments = ["/bin/true"],
            Flags = SpawnFlags.SetUidGid | SpawnFlags.DropCapabilities, Uid = 900, Gid = 900,
            KeepCapabilitiesMask = CapabilitySet.Bit(LinuxCapability.SysTime) | 1UL << 63, // No kernel has 63.
        });
        Assert.AreEqual((SpawnStage.Capabilities, LinuxError.OperationNotPermitted), (child.FailedStage, child.Error));
    }

    [TestMethod]
    public void Linux_Pipe2_MemFd_Seals_AndEpollRoundTrip()
    {
        RequireLinux();

        var (rEnd, wEnd) = LinuxIO.Pipe2(PipeFlags.CloExec | PipeFlags.NonBlocking).ThrowIfError("pipe2");
        using (rEnd)
        using (wEnd)
        {
            using var rLease = rEnd.Borrow();
            using var wLease = wEnd.Borrow();
            Assert.AreEqual(5, LinuxIO.Write(wLease.Fd, "hello"u8).ThrowIfError("write"));

            Span<byte> buf = stackalloc byte[16];
            int n = LinuxIO.Read(rLease.Fd, buf).ThrowIfError("read");
            Assert.AreEqual("hello", Encoding.UTF8.GetString(buf.Slice(0, n)));
        }

        using var memfd = MemFd.Create("melody-test"u8, MemFdFlags.CloExec | MemFdFlags.AllowSealing).ThrowIfError("memfd_create");
        using (var lease = memfd.Borrow())
        {
            LinuxIO.Ftruncate(lease.Fd, LinuxRuntimeInfo.PageSize).ThrowIfError("ftruncate");
            MemFd.AddSeals(lease.Fd, FileSeals.Shrink | FileSeals.Grow).ThrowIfError("F_ADD_SEALS");
            var seals = MemFd.GetSeals(lease.Fd).ThrowIfError("F_GET_SEALS");
            Assert.IsTrue((seals & (FileSeals.Shrink | FileSeals.Grow)) == (FileSeals.Shrink | FileSeals.Grow));
            LinuxFs.DropCache(lease.Fd).ThrowIfError("fadvise64");
            Assert.AreEqual(LinuxError.BadFileDescriptor, LinuxFs.DropCache(BorrowedFd.Invalid).Error);
        }

        using var epoll = Epoll.Create().ThrowIfError("epoll_create1");
        using var evfd = EventFd.Create(1, EventFdFlags.CloExec | EventFdFlags.NonBlocking).ThrowIfError("eventfd2");
        using (var epLease = epoll.Borrow())
        using (var evLease = evfd.Borrow())
        {
            Epoll.Add(epLease.Fd, evLease.Fd, EpollEvents.In, 0x1234UL).ThrowIfError("epoll_ctl");
            Span<EpollEvent> events = stackalloc EpollEvent[4];
            int ready = Epoll.Wait(epLease.Fd, events, KernelTimespec.FromTimeSpan(TimeSpan.FromSeconds(1))).ThrowIfError("epoll_pwait2");
            Assert.AreEqual(1, ready);
            Assert.AreEqual(0x1234UL, events[0].Data);
            Assert.AreEqual(1UL, EventFd.Read(evLease.Fd).ThrowIfError("eventfd read"));
        }
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(200)]
    public void Linux_EpollWait_ReportsManyEventsWithoutAnAllocation(int count)
    {
        RequireLinux();

        using var epoll = Epoll.Create().ThrowIfError("epoll_create1");
        using var epLease = epoll.Borrow();
        var descriptors = new List<OwnedFd>();
        try
        {
            const ulong High = 0xFEDC_BA98_0000_0000UL;
            for (int i = 0; i < count; i++)
            {
                descriptors.Add(EventFd.Create(1, EventFdFlags.CloExec | EventFdFlags.NonBlocking).ThrowIfError("eventfd2"));
                using var lease = descriptors[i].Borrow();
                Epoll.Add(epLease.Fd, lease.Fd, EpollEvents.In, High | (uint)i).ThrowIfError("epoll_ctl");
            }

            // One entry more than there are events. What lies behind the events stays as it is.
            var events = new EpollEvent[count + 1];
            events[count] = new EpollEvent(EpollEvents.Hup, 42);
            Epoll.Wait(epLease.Fd, events, default(KernelTimespec)).ThrowIfError("epoll_pwait2");
            long before = GC.GetAllocatedBytesForCurrentThread();
            int ready = Epoll.Wait(epLease.Fd, events, default(KernelTimespec)).ThrowIfError("epoll_pwait2");
            Assert.AreEqual(before, GC.GetAllocatedBytesForCurrentThread());

            Assert.AreEqual(count, ready);
            Assert.AreEqual(new EpollEvent(EpollEvents.Hup, 42), events[count]);
            Assert.IsTrue(events.AsSpan(0, count).ToArray().All(static ready => ready.Events == EpollEvents.In));
            CollectionAssert.AreEquivalent(Enumerable.Range(0, count).Select(static i => High | (uint)i).ToArray(), events.Take(count).Select(static ready => ready.Data).ToArray());
        }
        finally
        {
            foreach (OwnedFd descriptor in descriptors) descriptor.Dispose();
        }
    }

    [TestMethod]
    public void Linux_UnixSocket_ScmRightsFdPassing_AndPeerCred()
    {
        RequireLinux();

        var (a, b) = UnixSocket.SocketPair(SocketType.SeqPacket | SocketType.CloExec).ThrowIfError("socketpair");
        using (a)
        using (b)
        using (var memfd = MemFd.Create("scm-test"u8, MemFdFlags.CloExec).ThrowIfError("memfd"))
        {
            using var aLease = a.Borrow();
            using var bLease = b.Borrow();
            using var mLease = memfd.Borrow();

            var cred = UnixSocket.GetPeerCredentials(aLease.Fd).ThrowIfError("SO_PEERCRED");
            Assert.AreEqual(LinuxProcess.GetPid(), cred.Pid);

            LinuxIO.Write(mLease.Fd, "secret"u8).ThrowIfError("write memfd");
            UnixSocket.SendMsg(aLease.Fd, "ping"u8, [mLease.Fd]).ThrowIfError("sendmsg");

            Span<byte> rxBuf = stackalloc byte[32];
            using var rx = UnixSocket.RecvMsg(bLease.Fd, rxBuf, maxFds: 4).ThrowIfError("recvmsg");
            Assert.AreEqual("ping", Encoding.UTF8.GetString(rxBuf.Slice(0, rx.BytesReceived)));
            Assert.HasCount(1, rx.ReceivedFds);

            using var rxFdLease = rx.ReceivedFds[0].Borrow();
            Span<byte> memRead = stackalloc byte[16];
            int mn = LinuxIO.PRead(rxFdLease.Fd, memRead, 0).ThrowIfError("pread");
            Assert.AreEqual("secret", Encoding.UTF8.GetString(memRead.Slice(0, mn)));
        }
    }

    [TestMethod]
    public void Linux_OpenAt2_ResolveBeneathBlocksEscape()
    {
        RequireLinux();

        using var tmpDir = LinuxFs.OpenAt2(
            BorrowedFd.AtFdCwd,
            "/tmp"u8,
            OpenHow.Create(OpenFlags.ReadOnly | OpenFlags.Directory | OpenFlags.CloExec)).ThrowIfError("open /tmp");

        using var dirLease = tmpDir.Borrow();
        var escape = LinuxFs.OpenAt2(dirLease.Fd, "../etc/hostname"u8, OpenHow.ReadOnlyBeneath);
        Assert.IsTrue(escape.IsError);
        Assert.AreEqual(LinuxError.CrossDeviceLink, escape.Error);
    }

    [TestMethod]
    public void Linux_Spawn_AndPidFdWaitId()
    {
        RequireLinux();

        using var res = LinuxSpawn.Spawn(new SpawnOptions
        {
            ExecutablePath = "/bin/true",
            Arguments = ["/bin/true"],
            Environment = [],
        });
        Assert.IsTrue(res.IsSuccess, $"Spawn failed at {res.FailedStage} with {res.Error}");
        Assert.IsNotNull(res.PidFd);

        using var pidLease = res.PidFd.Borrow();
        var waitInfo = PidFd.WaitId(pidLease.Fd).ThrowIfError("waitid");
        Assert.AreEqual(ChildWaitCode.Exited, waitInfo.ChildCode);
        Assert.AreEqual(0, waitInfo.Status);

        using var missing = LinuxSpawn.Spawn(new SpawnOptions
        {
            ExecutablePath = "/definitely/missing/binary",
            Arguments = ["/definitely/missing/binary"],
            Environment = [],
        });
        Assert.IsFalse(missing.IsSuccess);
        Assert.AreEqual(SpawnStage.Exec, missing.FailedStage);
        Assert.AreEqual(LinuxError.NoSuchFileOrDirectory, missing.Error);
    }

    [TestMethod]
    public void Linux_PidFdGetInfo_ReportsTheProcessThenItsExitStatus()
    {
        RequireLinux();
        using var self = PidFd.Open(Environment.ProcessId).ThrowIfError("pidfd_open");
        using var selfLease = self.Borrow();
        var probe = PidFd.GetInfo(selfLease.Fd, PidFdInfoMask.Exit);
        if (probe.IsError) Assert.Inconclusive($"PIDFD_GET_INFO unavailable: {probe.Error}");
        Assert.AreEqual((uint)Environment.ProcessId, probe.Value.Pid);
        Assert.IsFalse(probe.Value.Mask.HasFlag(PidFdInfoMask.Exit));

        using var child = SpawnShell("exit 75", CloneFlags.None);
        using var pid = child.PidFd!.Borrow();
        Assert.IsNull(PidFd.WaitForExit(pid.Fd, TimeSpan.FromMilliseconds(200)).ThrowIfError("wait for a zombie"));
        Assert.AreEqual(75, PidFd.WaitId(pid.Fd).ThrowIfError("waitid").Status);
        var status = PidFd.WaitForExit(pid.Fd, Timeout.InfiniteTimeSpan);
        if (status.Error == LinuxError.OperationNotSupported) Assert.Inconclusive("PIDFD_INFO_EXIT requires Linux 6.15.");
        Assert.AreEqual(75, status.ThrowIfError("exit status")!.Value.ExitCode);
    }

    private const CloneFlags AutoKillFlags = CloneFlags.AutoReap | CloneFlags.NoNewPrivs | CloneFlags.PidFdAutoKill;

    [TestMethod]
    public void Linux_Spawn_WithoutKernelSupport_ReportsTheCloneStage()
    {
        RequireLinux();
        if (KernelFeatureProbe.Probe().PidFdAutoKillSupported) Assert.Inconclusive("This kernel has CLONE_PIDFD_AUTOKILL.");
        using var child = LinuxSpawn.Spawn(new SpawnOptions { ExecutablePath = "/bin/true", Arguments = ["/bin/true"], CloneFlags = AutoKillFlags });
        Assert.AreEqual((SpawnStage.Clone3, LinuxError.InvalidArgument), (child.FailedStage, child.Error));
    }

    [TestMethod]
    public void Linux_AutoReapedChild_ReportsItsExitOnlyThroughThePidfd()
    {
        RequireAutoKill();
        using (var child = SpawnShell("exit 75", AutoKillFlags))
        {
            using var pid = child.PidFd!.Borrow();
            Assert.AreEqual(75, PidFd.WaitForExit(pid.Fd, TimeSpan.FromSeconds(10)).ThrowIfError()!.Value.ExitCode);
            Assert.AreEqual(LinuxError.NoChildProcesses, PidFd.WaitId(pid.Fd).Error);
            Assert.AreEqual(75, PidFd.WaitForExit(pid.Fd, TimeSpan.Zero).ThrowIfError()!.Value.ExitCode, "The status stays readable.");
        }

        using (var child = SpawnShell("while :; do sleep 1; done", AutoKillFlags))
        {
            using var pid = child.PidFd!.Borrow();
            Assert.IsNull(PidFd.WaitForExit(pid.Fd, TimeSpan.FromMilliseconds(50)).ThrowIfError());
            PidFd.SendSignal(pid.Fd, 15).ThrowIfError();
            Assert.AreEqual(143, PidFd.WaitForExit(pid.Fd, TimeSpan.FromSeconds(10)).ThrowIfError()!.Value.ExitCode);
        }

        using (var child = SpawnShell("grep -q '^NoNewPrivs:.*1' /proc/self/status", AutoKillFlags))
        {
            using var pid = child.PidFd!.Borrow();
            Assert.AreEqual(0, PidFd.WaitForExit(pid.Fd, TimeSpan.FromSeconds(10)).ThrowIfError()!.Value.ExitCode);
        }

        using var missing = LinuxSpawn.Spawn(new SpawnOptions { ExecutablePath = "/missing", Arguments = ["/missing"], CloneFlags = AutoKillFlags });
        Assert.AreEqual((SpawnStage.Exec, LinuxError.NoSuchFileOrDirectory), (missing.FailedStage, missing.Error));
    }

    [TestMethod]
    public void Linux_ClosingTheClonePidfd_KillsTheChild_ButNoOtherPidfdDoes()
    {
        RequireAutoKill();
        using var child = SpawnShell("while :; do sleep 1; done", AutoKillFlags);
        using var observer = PidFd.Open(child.Pid).ThrowIfError("pidfd_open");
        PidFd.Open(child.Pid).ThrowIfError("pidfd_open").Dispose();
        using var pid = observer.Borrow();
        // Children spawned meanwhile hold a copy of the pidfd only until they execute their program.
        using var sibling = SpawnShell("while :; do sleep 1; done", AutoKillFlags);
        Assert.IsNull(PidFd.WaitForExit(pid.Fd, TimeSpan.FromMilliseconds(100)).ThrowIfError());

        using (var lease = child.PidFd!.Borrow())
        {
            child.Dispose();
            Assert.IsNull(PidFd.WaitForExit(pid.Fd, TimeSpan.FromMilliseconds(50)).ThrowIfError(), "The active lease delays the close.");
        }
        Assert.AreEqual(9, PidFd.WaitForExit(pid.Fd, TimeSpan.FromSeconds(10)).ThrowIfError()!.Value.Signal);
        using var siblingPid = sibling.PidFd!.Borrow();
        Assert.IsNull(PidFd.WaitForExit(siblingPid.Fd, TimeSpan.Zero).ThrowIfError());
    }

    [TestMethod]
    public void Linux_WaitForReap_IsBoundedAndChecksPollErrors()
    {
        RequireLinux();
        using var self = PidFd.Open(Environment.ProcessId).ThrowIfError();
        using var lease = self.Borrow();
        Assert.IsFalse(PidFd.WaitForReap(lease.Fd, TimeSpan.FromMilliseconds(20)).ThrowIfError());
        Assert.AreEqual(LinuxError.BadFileDescriptor, PidFd.WaitForReap(BorrowedFd.Invalid, TimeSpan.Zero).Error);
        Assert.AreEqual(LinuxError.BadFileDescriptor, PidFd.WaitForReap(new BorrowedFd(int.MaxValue), TimeSpan.Zero).Error);
    }

    [TestMethod]
    public void Linux_WaitForExit_RejectsInvalidDescriptorsAndNonPidfds()
    {
        RequireLinux();
        Assert.AreEqual(LinuxError.BadFileDescriptor, PidFd.WaitForExit(BorrowedFd.Invalid, TimeSpan.Zero).Error);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PidFd.WaitForExit(BorrowedFd.Invalid, TimeSpan.FromTicks(-1)));
        var (reader, writer) = LinuxIO.Pipe2(PipeFlags.CloExec).ThrowIfError();
        using (reader)
        using (writer)
        using (var lease = reader.Borrow())
        {
            Assert.IsTrue(PidFd.WaitForExit(lease.Fd, TimeSpan.FromMilliseconds(50)).IsError);
        }
    }

    [TestMethod]
    public void Linux_WaitForExit_InterruptsDoNotRestartTheTimeout()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Requires Linux signals.");
            return;
        }
        RequireAutoKill();
        using var child = SpawnShell("exec sleep 20", AutoKillFlags);
        using var pid = child.PidFd!.Borrow();
        bool received = false;
        using var registration = PosixSignalRegistration.Create(PosixSignal.SIGWINCH, context =>
        {
            context.Cancel = true;
            Volatile.Write(ref received, true);
        });
        // Target just this thread (PIDFD_THREAD = O_EXCL), not another thread in the test host.
        using var thread = PidFd.Open(LinuxProcess.GetTid(), (PidFdOpenFlags)0x80).ThrowIfError();
        using var stop = new ManualResetEventSlim();
        var sender = new Thread(() =>
        {
            using var target = thread.Borrow();
            for (int i = 0; i < 80 && !stop.Wait(20); i++)
            {
                if (PidFd.SendSignal(target.Fd, 28).IsError) break; // SIGWINCH
            }
        });
        sender.Start();
        try
        {
            long start = Stopwatch.GetTimestamp();
            Assert.IsNull(PidFd.WaitForExit(pid.Fd, TimeSpan.FromMilliseconds(300)).ThrowIfError());
            var elapsed = Stopwatch.GetElapsedTime(start);
            Assert.IsTrue(elapsed >= TimeSpan.FromMilliseconds(270) && elapsed < TimeSpan.FromSeconds(1), elapsed.ToString());
            Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref received), 2000), "The waiting thread did not receive a signal.");
        }
        finally
        {
            stop.Set();
            sender.Join();
        }
    }

    [TestMethod]
    public void Linux_WaitForExit_ReportsShortLivedChildrenOnlyAfterHangup()
    {
        RequireAutoKill();
        for (int i = 0; i < 32; i++)
        {
            int code = i % 2 == 0 ? 75 : 255;
            using var child = SpawnShell($"exit {code}", AutoKillFlags);
            using var pid = child.PidFd!.Borrow();
            var status = PidFd.WaitForExit(pid.Fd, TimeSpan.Zero).ThrowIfError()
                ?? PidFd.WaitForExit(pid.Fd, TimeSpan.FromSeconds(5)).ThrowIfError();
            Assert.AreEqual(code, status?.ExitCode);
            PollFd poll = new(pid.Fd, PollEvents.None);
            Assert.AreEqual(1, Poll.Wait(new Span<PollFd>(ref poll), TimeSpan.Zero).ThrowIfError());
            Assert.IsTrue(poll.ReturnedEvents.HasFlag(PollEvents.HangUp));
        }
    }

    private static void RequireAutoKill()
    {
        RequireLinux();
        if (!KernelFeatureProbe.Probe().PidFdAutoKillSupported) Assert.Inconclusive("CLONE_PIDFD_AUTOKILL requires Linux 7.1.");
    }

    private static SpawnResult SpawnShell(string script, CloneFlags flags)
    {
        var child = LinuxSpawn.Spawn(new SpawnOptions
        {
            ExecutablePath = "/bin/sh",
            Arguments = ["/bin/sh", "-c", script],
            Environment = ["PATH=/usr/bin:/bin"],
            CloneFlags = flags,
        });
        Assert.IsTrue(child.IsSuccess, $"Spawn failed at {child.FailedStage} with {child.Error}");
        return child;
    }

    [TestMethod]
    public void Linux_IoUring_NopRoundTrip_OrSafeFallback()
    {
        RequireLinux();

        var created = IoUring.TryCreate(entries: 8);
        if (created.IsError)
        {
            // Safe fallback when kernel/seccomp disables io_uring
            Assert.IsTrue(
                created.Error == LinuxError.FunctionNotImplemented ||
                created.Error == LinuxError.OperationNotPermitted ||
                created.Error == LinuxError.PermissionDenied,
                $"Unexpected io_uring failure: {created.Error}");
            return;
        }

        using var ring = created.Value;
        Assert.IsTrue(ring.TryQueueNop(0xCAFEBABEUL));
        Assert.AreEqual(1, ring.SubmitAndWait(minComplete: 1).ThrowIfError("io_uring_enter"));
        Assert.IsTrue(ring.TryDequeueCompletion(out var cqe));
        Assert.AreEqual(0xCAFEBABEUL, cqe.UserData);
        Assert.AreEqual(0, cqe.Res);
    }
}
