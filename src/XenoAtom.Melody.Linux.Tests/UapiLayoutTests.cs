using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using XenoAtom.Melody.Linux.Devices;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Linux.Security;
using XenoAtom.Melody.Linux.Time;

namespace XenoAtom.Melody.Linux.Tests;

[TestClass]
public sealed class UapiLayoutTests
{
    private static int OffsetOf<T>(string fieldName) => Marshal.OffsetOf<T>(fieldName).ToInt32();

    [TestMethod]
    public void FileSystemStructs_MatchLinux612Uapi()
    {
        Assert.AreEqual(24, Unsafe.SizeOf<OpenHow>());
        Assert.AreEqual(0, OffsetOf<OpenHow>(nameof(OpenHow.Flags)));
        Assert.AreEqual(8, OffsetOf<OpenHow>(nameof(OpenHow.Mode)));
        Assert.AreEqual(16, OffsetOf<OpenHow>(nameof(OpenHow.Resolve)));

        // Verify x86_64 vs aarch64 architecture-specific O_* bitmasks
        ulong x64Dir = OpenHow.ToKernelOpenFlags(OpenFlags.Directory | OpenFlags.NoFollow | OpenFlags.Direct, LinuxArchitecture.X64);
        ulong armDir = OpenHow.ToKernelOpenFlags(OpenFlags.Directory | OpenFlags.NoFollow | OpenFlags.Direct, LinuxArchitecture.Arm64);
        Assert.AreEqual(0x10000UL | 0x20000UL | 0x4000UL, x64Dir);
        Assert.AreEqual(0x4000UL | 0x8000UL | 0x10000UL, armDir);
        Assert.AreNotEqual(
            OpenHow.ToKernelOpenFlags(OpenFlags.Directory, LinuxArchitecture.X64),
            OpenHow.ToKernelOpenFlags(OpenFlags.Directory, LinuxArchitecture.Arm64));

        Assert.AreEqual(16, Unsafe.SizeOf<StatxTimestamp>());
        Assert.AreEqual(256, Unsafe.SizeOf<StatxBuffer>());
        Assert.AreEqual(0, OffsetOf<StatxBuffer>(nameof(StatxBuffer.Mask)));
        Assert.AreEqual(64, OffsetOf<StatxBuffer>(nameof(StatxBuffer.AccessTime)));
        Assert.AreEqual(136, OffsetOf<StatxBuffer>(nameof(StatxBuffer.DevMajor)));
        Assert.AreEqual(144, OffsetOf<StatxBuffer>(nameof(StatxBuffer.MountId)));

        Assert.AreEqual(32, Unsafe.SizeOf<MountAttr>());
        Assert.AreEqual(0, OffsetOf<MountAttr>(nameof(MountAttr.AttrSet)));
        Assert.AreEqual(24, OffsetOf<MountAttr>(nameof(MountAttr.UsernsFd)));
    }

    [TestMethod]
    public void IoAndIoUringStructs_MatchLinux612Uapi()
    {
        Assert.AreEqual(16, Unsafe.SizeOf<IoVec>());
        Assert.AreEqual(16, Unsafe.SizeOf<KernelTimespec>());
        Assert.AreEqual(32, Unsafe.SizeOf<KernelITimerSpec>());
        Assert.AreEqual(8, Unsafe.SizeOf<KernelSigSet>());
        Assert.AreEqual(128, Unsafe.SizeOf<SignalFdSigInfo>());

        // epoll_event is 12 bytes packed on x86_64, 16 bytes aligned on aarch64
        Assert.AreEqual(12, Unsafe.SizeOf<EpollEventX64>());
        Assert.AreEqual(0, OffsetOf<EpollEventX64>(nameof(EpollEventX64.Events)));
        Assert.AreEqual(4, OffsetOf<EpollEventX64>(nameof(EpollEventX64.Data)));

        Assert.AreEqual(16, Unsafe.SizeOf<EpollEventArm64>());
        Assert.AreEqual(0, OffsetOf<EpollEventArm64>(nameof(EpollEventArm64.Events)));
        Assert.AreEqual(8, OffsetOf<EpollEventArm64>(nameof(EpollEventArm64.Data)));

        // io_uring structs
        Assert.AreEqual(40, Unsafe.SizeOf<IoUringSqRingOffsets>());
        Assert.AreEqual(32, OffsetOf<IoUringSqRingOffsets>(nameof(IoUringSqRingOffsets.UserAddr)));
        Assert.AreEqual(40, Unsafe.SizeOf<IoUringCqRingOffsets>());
        Assert.AreEqual(32, OffsetOf<IoUringCqRingOffsets>(nameof(IoUringCqRingOffsets.UserAddr)));

        Assert.AreEqual(120, Unsafe.SizeOf<IoUringParams>());
        Assert.AreEqual(40, OffsetOf<IoUringParams>(nameof(IoUringParams.SqOff)));
        Assert.AreEqual(80, OffsetOf<IoUringParams>(nameof(IoUringParams.CqOff)));

        Assert.AreEqual(64, Unsafe.SizeOf<IoUringSqe>());
        Assert.AreEqual(0, OffsetOf<IoUringSqe>(nameof(IoUringSqe.Opcode)));
        Assert.AreEqual(4, OffsetOf<IoUringSqe>(nameof(IoUringSqe.Fd)));
        Assert.AreEqual(8, OffsetOf<IoUringSqe>(nameof(IoUringSqe.Off)));
        Assert.AreEqual(16, OffsetOf<IoUringSqe>(nameof(IoUringSqe.Addr)));
        Assert.AreEqual(24, OffsetOf<IoUringSqe>(nameof(IoUringSqe.Len)));
        Assert.AreEqual(32, OffsetOf<IoUringSqe>(nameof(IoUringSqe.UserData)));
        Assert.AreEqual(40, OffsetOf<IoUringSqe>(nameof(IoUringSqe.BufIndex)));

        Assert.AreEqual(16, Unsafe.SizeOf<IoUringCqe>());
        Assert.AreEqual(8, Unsafe.SizeOf<IoUringProbeOp>());
        Assert.AreEqual(16, Unsafe.SizeOf<IoUringProbeHeader>());
    }

    [TestMethod]
    public void ProcessAndSpawnStructs_MatchNativeShimAndKernelAbi()
    {
        Assert.AreEqual(88, Unsafe.SizeOf<CloneArgs>());
        Assert.AreEqual(0, OffsetOf<CloneArgs>(nameof(CloneArgs.Flags)));
        Assert.AreEqual(8, OffsetOf<CloneArgs>(nameof(CloneArgs.PidFd)));
        Assert.AreEqual(32, OffsetOf<CloneArgs>(nameof(CloneArgs.ExitSignal)));
        Assert.AreEqual(80, OffsetOf<CloneArgs>(nameof(CloneArgs.Cgroup)));

        Assert.AreEqual(88, Unsafe.SizeOf<PidFdInfo>());
        Assert.AreEqual(0, OffsetOf<PidFdInfo>(nameof(PidFdInfo.Mask)));
        Assert.AreEqual(8, OffsetOf<PidFdInfo>(nameof(PidFdInfo.CgroupId)));
        Assert.AreEqual(16, OffsetOf<PidFdInfo>(nameof(PidFdInfo.Pid)));
        Assert.AreEqual(60, OffsetOf<PidFdInfo>(nameof(PidFdInfo.ExitStatus)));
        Assert.AreEqual(64, OffsetOf<PidFdInfo>(nameof(PidFdInfo.CoreDumpState)));
        Assert.AreEqual(68, OffsetOf<PidFdInfo>(nameof(PidFdInfo.CoreDumpSignal)));
        Assert.AreEqual(72, OffsetOf<PidFdInfo>(nameof(PidFdInfo.CoreDumpCode)));
        Assert.AreEqual(80, OffsetOf<PidFdInfo>(nameof(PidFdInfo.Supported)));
        Assert.AreEqual(0xC058FF0Bu, PidFd.IoctlGetInfo);

        Assert.AreEqual(16, Unsafe.SizeOf<CoreDumpRequest>());
        Assert.AreEqual(4, OffsetOf<CoreDumpRequest>(nameof(CoreDumpRequest.AckSize)));
        Assert.AreEqual(8, OffsetOf<CoreDumpRequest>(nameof(CoreDumpRequest.Mask)));
        Assert.AreEqual(16, Unsafe.SizeOf<CoreDumpAck>());
        Assert.AreEqual(8, OffsetOf<CoreDumpAck>(nameof(CoreDumpAck.Mask)));

        Assert.AreEqual(8, Unsafe.SizeOf<PollFd>());
        Assert.AreEqual(4, OffsetOf<PollFd>(nameof(PollFd.Events)));
        Assert.AreEqual(6, OffsetOf<PollFd>(nameof(PollFd.ReturnedEvents)));

        Assert.AreEqual(128, Unsafe.SizeOf<SigInfo>());
        Assert.AreEqual(16, Unsafe.SizeOf<RLimit64>());
        Assert.AreEqual(112, Unsafe.SizeOf<LinuxSysInfo>());
        Assert.AreEqual(32, OffsetOf<LinuxSysInfo>(nameof(LinuxSysInfo.TotalRam)));
        Assert.AreEqual(104, OffsetOf<LinuxSysInfo>(nameof(LinuxSysInfo.MemUnit)));

        // Must match _Static_asserts in src/native/xenoatom_melody_linux/xenoatom_melody_linux.c
        Assert.AreEqual(16, Unsafe.SizeOf<XenolinuxFdMap>());
        Assert.AreEqual(24, Unsafe.SizeOf<XenolinuxRLimitEntry>());
        Assert.AreEqual((184, 4u), (Unsafe.SizeOf<XenolinuxSpawnSpec>(), LinuxSyscall.ExpectedAbiVersion), "A structure that changes needs another version of the interface.");
        Assert.AreEqual(16, Unsafe.SizeOf<XenolinuxSpawnResult>());

        Assert.AreEqual(8, OffsetOf<XenolinuxSpawnSpec>(nameof(XenolinuxSpawnSpec.Flags)));
        Assert.AreEqual(16, OffsetOf<XenolinuxSpawnSpec>(nameof(XenolinuxSpawnSpec.CloneFlags)));
        Assert.AreEqual(40, OffsetOf<XenolinuxSpawnSpec>(nameof(XenolinuxSpawnSpec.ExecPath)));
        Assert.AreEqual(64, OffsetOf<XenolinuxSpawnSpec>(nameof(XenolinuxSpawnSpec.MountNamespaceFd)));
        Assert.AreEqual(72, OffsetOf<XenolinuxSpawnSpec>(nameof(XenolinuxSpawnSpec.WorkingDirectory)));
        Assert.AreEqual(80, OffsetOf<XenolinuxSpawnSpec>(nameof(XenolinuxSpawnSpec.FdMaps)));
        Assert.AreEqual(96, OffsetOf<XenolinuxSpawnSpec>(nameof(XenolinuxSpawnSpec.RLimits)));
        Assert.AreEqual(104, OffsetOf<XenolinuxSpawnSpec>(nameof(XenolinuxSpawnSpec.Uid)));
        Assert.AreEqual(112, OffsetOf<XenolinuxSpawnSpec>(nameof(XenolinuxSpawnSpec.UidMap)));
        Assert.AreEqual(144, OffsetOf<XenolinuxSpawnSpec>(nameof(XenolinuxSpawnSpec.KeepCapsMask)));
        Assert.AreEqual(152, OffsetOf<XenolinuxSpawnSpec>(nameof(XenolinuxSpawnSpec.SeccompInsns)));
    }

    [TestMethod]
    public void SecurityAndNetStructs_MatchLinuxUapi()
    {
        Assert.AreEqual(48, Unsafe.SizeOf<LandlockRulesetAttr>());
        Assert.AreEqual(8, OffsetOf<LandlockRulesetAttr>(nameof(LandlockRulesetAttr.HandledAccessNet)));
        Assert.AreEqual(16, OffsetOf<LandlockRulesetAttr>(nameof(LandlockRulesetAttr.Scoped)));
        Assert.AreEqual(24, OffsetOf<LandlockRulesetAttr>(nameof(LandlockRulesetAttr.QuietAccessFs)));
        Assert.AreEqual(32, OffsetOf<LandlockRulesetAttr>(nameof(LandlockRulesetAttr.QuietAccessNet)));
        Assert.AreEqual(40, OffsetOf<LandlockRulesetAttr>(nameof(LandlockRulesetAttr.QuietScoped)));
        Assert.AreEqual(8, Landlock.GetRulesetAttrSizeForAbi(1));
        Assert.AreEqual(8, Landlock.GetRulesetAttrSizeForAbi(3));
        Assert.AreEqual(16, Landlock.GetRulesetAttrSizeForAbi(4));
        Assert.AreEqual(16, Landlock.GetRulesetAttrSizeForAbi(5));
        Assert.AreEqual(24, Landlock.GetRulesetAttrSizeForAbi(6));
        Assert.AreEqual(24, Landlock.GetRulesetAttrSizeForAbi(9));
        Assert.AreEqual(48, Landlock.GetRulesetAttrSizeForAbi(10));
        Assert.AreEqual(48, Landlock.GetRulesetAttrSizeForAbi(Landlock.LatestAbiVersion));

        Assert.AreEqual(12, Unsafe.SizeOf<LandlockPathBeneathAttr>());
        Assert.AreEqual(0, OffsetOf<LandlockPathBeneathAttr>(nameof(LandlockPathBeneathAttr.AllowedAccess)));
        Assert.AreEqual(8, OffsetOf<LandlockPathBeneathAttr>(nameof(LandlockPathBeneathAttr.ParentFd)));

        Assert.AreEqual(16, Unsafe.SizeOf<LandlockNetPortAttr>());
        Assert.AreEqual(8, OffsetOf<LandlockNetPortAttr>(nameof(LandlockNetPortAttr.Port)));

        Assert.AreEqual(8, Unsafe.SizeOf<SockFilter>());
        Assert.AreEqual(16, Unsafe.SizeOf<SockFprog>());
        Assert.AreEqual(8, OffsetOf<SockFprog>(nameof(SockFprog.Filter)));
        Assert.AreEqual(64, Unsafe.SizeOf<SeccompData>());

        Assert.AreEqual(8, Unsafe.SizeOf<CapUserHeader>());
        Assert.AreEqual(12, Unsafe.SizeOf<CapUserData>());

        Assert.AreEqual(110, Unsafe.SizeOf<SockAddrUn>());
        Assert.AreEqual(12, Unsafe.SizeOf<UCred>());
        Assert.AreEqual(56, Unsafe.SizeOf<MsgHdr>());
        Assert.AreEqual(16, OffsetOf<MsgHdr>(nameof(MsgHdr.Iov)));
        Assert.AreEqual(32, OffsetOf<MsgHdr>(nameof(MsgHdr.Control)));
        Assert.AreEqual(48, OffsetOf<MsgHdr>(nameof(MsgHdr.Flags)));
        Assert.AreEqual(16, Unsafe.SizeOf<CMsgHdr>());
        Assert.AreEqual(8, OffsetOf<CMsgHdr>(nameof(CMsgHdr.Level)));
        Assert.AreEqual(12, OffsetOf<CMsgHdr>(nameof(CMsgHdr.Type)));

        Assert.AreEqual(12, Unsafe.SizeOf<SockAddrNl>());
        Assert.AreEqual(16, Unsafe.SizeOf<NlMsgHdr>());
        Assert.AreEqual(20, Unsafe.SizeOf<NlMsgError>());
        Assert.AreEqual(16, Unsafe.SizeOf<IfInfoMsg>());
        Assert.AreEqual(4, Unsafe.SizeOf<RtAttr>());
        Assert.AreEqual(8, Unsafe.SizeOf<IfAddrMsg>());
        Assert.AreEqual(16, Unsafe.SizeOf<IfaCacheInfo>());
        Assert.AreEqual(12, Unsafe.SizeOf<RtMsg>());
    }

    [TestMethod]
    public void DeviceStructsAndIoctlCodes_MatchLinux612Uapi()
    {
        Assert.AreEqual(24, Unsafe.SizeOf<InputEvent>());
        Assert.AreEqual(24, Unsafe.SizeOf<EvdevAbsInfo>());
        Assert.AreEqual(8, Unsafe.SizeOf<EvdevInputId>());

        Assert.AreEqual(64, Unsafe.SizeOf<DrmVersion>());
        Assert.AreEqual(16, OffsetOf<DrmVersion>(nameof(DrmVersion.NameLen)));
        Assert.AreEqual(24, OffsetOf<DrmVersion>(nameof(DrmVersion.Name)));
        Assert.AreEqual(16, Unsafe.SizeOf<DrmGetCap>());
        Assert.AreEqual(32, Unsafe.SizeOf<DrmModeCreateDumb>());
        Assert.AreEqual(16, Unsafe.SizeOf<DrmModeMapDumb>());
        Assert.AreEqual(4, Unsafe.SizeOf<DrmModeDestroyDumb>());
        Assert.AreEqual(36, Unsafe.SizeOf<DrmModeCursor2>());
        Assert.AreEqual(24, OffsetOf<DrmModeCursor2>(nameof(DrmModeCursor2.Handle)));
        Assert.AreEqual(12, Unsafe.SizeOf<DrmPrimeHandle>());

        Assert.AreEqual(8, Unsafe.SizeOf<DmaBufSync>());
        Assert.AreEqual(8, Unsafe.SizeOf<DmaBufExportSyncFile>());
        Assert.AreEqual(48, Unsafe.SizeOf<SyncMergeData>());
        Assert.AreEqual(32, OffsetOf<SyncMergeData>(nameof(SyncMergeData.Fd2)));
        Assert.AreEqual(80, Unsafe.SizeOf<SyncFenceInfo>());
        Assert.AreEqual(32, OffsetOf<SyncFenceInfo>(nameof(SyncFenceInfo.DriverName)));
        Assert.AreEqual(72, OffsetOf<SyncFenceInfo>(nameof(SyncFenceInfo.TimestampNs)));
        Assert.AreEqual(56, Unsafe.SizeOf<SyncFileInfo>());
        Assert.AreEqual(40, OffsetOf<SyncFileInfo>(nameof(SyncFileInfo.NumFences)));
        Assert.AreEqual(48, OffsetOf<SyncFileInfo>(nameof(SyncFileInfo.SyncFenceInfoPtr)));

        // Exact ioctl encodings verified against Linux headers
        Assert.AreEqual(0x40086200u, DmaBuf.IoctlSync);
        Assert.AreEqual(0xC0086202u, DmaBuf.IoctlExportSyncFile);
        Assert.AreEqual(0xC0303E03u, SyncFile.IoctlMerge);
        Assert.AreEqual(0xC0383E04u, SyncFile.IoctlFileInfo);
        Assert.AreEqual(0xC0406400u, DrmIoctl.Version);
        Assert.AreEqual(0xC010640Cu, DrmIoctl.GetCap);
        Assert.AreEqual(0xC02064B2u, DrmIoctl.ModeCreateDumb);
        Assert.AreEqual(0xC01064B3u, DrmIoctl.ModeMapDumb);
        Assert.AreEqual(0xC00464B4u, DrmIoctl.ModeDestroyDumb);
        Assert.AreEqual(0xC02464BBu, DrmIoctl.ModeCursor2);
        Assert.AreEqual(0xC00C642Du, DrmIoctl.PrimeHandleToFd);
        Assert.AreEqual(0xC00C642Eu, DrmIoctl.PrimeFdToHandle);
        Assert.AreEqual(0x80044501u, Evdev.EviocGVersion);
        Assert.AreEqual(0x80084502u, Evdev.EviocGId);
        Assert.AreEqual(0x40044590u, Evdev.EviocGrab);
        Assert.AreEqual(0x400445A0u, Evdev.EviocSClockId);
        Assert.AreEqual(0x80044509u, Evdev.EviocGProp(4));
        Assert.AreEqual(0x8018450Au, Evdev.EviocGMtSlots(24));
        Assert.AreEqual(0x80604518u, Evdev.EviocGKey(96));
        Assert.AreEqual(0x80084519u, Evdev.EviocGLed(8));

        // Block-device ioctl encodings (linux/fs.h)
        Assert.AreEqual(0x0000125Eu, LinuxBlockDevice.BlkRoGet);
        Assert.AreEqual(0x00000301u, LinuxBlockDevice.HdioGetGeo);
        Assert.AreEqual(0x0000125Fu, LinuxBlockDevice.BlkRrPart);
        Assert.AreEqual(0x00001261u, LinuxBlockDevice.BlkFlsBuf);
        Assert.AreEqual(0x00001268u, LinuxBlockDevice.BlkSszGet);
        Assert.AreEqual(0x80081272u, LinuxBlockDevice.BlkGetSize64);
    }

    [TestMethod]
    public void Timex_MatchesTheKernel()
    {
        Assert.AreEqual(208, Unsafe.SizeOf<KernelTimex>());
        Assert.AreEqual(0, OffsetOf<KernelTimex>(nameof(KernelTimex.Modes)));
        Assert.AreEqual(8, OffsetOf<KernelTimex>(nameof(KernelTimex.Offset)));
        Assert.AreEqual(16, OffsetOf<KernelTimex>(nameof(KernelTimex.Frequency)));
        Assert.AreEqual(24, OffsetOf<KernelTimex>(nameof(KernelTimex.MaxError)));
        Assert.AreEqual(32, OffsetOf<KernelTimex>(nameof(KernelTimex.EstimatedError)));
        Assert.AreEqual(40, OffsetOf<KernelTimex>(nameof(KernelTimex.Status)));
        Assert.AreEqual(48, OffsetOf<KernelTimex>(nameof(KernelTimex.Constant)));
        Assert.AreEqual(56, OffsetOf<KernelTimex>(nameof(KernelTimex.Precision)));
        Assert.AreEqual(64, OffsetOf<KernelTimex>(nameof(KernelTimex.Tolerance)));
        Assert.AreEqual(72, OffsetOf<KernelTimex>(nameof(KernelTimex.Time)));
        Assert.AreEqual(88, OffsetOf<KernelTimex>(nameof(KernelTimex.Tick)));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AlignProbe<T> where T : unmanaged
    {
        public byte Pad;
        public T Value;
        public AlignProbe(byte pad, T value) { Pad = pad; Value = value; }
    }

    [TestMethod]
    public void SigInfo_MatchesLinux64BitAlignment()
    {
        Assert.AreEqual(128, Unsafe.SizeOf<SigInfo>());
        var probe = new AlignProbe<SigInfo>(1, default);
        Assert.AreEqual(1, probe.Pad);
        int align = (int)Marshal.OffsetOf<AlignProbe<SigInfo>>(nameof(AlignProbe<SigInfo>.Value));
        Assert.AreEqual(8, align);
    }
}
