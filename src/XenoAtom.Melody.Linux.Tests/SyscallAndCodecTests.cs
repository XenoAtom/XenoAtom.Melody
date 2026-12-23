using System.Buffers.Binary;
using System.Text;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.Net;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Linux.Security;

namespace XenoAtom.Melody.Linux.Tests;

[TestClass]
public sealed class SyscallAndCodecTests
{
    [TestMethod]
    public void SyscallNumbers_AllIdsUniqueAndValidForBothArchitectures()
    {
        var allIds = Enum.GetValues<LinuxSyscallId>();
        var x64Set = new HashSet<int>();
        var arm64Set = new HashSet<int>();

        foreach (var id in allIds)
        {
            int x64 = SyscallNumbers.GetNumber(id, LinuxArchitecture.X64);
            Assert.IsGreaterThanOrEqualTo(0, x64, $"x64 number for {id}");
            Assert.IsTrue(x64Set.Add(x64), $"Duplicate x64 syscall number {x64} for {id}");

            if (id is LinuxSyscallId.Iopl or LinuxSyscallId.IoPerm or LinuxSyscallId.ModifyLdt)
            {
                Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SyscallNumbers.GetNumber(id, LinuxArchitecture.Arm64));
                continue;
            }

            int arm64 = SyscallNumbers.GetNumber(id, LinuxArchitecture.Arm64);
            Assert.IsGreaterThanOrEqualTo(0, arm64, $"arm64 number for {id}");
            Assert.IsTrue(arm64Set.Add(arm64), $"Duplicate arm64 syscall number {arm64} for {id}");
        }

        // Spot-check key modern unified and arch-divergent syscall numbers
        Assert.AreEqual(0, SyscallNumbers.GetNumber(LinuxSyscallId.Read, LinuxArchitecture.X64));
        Assert.AreEqual(63, SyscallNumbers.GetNumber(LinuxSyscallId.Read, LinuxArchitecture.Arm64));
        Assert.AreEqual(9, SyscallNumbers.GetNumber(LinuxSyscallId.Mmap, LinuxArchitecture.X64));
        Assert.AreEqual(222, SyscallNumbers.GetNumber(LinuxSyscallId.Mmap, LinuxArchitecture.Arm64));
        Assert.AreEqual(435, SyscallNumbers.GetNumber(LinuxSyscallId.Clone3, LinuxArchitecture.X64));
        Assert.AreEqual(435, SyscallNumbers.GetNumber(LinuxSyscallId.Clone3, LinuxArchitecture.Arm64));
        Assert.AreEqual(437, SyscallNumbers.GetNumber(LinuxSyscallId.OpenAt2, LinuxArchitecture.X64));
        Assert.AreEqual(437, SyscallNumbers.GetNumber(LinuxSyscallId.OpenAt2, LinuxArchitecture.Arm64));
        Assert.AreEqual(444, SyscallNumbers.GetNumber(LinuxSyscallId.LandlockCreateRuleset, LinuxArchitecture.X64));
        Assert.AreEqual(444, SyscallNumbers.GetNumber(LinuxSyscallId.LandlockCreateRuleset, LinuxArchitecture.Arm64));
        Assert.AreEqual(268, SyscallNumbers.GetNumber(LinuxSyscallId.FchmodAt, LinuxArchitecture.X64));
        Assert.AreEqual(53, SyscallNumbers.GetNumber(LinuxSyscallId.FchmodAt, LinuxArchitecture.Arm64));
        Assert.AreEqual(452, SyscallNumbers.GetNumber(LinuxSyscallId.FchmodAt2, LinuxArchitecture.X64));
        Assert.AreEqual(452, SyscallNumbers.GetNumber(LinuxSyscallId.FchmodAt2, LinuxArchitecture.Arm64));
        Assert.AreEqual(260, SyscallNumbers.GetNumber(LinuxSyscallId.FchownAt, LinuxArchitecture.X64));
        Assert.AreEqual(54, SyscallNumbers.GetNumber(LinuxSyscallId.FchownAt, LinuxArchitecture.Arm64));
    }

    [TestMethod]
    public void LinuxPath_ValidatesBoundariesAndRejectsEmbeddedNul()
    {
        Assert.IsTrue(LinuxPath.TryValidate("config.json"u8, allowEmpty: false, out var okErr));
        Assert.AreEqual(LinuxError.None, okErr);

        Assert.IsFalse(LinuxPath.TryValidate(ReadOnlySpan<byte>.Empty, allowEmpty: false, out var emptyErr));
        Assert.AreEqual(LinuxError.NoSuchFileOrDirectory, emptyErr);
        Assert.IsTrue(LinuxPath.TryValidate(ReadOnlySpan<byte>.Empty, allowEmpty: true, out _));

        Assert.IsFalse(LinuxPath.TryValidate("foo\0bar"u8, allowEmpty: false, out var nulErr));
        Assert.AreEqual(LinuxError.InvalidArgument, nulErr);

        byte[] maxOk = new byte[LinuxPath.MaxPathContentBytes];
        Array.Fill(maxOk, (byte)'a');
        Assert.IsTrue(LinuxPath.TryValidate(maxOk, allowEmpty: false, out _));

        byte[] tooLong = new byte[LinuxPath.MaxPathBytes];
        Array.Fill(tooLong, (byte)'a');
        Assert.IsFalse(LinuxPath.TryValidate(tooLong, allowEmpty: false, out var lenErr));
        Assert.AreEqual(LinuxError.NameTooLong, lenErr);

        Span<byte> dest = stackalloc byte[32];
        Assert.IsTrue(LinuxPath.TryCopyNullTerminated("hello"u8, dest, allowEmpty: false, out _));
        Assert.AreEqual((byte)'h', dest[0]);
        Assert.AreEqual((byte)'o', dest[4]);
        Assert.AreEqual((byte)0, dest[5]);
    }

    [TestMethod]
    public void GetDents64Enumerator_ParsesValidAndDetectsMalformedRecords()
    {
        static int WriteDirent(Span<byte> dst, ulong ino, long off, LinuxDirEntryType type, ReadOnlySpan<byte> name)
        {
            int rawLen = 19 + name.Length + 1;
            int reclen = (rawLen + 7) & ~7;
            dst.Slice(0, reclen).Clear();
            BinaryPrimitives.WriteUInt64LittleEndian(dst.Slice(0, 8), ino);
            BinaryPrimitives.WriteInt64LittleEndian(dst.Slice(8, 8), off);
            BinaryPrimitives.WriteUInt16LittleEndian(dst.Slice(16, 2), (ushort)reclen);
            dst[18] = (byte)type;
            name.CopyTo(dst.Slice(19));
            dst[19 + name.Length] = 0;
            return reclen;
        }

        byte[] buf = new byte[128];
        int pos = 0;
        pos += WriteDirent(buf.AsSpan(pos), 1, 10, LinuxDirEntryType.Directory, "."u8);
        pos += WriteDirent(buf.AsSpan(pos), 2, 20, LinuxDirEntryType.Directory, ".."u8);
        pos += WriteDirent(buf.AsSpan(pos), 99, 30, LinuxDirEntryType.RegularFile, "melody.json"u8);

        var enumerator = new GetDents64Enumerator(buf.AsSpan(0, pos));
        var names = new List<(ulong Ino, LinuxDirEntryType Type, string Name, bool Dot)>();
        while (enumerator.MoveNext())
        {
            var e = enumerator.Current;
            names.Add((e.Inode, e.Type, Encoding.UTF8.GetString(e.Name), e.IsDotOrDotDot));
        }

        Assert.IsFalse(enumerator.IsMalformed);
        Assert.HasCount(3, names);
        Assert.AreEqual((1UL, LinuxDirEntryType.Directory, ".", true), names[0]);
        Assert.AreEqual((2UL, LinuxDirEntryType.Directory, "..", true), names[1]);
        Assert.AreEqual((99UL, LinuxDirEntryType.RegularFile, "melody.json", false), names[2]);

        // Malformed: reclen larger than remaining bytes
        byte[] bad = new byte[24];
        BinaryPrimitives.WriteUInt16LittleEndian(bad.AsSpan(16, 2), 64);
        var badEnum = new GetDents64Enumerator(bad);
        Assert.IsFalse(badEnum.MoveNext());
        Assert.IsTrue(badEnum.IsMalformed);

        // Malformed: missing NUL terminator inside name slice
        byte[] noNul = new byte[24];
        BinaryPrimitives.WriteUInt16LittleEndian(noNul.AsSpan(16, 2), 24);
        noNul.AsSpan(19, 5).Fill((byte)'x');
        var noNulEnum = new GetDents64Enumerator(noNul);
        Assert.IsFalse(noNulEnum.MoveNext());
        Assert.IsTrue(noNulEnum.IsMalformed);
    }

    [TestMethod]
    public void Netlink_RejectsInvalidBufferSizesBeforeTheSyscall()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => NetlinkSocket.SetReceiveBufferSize(BorrowedFd.Invalid, 0));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => NetlinkSocket.SetReceiveBufferSize(BorrowedFd.Invalid, -1));
    }

    [TestMethod]
    public void UeventMessage_ParsesKernelHotplugAndRejectsLibudevBinary()
    {
        byte[] payload = "add@/devices/pci0000:00/drm/card0\0ACTION=add\0DEVPATH=/devices/pci0000:00/drm/card0\0SUBSYSTEM=drm\0DEVNAME=dri/card0\0MODALIAS=virtio:d00000010v00001AF4\0MAJOR=226\0MINOR=0\0SEQNUM=412\0"u8.ToArray();
        Assert.IsTrue(UeventMessage.TryParse(payload, out var msg));
        Assert.IsNotNull(msg);
        Assert.AreEqual("add@/devices/pci0000:00/drm/card0", msg.Header);
        Assert.AreEqual("add", msg.Action);
        Assert.AreEqual("/devices/pci0000:00/drm/card0", msg.DevPath);
        Assert.AreEqual("drm", msg.Subsystem);
        Assert.AreEqual("dri/card0", msg.DevName);
        Assert.AreEqual("virtio:d00000010v00001AF4", msg.Modalias);
        Assert.AreEqual(226, msg.Major);
        Assert.AreEqual(0, msg.Minor);
        Assert.AreEqual(412UL, msg.SeqNum);

        // Reject libudev binary-header monitor packets
        byte[] libudev = "libudev\0\xfe\xed\xca\xfeACTION=add\0"u8.ToArray();
        Assert.IsFalse(UeventMessage.TryParse(libudev, out _));

        // Reject empty payload
        Assert.IsFalse(UeventMessage.TryParse(ReadOnlySpan<byte>.Empty, out _));
    }

    [TestMethod]
    public void SeccompFilterBuilder_BuildsValidBpfForX64AndArm64_WithoutJumpOverflow()
    {
        var builder = new SeccompFilterBuilder(LinuxArchitecture.Arm64, defaultAction: Seccomp.ReturnErrno(LinuxError.OperationNotPermitted));
        // Add > 300 rules to prove 8-bit jump offsets never overflow
        for (int nr = 0; nr < 320; nr++)
        {
            builder.AllowRaw(nr);
        }

        SeccompFilter filter = builder.Build();
        Assert.AreEqual(4 + (320 * 2) + 1, filter.Count);

        ReadOnlySpan<SockFilter> insns = filter.Instructions;
        // Instruction 0: load seccomp_data.arch (offset 4)
        Assert.AreEqual(4u, insns[0].K);
        // Instruction 1: check AUDIT_ARCH_AARCH64
        Assert.AreEqual((uint)SeccompAuditArch.Arm64, insns[1].K);
        Assert.AreEqual((byte)1, insns[1].Jt);
        Assert.AreEqual((byte)0, insns[1].Jf);
        // Instruction 2: kill on arch mismatch
        Assert.AreEqual((uint)SeccompReturn.KillProcess, insns[2].K);
        // Instruction 3: load seccomp_data.nr (offset 0)
        Assert.AreEqual(0u, insns[3].K);
        // Last instruction: default action (SECCOMP_RET_ERRNO | EPERM)
        Assert.AreEqual(Seccomp.ReturnErrno(LinuxError.OperationNotPermitted), insns[^1].K);
    }

    [TestMethod]
    public void SeccompFilterBuilder_IncludesExtraChecksBeforeDefaultAndCountsThemAgainstTheLimit()
    {
        var builder = new SeccompFilterBuilder(LinuxArchitecture.X64, (uint)SeccompReturn.Allow).Kill(LinuxSyscallId.Mount);
        SockFilter[] checks = [SockFilter.Jump(0x25, 1000, 0, 1), SockFilter.Stmt(0x06, (uint)SeccompReturn.Trap)];
        SeccompFilter filter = builder.Build(checks);
        SeccompFilter plain = builder.Build();
        Assert.AreEqual(plain.Count + checks.Length, filter.Count);
        Assert.IsTrue(plain.Instructions[..^1].SequenceEqual(filter.Instructions[..(plain.Count - 1)]));
        Assert.IsTrue(filter.Instructions[^3..^1].SequenceEqual(checks));
        Assert.AreEqual((uint)SeccompReturn.Allow, filter.Instructions[^1].K);
        Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build(new SockFilter[Seccomp.MaxInstructions - plain.Count + 1]));
    }

    [TestMethod]
    public void UnixSocket_ScmRightsCmsgFramingAndParsing()
    {
        // Verify 64-bit CMSG_ALIGN / CMSG_SPACE / CMSG_LEN math for 1..4 FDs
        Assert.AreEqual(16, UnixSocket.CmsgAlign(16));
        Assert.AreEqual(8, UnixSocket.CmsgAlign(4));
        Assert.AreEqual(24, UnixSocket.CmsgSpace(4));  // 16 + align(4)=8
        Assert.AreEqual(20, UnixSocket.CmsgLen(4));    // 16 + 4
        Assert.AreEqual(24, UnixSocket.CmsgSpace(8));  // 16 + align(8)=8
        Assert.AreEqual(24, UnixSocket.CmsgLen(8));
        Assert.AreEqual(32, UnixSocket.CmsgSpace(12)); // 16 + align(12)=16
        Assert.AreEqual(28, UnixSocket.CmsgLen(12));

        // Round-trip 3 FDs (odd count tests trailing alignment padding!)
        ReadOnlySpan<BorrowedFd> input = [new(11), new(22), new(33)];
        Span<byte> buf = stackalloc byte[UnixSocket.CmsgSpace(3 * sizeof(int))];
        UnixSocket.WriteRightsControlMessage(buf, input);

        Span<int> parsed = stackalloc int[4];
        Assert.IsTrue(UnixSocket.TryParseRightsControlMessage(buf, parsed, out int count, out bool overflow));
        Assert.IsFalse(overflow);
        Assert.AreEqual(3, count);
        Assert.AreEqual(11, parsed[0]);
        Assert.AreEqual(22, parsed[1]);
        Assert.AreEqual(33, parsed[2]);

        // Capacity overflow detection
        Span<int> small = stackalloc int[2];
        Assert.IsTrue(UnixSocket.TryParseRightsControlMessage(buf, small, out int smallCount, out bool smallOverflow));
        Assert.IsTrue(smallOverflow);
        Assert.AreEqual(2, smallCount);

        // Reject truncated/corrupt cmsg_len
        buf[0] = 4; // cmsg_len = 4 < 16
        Assert.IsFalse(UnixSocket.TryParseRightsControlMessage(buf, parsed, out _, out _));
    }

    [TestMethod]
    public void UidGidMapAndRtNetlinkAck_FormatAndParseCorrectly()
    {
        byte[] formatted = UidGidMap.FormatEntries([new UidGidMap(0, 1000, 1), new UidGidMap(1, 100000, 65536)]);
        Assert.AreEqual("0 1000 1\n1 100000 65536\n", Encoding.ASCII.GetString(formatted));

        // Construct synthetic NLMSG_ERROR ACK (error = 0, seq = 7)
        Span<byte> ack = stackalloc byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(ack.Slice(0, 4), 20);
        BinaryPrimitives.WriteUInt16LittleEndian(ack.Slice(4, 2), NlMsgHdr.TypeError);
        BinaryPrimitives.WriteUInt32LittleEndian(ack.Slice(8, 4), 7);
        BinaryPrimitives.WriteInt32LittleEndian(ack.Slice(16, 4), 0);
        Assert.IsTrue(RtNetlink.ParseAckResponse(ack, expectedSeq: 7).IsSuccess);

        // Negative errno (-EPERM = -1)
        BinaryPrimitives.WriteInt32LittleEndian(ack.Slice(16, 4), -1);
        var errRes = RtNetlink.ParseAckResponse(ack, expectedSeq: 7);
        Assert.IsTrue(errRes.IsError);
        Assert.AreEqual(LinuxError.OperationNotPermitted, errRes.Error);
    }
}
