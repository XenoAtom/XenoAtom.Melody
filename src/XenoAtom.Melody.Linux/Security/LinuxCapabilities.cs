using System.Runtime.InteropServices;
using XenoAtom.Melody.Linux.Process;

namespace XenoAtom.Melody.Linux.Security;

/// <summary>
/// Linux kernel capability numbers (<c>CAP_*</c> from <c>&lt;linux/capability.h&gt;</c>).
/// </summary>
public enum LinuxCapability : uint
{
    /// <summary><c>CAP_CHOWN</c> (0)</summary>
    Chown = 0,
    /// <summary><c>CAP_DAC_OVERRIDE</c> (1)</summary>
    DacOverride = 1,
    /// <summary><c>CAP_DAC_READ_SEARCH</c> (2)</summary>
    DacReadSearch = 2,
    /// <summary><c>CAP_FOWNER</c> (3)</summary>
    FOwner = 3,
    /// <summary><c>CAP_FSETID</c> (4)</summary>
    FSetId = 4,
    /// <summary><c>CAP_KILL</c> (5)</summary>
    Kill = 5,
    /// <summary><c>CAP_SETGID</c> (6)</summary>
    SetGid = 6,
    /// <summary><c>CAP_SETUID</c> (7)</summary>
    SetUid = 7,
    /// <summary><c>CAP_SETPCAP</c> (8)</summary>
    SetPCap = 8,
    /// <summary><c>CAP_NET_BIND_SERVICE</c> (10)</summary>
    NetBindService = 10,
    /// <summary><c>CAP_NET_ADMIN</c> (12)</summary>
    NetAdmin = 12,
    /// <summary><c>CAP_NET_RAW</c> (13)</summary>
    NetRaw = 13,
    /// <summary><c>CAP_IPC_LOCK</c> (14)</summary>
    IpcLock = 14,
    /// <summary><c>CAP_SYS_MODULE</c> (16)</summary>
    SysModule = 16,
    /// <summary><c>CAP_SYS_RAWIO</c> (17)</summary>
    SysRawIo = 17,
    /// <summary><c>CAP_SYS_CHROOT</c> (18)</summary>
    SysChroot = 18,
    /// <summary><c>CAP_SYS_PTRACE</c> (19)</summary>
    SysPtrace = 19,
    /// <summary><c>CAP_SYS_ADMIN</c> (21)</summary>
    SysAdmin = 21,
    /// <summary><c>CAP_SYS_BOOT</c> (22)</summary>
    SysBoot = 22,
    /// <summary><c>CAP_SYS_NICE</c> (23)</summary>
    SysNice = 23,
    /// <summary><c>CAP_SYS_RESOURCE</c> (24)</summary>
    SysResource = 24,
    /// <summary><c>CAP_SYS_TIME</c> (25)</summary>
    SysTime = 25,
    /// <summary><c>CAP_MKNOD</c> (27)</summary>
    MkNod = 27,
    /// <summary><c>CAP_AUDIT_WRITE</c> (29)</summary>
    AuditWrite = 29,
    /// <summary><c>CAP_SETFCAP</c> (31)</summary>
    SetFCap = 31,
    /// <summary><c>CAP_BPF</c> (39)</summary>
    Bpf = 39,
    /// <summary><c>CAP_CHECKPOINT_RESTORE</c> (40)</summary>
    CheckpointRestore = 40,
}

/// <summary>
/// Represents the 64-bit effective, permitted, and inheritable Linux capability bitmasks.
/// </summary>
public readonly record struct CapabilitySet(ulong Effective, ulong Permitted, ulong Inheritable)
{
    /// <summary>Empty capability set with no capabilities.</summary>
    public static readonly CapabilitySet Empty = new(0, 0, 0);

    /// <summary>Returns the single-bit mask for <paramref name="capability"/>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The capability number does not fit the 64-bit set.</exception>
    public static ulong Bit(LinuxCapability capability)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)capability, 64u);
        return 1UL << (int)capability;
    }

    /// <summary>Checks whether <paramref name="capability"/> is present in <see cref="Effective"/>.</summary>
    public bool HasEffective(LinuxCapability capability) => (Effective & Bit(capability)) != 0;

    /// <summary>Checks whether <paramref name="capability"/> is present in <see cref="Permitted"/>.</summary>
    public bool HasPermitted(LinuxCapability capability) => (Permitted & Bit(capability)) != 0;
}

/// <summary>
/// Linux kernel UAPI <c>struct __user_cap_header_struct</c> (8 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct CapUserHeader
{
    /// <summary>Capability ABI version (<c>_LINUX_CAPABILITY_VERSION_3 = 0x20080522</c>).</summary>
    public uint Version;
    /// <summary>Target PID (<c>0</c> = calling thread).</summary>
    public int Pid;
}

/// <summary>
/// Linux kernel UAPI <c>struct __user_cap_data_struct</c> (12 bytes; two entries form a 64-bit v3 set).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct CapUserData
{
    /// <summary>Effective capabilities 32-bit word.</summary>
    public uint Effective;
    /// <summary>Permitted capabilities 32-bit word.</summary>
    public uint Permitted;
    /// <summary>Inheritable capabilities 32-bit word.</summary>
    public uint Inheritable;
}

/// <summary>
/// Linux process capability wrappers (<c>capget</c>, <c>capset</c>, bounding set drop, ambient clear).
/// Distinct from Melody OS capability policy.
/// </summary>
public static unsafe class LinuxCapabilities
{
    /// <summary>Linux capability ABI v3 constant (<c>_LINUX_CAPABILITY_VERSION_3</c>).</summary>
    public const uint Version3 = 0x20080522u;

    private const int PrCapBSetDrop = 24;
    private const int PrCapAmbient = 47;
    private const nuint PrCapAmbientClearAll = 4;

    /// <summary>Queries the effective, permitted, and inheritable capability sets via <c>capget(2)</c>.</summary>
    public static LinuxResult<CapabilitySet> CapGet(int pid = 0)
    {
        var hdr = new CapUserHeader { Version = Version3, Pid = pid };
        CapUserData* data = stackalloc CapUserData[2];
        data[0] = default;
        data[1] = default;

        nint raw = LinuxSyscall.Syscall2(LinuxSyscallId.CapGet, (nint)(&hdr), (nint)data);
        if (LinuxError.TryGetError(raw, out var err))
        {
            return err;
        }

        ulong eff = data[0].Effective | ((ulong)data[1].Effective << 32);
        ulong prm = data[0].Permitted | ((ulong)data[1].Permitted << 32);
        ulong inh = data[0].Inheritable | ((ulong)data[1].Inheritable << 32);
        return LinuxResult<CapabilitySet>.Success(new CapabilitySet(eff, prm, inh));
    }

    /// <summary>Sets the calling thread's effective, permitted, and inheritable capabilities via <c>capset(2)</c>.</summary>
    public static LinuxResult CapSet(CapabilitySet set, int pid = 0)
    {
        var hdr = new CapUserHeader { Version = Version3, Pid = pid };
        CapUserData* data = stackalloc CapUserData[2];
        data[0] = new CapUserData
        {
            Effective = (uint)(set.Effective & 0xFFFFFFFFUL),
            Permitted = (uint)(set.Permitted & 0xFFFFFFFFUL),
            Inheritable = (uint)(set.Inheritable & 0xFFFFFFFFUL),
        };
        data[1] = new CapUserData
        {
            Effective = (uint)(set.Effective >> 32),
            Permitted = (uint)(set.Permitted >> 32),
            Inheritable = (uint)(set.Inheritable >> 32),
        };

        return LinuxResult.FromRaw(LinuxSyscall.Syscall2(LinuxSyscallId.CapSet, (nint)(&hdr), (nint)data));
    }

    /// <summary>Drops a single capability from the bounding set via <c>prctl(PR_CAPBSET_DROP)</c>.</summary>
    public static LinuxResult DropBounding(LinuxCapability capability)
    {
        var res = LinuxProcess.Prctl(PrCapBSetDrop, (nuint)(uint)capability);
        return res.IsError ? res.Error : LinuxResult.Success;
    }

    /// <summary>
    /// Drops every capability not present in <paramref name="keepMask"/> from the calling thread's bounding set.
    /// Stops cleanly when reaching past the kernel's <c>CAP_LAST_CAP</c> (<c>EINVAL</c>).
    /// </summary>
    public static LinuxResult DropBoundingSet(ulong keepMask = 0)
    {
        for (uint cap = 0; cap < 64u; cap++)
        {
            if ((keepMask & (1UL << (int)cap)) != 0)
            {
                continue;
            }

            var res = LinuxProcess.Prctl(PrCapBSetDrop, cap);
            if (res.IsError)
            {
                if (res.Error == LinuxError.InvalidArgument)
                {
                    break;
                }

                return res.Error;
            }
        }

        return LinuxResult.Success;
    }

    /// <summary>Clears all ambient capabilities via <c>prctl(PR_CAP_AMBIENT, PR_CAP_AMBIENT_CLEAR_ALL)</c>.</summary>
    public static LinuxResult ClearAmbient()
    {
        var res = LinuxProcess.Prctl(PrCapAmbient, PrCapAmbientClearAll);
        return res.IsError ? res.Error : LinuxResult.Success;
    }
}
