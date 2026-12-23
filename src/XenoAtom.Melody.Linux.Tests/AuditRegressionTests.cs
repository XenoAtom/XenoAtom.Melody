using System.Buffers.Binary;
using System.Globalization;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Linux.Security;

namespace XenoAtom.Melody.Linux.Tests;

[TestClass]
public sealed class AuditRegressionTests
{
    [TestMethod]
    public void Landlock_RejectsAttributesUnavailableInSelectedAbi()
    {
        var scoped = new LandlockRulesetAttr { HandledAccessFs = LandlockAccessFs.ReadFile, Scoped = LandlockScope.Signal };
        Assert.AreEqual(LinuxError.OperationNotSupported, Landlock.CreateRuleset(scoped, 5).Error);
        var network = new LandlockRulesetAttr { HandledAccessNet = LandlockAccessNet.ConnectTcp };
        Assert.AreEqual(LinuxError.OperationNotSupported, Landlock.CreateRuleset(network, 3).Error);
        var fs = new LandlockRulesetAttr { HandledAccessFs = LandlockAccessFs.IoctlDev };
        Assert.AreEqual(LinuxError.OperationNotSupported, Landlock.CreateRuleset(fs, 4).Error);
        var unix = new LandlockRulesetAttr { HandledAccessFs = LandlockAccessFs.ResolveUnix };
        Assert.AreEqual(LinuxError.OperationNotSupported, Landlock.CreateRuleset(unix, 8).Error);
        var udp = new LandlockRulesetAttr { HandledAccessNet = LandlockAccessNet.BindUdp };
        Assert.AreEqual(LinuxError.OperationNotSupported, Landlock.CreateRuleset(udp, 9).Error);
        var quiet = new LandlockRulesetAttr { Scoped = LandlockScope.Signal, QuietScoped = LandlockScope.Signal };
        Assert.AreEqual(LinuxError.OperationNotSupported, Landlock.CreateRuleset(quiet, 9).Error);
    }

    [TestMethod]
    public void TypedIoctl_RejectsSizeAndDirectionMismatchBeforeSyscall()
    {
        uint readLong = LinuxIoctl.IoR<long>((byte)'x', 1);
        Assert.AreEqual(LinuxError.InvalidArgument, LinuxIoctl.InvokeRead(BorrowedFd.Invalid, readLong, out int _).Error);
        long value = 0;
        Assert.AreEqual(LinuxError.InvalidArgument, LinuxIoctl.InvokeWrite(BorrowedFd.Invalid, readLong, in value).Error);
        Assert.AreEqual(LinuxError.InvalidArgument, LinuxIoctl.InvokeReadWrite(BorrowedFd.Invalid, readLong, ref value).Error);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => LinuxIoctl.Ioc((IoctlDirection)4, 0, 0, 0));
    }

    [TestMethod]
    public void TypedWrappers_RejectValuesThatWouldBeTruncatedOrSelectAnotherRequest()
    {
        Assert.AreEqual(LinuxError.InvalidArgument,
            LinuxFs.FsMount(BorrowedFd.Invalid, attrFlags: (MountAttrFlags)(1UL << 40)).Error);
        Assert.AreEqual(LinuxError.InvalidArgument,
            DmaBuf.ExportSyncFile(BorrowedFd.Invalid, DmaBufSyncFlags.Read | DmaBufSyncFlags.End).Error);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Evdev.EviocGAbs(64));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => Evdev.EviocGBit((EvdevEventType)32, 16));
    }

    [TestMethod]
    public void OpenFlags_RejectUnknownArchitectureBitsAndConflictingAccess()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => OpenHow.ToKernelOpenFlags(OpenFlags.ReadOnly, LinuxArchitecture.Unknown));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => OpenHow.ToKernelOpenFlags((OpenFlags)(1UL << 63), LinuxArchitecture.X64));
        Assert.ThrowsExactly<ArgumentException>(() => OpenHow.ToKernelOpenFlags(OpenFlags.ReadWrite | OpenFlags.WriteOnly, LinuxArchitecture.Arm64));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => CapabilitySet.Bit((LinuxCapability)64));
    }

    [TestMethod]
    public void AlignmentHelpers_RejectNegativeAndOverflowLengths()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => UnixSocket.CmsgAlign(-1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => UnixSocket.CmsgAlign(int.MaxValue));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => UnixSocket.CmsgSpace(int.MaxValue - 7));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => UnixSocket.CmsgLen(-1));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => NlMsgHdr.Align(int.MaxValue));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => RtAttr.Align(-1));
    }

    [TestMethod]
    public void NetlinkAck_RejectsTruncationAndNonErrnoStatus()
    {
        byte[] ack = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(ack, 24);
        BinaryPrimitives.WriteUInt16LittleEndian(ack.AsSpan(4), NlMsgHdr.TypeError);
        BinaryPrimitives.WriteUInt32LittleEndian(ack.AsSpan(8), 7);
        Assert.AreEqual(LinuxError.ProtocolError, RtNetlink.ParseAckResponse(ack, 7).Error);
        BinaryPrimitives.WriteUInt32LittleEndian(ack, 20);
        foreach (int status in new[] { int.MinValue, -4096, 1 })
        {
            BinaryPrimitives.WriteInt32LittleEndian(ack.AsSpan(16), status);
            Assert.AreEqual(LinuxError.ProtocolError, RtNetlink.ParseAckResponse(ack, 7).Error);
        }
    }

    [TestMethod]
    public void Uevent_RejectsIncompleteDuplicateAndInvalidNumericProperties()
    {
        Assert.IsFalse(UeventMessage.TryParse("ACTION=add"u8, out _));
        Assert.IsFalse(UeventMessage.TryParse("MAJOR=1\0MAJOR=oops\0"u8, out _));
        Assert.IsFalse(UeventMessage.TryParse("MAJOR=-1\0"u8, out _));
        Assert.IsFalse(UeventMessage.TryParse("SEQNUM=18446744073709551616\0"u8, out _));
    }

    [TestMethod]
    public void UidMaps_AreInvariantAndRejectEmptyRanges()
    {
        var old = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-SA");
            CollectionAssert.AreEqual("0 1000 1\n"u8.ToArray(), UidGidMap.FormatEntries([new(0, 1000, 1)]));
        }
        finally { CultureInfo.CurrentCulture = old; }
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => UidGidMap.FormatEntries([new(0, 0, 0)]));
    }

    [TestMethod]
    public void Spawn_ValidatesInputsBeforeCallingNativeShim()
    {
        foreach (var options in new[]
        {
            new SpawnOptions { ExecutablePath = "/bin/true\0suffix" },
            new SpawnOptions { ExecutablePath = "/bin/true", Arguments = ["bad\0arg"] },
            new SpawnOptions { ExecutablePath = "/bin/true", Environment = ["BAD=bad\0value"] },
            new SpawnOptions { ExecutablePath = "/bin/true", FdMappings = [new(new(3), 4), new(new(5), 4)] },
            new SpawnOptions { ExecutablePath = "/bin/true", CloneFlags = CloneFlags.PidFdAutoKill },
            new SpawnOptions { ExecutablePath = "/bin/true", CloneFlags = (CloneFlags)0x400 },
            new SpawnOptions { ExecutablePath = "/bin/true", SeccompFlags = (SeccompFilterFlags)8 },
            new SpawnOptions { ExecutablePath = "/bin/true", Arguments = null! },
            new SpawnOptions { ExecutablePath = "/bin/true", SupplementaryGroups = [27] },
            new SpawnOptions { ExecutablePath = "/bin/true", Flags = SpawnFlags.DropSupplementaryGroups, SupplementaryGroups = [uint.MaxValue] },
            new SpawnOptions { ExecutablePath = "/bin/true", Flags = SpawnFlags.DropSupplementaryGroups, SupplementaryGroups = new uint[33] },
            new SpawnOptions { ExecutablePath = "/bin/true", Flags = SpawnFlags.DropSupplementaryGroups | SpawnFlags.WriteSetgroupsDeny, CloneFlags = CloneFlags.NewUser, SupplementaryGroups = [27] },
        })
        {
            using var result = LinuxSpawn.Spawn(options);
            Assert.IsFalse(result.IsSuccess);
            Assert.AreEqual(SpawnStage.Validate, result.FailedStage);
        }
    }

    [TestMethod]
    public void ProcessExitStatus_DecodesExitCodeSignalAndCoreDump()
    {
        var exited = new ProcessExitStatus(75 << 8);
        Assert.AreEqual((75, 0, false), (exited.ExitCode, exited.Signal, exited.CoreDumped));
        var killed = new ProcessExitStatus(9);
        Assert.AreEqual((137, 9, false), (killed.ExitCode, killed.Signal, killed.CoreDumped));
        var aborted = new ProcessExitStatus(6 | 0x80);
        Assert.AreEqual((134, 6, true), (aborted.ExitCode, aborted.Signal, aborted.CoreDumped));
        Assert.AreEqual(0, default(ProcessExitStatus).ExitCode);
    }

    [TestMethod]
    public void PidFd_WaitForExit_RejectsANegativeTimeout() =>
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PidFd.WaitForExit(BorrowedFd.Invalid, TimeSpan.FromSeconds(-2)));

    [TestMethod]
    public void IoUring_RejectsUnsupportedLayoutsBeforeSetup()
    {
        foreach (uint flag in new[] { 1u << 10, 1u << 11, 1u << 14, 1u << 16 })
        {
            Assert.AreEqual(LinuxError.InvalidArgument, IoUring.TryCreate(8, (IoUringSetupFlags)flag).Error);
        }
    }

    [TestMethod]
    public void Seccomp_X64IncludesUnsupportedAbiGuard()
    {
        var filter = new SeccompFilterBuilder(LinuxArchitecture.X64, (uint)SeccompReturn.Allow).Build();
        Assert.AreEqual((ushort)0x45, filter.Instructions[4].Code); // BPF_JMP | BPF_JSET | BPF_K
        Assert.AreEqual(0x40000000u, filter.Instructions[4].K);
        Assert.AreEqual((uint)SeccompReturn.KillProcess, filter.Instructions[5].K);
        Assert.AreEqual(LinuxError.InvalidArgument, Seccomp.SetModeFilter(filter, (SeccompFilterFlags)8).Error);
    }

    [TestMethod]
    public void AncillaryParser_CollectsDescriptorsForRejectionWithoutClosingThem()
    {
        byte[] data = new byte[UnixSocket.CmsgSpace(8)];
        UnixSocket.WriteRightsControlMessage(data, [new(12345), new(12346)]);
        Span<int> fds = stackalloc int[4];
        // Truncated length still permits collecting whole FD entries for cleanup.
        BinaryPrimitives.WriteUInt64LittleEndian(data, (ulong)data.Length + 8);
        Assert.IsFalse(UnixSocket.TryParseRightsControlMessage(data, fds, out int count, out _));
        Assert.AreEqual(2, count);
        BinaryPrimitives.WriteUInt64LittleEndian(data, (ulong)data.Length);
        BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(12), 4); // SCM_PIDFD is not a supported grant.
        Assert.IsFalse(UnixSocket.TryParseRightsControlMessage(data, fds, out count, out _));
        Assert.AreEqual(2, count);
    }
}
