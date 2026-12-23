using System.Runtime.InteropServices;
using System.Text;

namespace XenoAtom.Melody.Linux.Process;

/// <summary>
/// Linux <c>prlimit64(2)</c> resource identifiers (identical on <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
public enum RLimitResource : uint
{
    /// <summary>CPU time in seconds (<c>RLIMIT_CPU</c>).</summary>
    Cpu = 0,
    /// <summary>Maximum file size (<c>RLIMIT_FSIZE</c>).</summary>
    FileSize = 1,
    /// <summary>Max data segment size (<c>RLIMIT_DATA</c>).</summary>
    Data = 2,
    /// <summary>Max stack size (<c>RLIMIT_STACK</c>).</summary>
    Stack = 3,
    /// <summary>Max core file size (<c>RLIMIT_CORE</c>).</summary>
    Core = 4,
    /// <summary>Max resident set size (<c>RLIMIT_RSS</c>).</summary>
    Rss = 5,
    /// <summary>Max number of processes (<c>RLIMIT_NPROC</c>).</summary>
    NProc = 6,
    /// <summary>Max number of open file descriptors (<c>RLIMIT_NOFILE</c>).</summary>
    NoFile = 7,
    /// <summary>Max locked-in-memory address space (<c>RLIMIT_MEMLOCK</c>).</summary>
    MemLock = 8,
    /// <summary>Max virtual address space (<c>RLIMIT_AS</c>).</summary>
    AddressSpace = 9,
    /// <summary>Max POSIX message queue bytes (<c>RLIMIT_MSGQUEUE</c>).</summary>
    MsgQueue = 12,
}

/// <summary>
/// Linux kernel UAPI <c>struct rlimit64</c> (16 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct RLimit64
{
    /// <summary>Unlimited resource limit value (<c>RLIM64_INFINITY</c>).</summary>
    public const ulong Infinity = ulong.MaxValue;

    /// <summary>Soft limit (<c>rlim_cur</c>).</summary>
    public ulong Soft;

    /// <summary>Hard limit (<c>rlim_max</c>).</summary>
    public ulong Hard;
}

/// <summary>
/// Reboot commands for <c>reboot(2)</c>.
/// </summary>
public enum RebootCommand : uint
{
    /// <summary>Restart system immediately (<c>LINUX_REBOOT_CMD_RESTART</c>).</summary>
    Restart = 0x01234567u,
    /// <summary>Halt system (<c>LINUX_REBOOT_CMD_HALT</c>).</summary>
    Halt = 0xCDEF0123u,
    /// <summary>Power off system (<c>LINUX_REBOOT_CMD_POWER_OFF</c>).</summary>
    PowerOff = 0x4321FEDCu,
    /// <summary>Disable Ctrl-Alt-Del reboot and send SIGINT to PID 1 (<c>LINUX_REBOOT_CMD_CAD_OFF</c>).</summary>
    CadOff = 0x00000000u,
    /// <summary>Enable Ctrl-Alt-Del immediate reboot (<c>LINUX_REBOOT_CMD_CAD_ON</c>).</summary>
    CadOn = 0x89ABCDEFu,
}

/// <summary>
/// Flags for <c>getrandom(2)</c>.
/// </summary>
[Flags]
public enum GetRandomFlags : uint
{
    /// <summary>Default blocking until kernel CSPRNG is initialized.</summary>
    None = 0,
    /// <summary>Return <c>EAGAIN</c> instead of blocking if CSPRNG is not yet initialized (<c>GRND_NONBLOCK</c>).</summary>
    NonBlocking = 0x0001u,
    /// <summary>Use random source (<c>GRND_RANDOM</c>).</summary>
    Random = 0x0002u,
    /// <summary>Return non-cryptographic entropy if pool is uninitialized (<c>GRND_INSECURE</c>).</summary>
    Insecure = 0x0004u,
}

/// <summary>
/// Parsed kernel identification returned by <c>uname(2)</c>.
/// </summary>
public readonly record struct UtsName(
    string SysName,
    string NodeName,
    string Release,
    string Version,
    string Machine,
    string DomainName);

/// <summary>
/// Linux kernel UAPI <c>struct sysinfo</c> (112 bytes on 64-bit <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct LinuxSysInfo
{
    /// <summary>Seconds since boot (<c>uptime</c>).</summary>
    public long Uptime;
    /// <summary>1-minute load average (<c>loads[0]</c>).</summary>
    public ulong Load1;
    /// <summary>5-minute load average (<c>loads[1]</c>).</summary>
    public ulong Load5;
    /// <summary>15-minute load average (<c>loads[2]</c>).</summary>
    public ulong Load15;
    /// <summary>Total usable main memory size in <see cref="MemUnit"/> units (<c>totalram</c>).</summary>
    public ulong TotalRam;
    /// <summary>Available memory size in <see cref="MemUnit"/> units (<c>freeram</c>).</summary>
    public ulong FreeRam;
    /// <summary>Shared memory size (<c>sharedram</c>).</summary>
    public ulong SharedRam;
    /// <summary>Buffer memory size (<c>bufferram</c>).</summary>
    public ulong BufferRam;
    /// <summary>Total swap space (<c>totalswap</c>).</summary>
    public ulong TotalSwap;
    /// <summary>Free swap space (<c>freeswap</c>).</summary>
    public ulong FreeSwap;
    /// <summary>Number of current processes (<c>procs</c>).</summary>
    public ushort Procs;
    private ushort _pad;
    private uint _padAlign;
    /// <summary>Total high memory size (<c>totalhigh</c>).</summary>
    public ulong TotalHigh;
    /// <summary>Available high memory size (<c>freehigh</c>).</summary>
    public ulong FreeHigh;
    /// <summary>Memory unit size in bytes (<c>mem_unit</c>).</summary>
    public uint MemUnit;
    private uint _tailPad;
}

/// <summary>
/// Process identity, <c>prctl</c>, namespace, resource limit, system information, entropy, and shutdown syscalls.
/// </summary>
public static unsafe class LinuxProcess
{
    private const uint RebootMagic1 = 0xFEE1DEADu;
    private const uint RebootMagic2 = 0x28121969u;

    private const int PrSetPDeathSig = 1;
    private const int PrGetDumpable = 3;
    private const int PrSetDumpable = 4;
    private const int PrSetNoNewPrivs = 38;
    private const int PrGetNoNewPrivs = 39;

    /// <summary>Returns the current process ID via <c>getpid(2)</c>.</summary>
    public static int GetPid() => (int)LinuxSyscall.Syscall0(LinuxSyscallId.GetPid);

    /// <summary>Returns the parent process ID via <c>getppid(2)</c>.</summary>
    public static int GetPPid() => (int)LinuxSyscall.Syscall0(LinuxSyscallId.GetPPid);

    /// <summary>Returns the calling thread ID via <c>gettid(2)</c>.</summary>
    public static int GetTid() => (int)LinuxSyscall.Syscall0(LinuxSyscallId.GetTid);

    /// <summary>Returns the real user ID via <c>getuid(2)</c>.</summary>
    public static uint GetUid() => (uint)LinuxSyscall.Syscall0(LinuxSyscallId.GetUid);

    /// <summary>Returns the effective user ID via <c>geteuid(2)</c>.</summary>
    public static uint GetEuid() => (uint)LinuxSyscall.Syscall0(LinuxSyscallId.GetEuid);

    /// <summary>Returns the real group ID via <c>getgid(2)</c>.</summary>
    public static uint GetGid() => (uint)LinuxSyscall.Syscall0(LinuxSyscallId.GetGid);

    /// <summary>Returns the effective group ID via <c>getegid(2)</c>.</summary>
    public static uint GetEgid() => (uint)LinuxSyscall.Syscall0(LinuxSyscallId.GetEgid);

    /// <summary>Invokes raw <c>prctl(2)</c>.</summary>
    public static LinuxResult<nint> Prctl(int option, nuint arg2 = 0, nuint arg3 = 0, nuint arg4 = 0, nuint arg5 = 0)
    {
        nint raw = LinuxSyscall.Syscall5(
            LinuxSyscallId.Prctl,
            option,
            (nint)arg2,
            (nint)arg3,
            (nint)arg4,
            (nint)arg5);
        return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<nint>.Success(raw);
    }

    /// <summary>Sets <c>PR_SET_NO_NEW_PRIVS</c> on the calling thread.</summary>
    public static LinuxResult SetNoNewPrivs()
    {
        var r = Prctl(PrSetNoNewPrivs, 1);
        return r.IsError ? r.Error : LinuxResult.Success;
    }

    /// <summary>Queries whether <c>PR_GET_NO_NEW_PRIVS</c> is enabled on the calling thread.</summary>
    public static LinuxResult<bool> GetNoNewPrivs()
    {
        var r = Prctl(PrGetNoNewPrivs);
        return r.IsError ? r.Error : LinuxResult<bool>.Success(r.Value != 0);
    }

    /// <summary>Sets the parent-death signal via <c>PR_SET_PDEATHSIG</c>.</summary>
    public static LinuxResult SetParentDeathSignal(int signal)
    {
        var r = Prctl(PrSetPDeathSig, (nuint)signal);
        return r.IsError ? r.Error : LinuxResult.Success;
    }

    /// <summary>Gets the process dumpable flag via <c>PR_GET_DUMPABLE</c>.</summary>
    public static LinuxResult<int> GetDumpable()
    {
        var r = Prctl(PrGetDumpable);
        return r.IsError ? r.Error : LinuxResult<int>.Success((int)r.Value);
    }

    /// <summary>Sets the process dumpable flag via <c>PR_SET_DUMPABLE</c>.</summary>
    public static LinuxResult SetDumpable(bool dumpable)
    {
        var r = Prctl(PrSetDumpable, dumpable ? 1u : 0u);
        return r.IsError ? r.Error : LinuxResult.Success;
    }

    /// <summary>Gets a resource limit of this process via <c>prlimit64(2)</c>.</summary>
    public static LinuxResult<RLimitEntry> GetRLimit(RLimitResource resource)
    {
        ulong* limit = stackalloc ulong[2]; // struct rlimit64: the soft limit, then the hard one
        nint raw = LinuxSyscall.Syscall4(LinuxSyscallId.PRLimit64, 0, (nint)(uint)resource, 0, (nint)limit);
        return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<RLimitEntry>.Success(new RLimitEntry(resource, limit[0], limit[1]));
    }

    /// <summary>Sets a resource limit of this process via <c>prlimit64(2)</c>. A child inherits it, unless <see cref="SpawnOptions.RLimits"/> has another one.</summary>
    public static LinuxResult SetRLimit(RLimitEntry entry)
    {
        ulong* limit = stackalloc ulong[2];
        (limit[0], limit[1]) = (entry.SoftLimit, entry.HardLimit);
        return LinuxResult.FromRaw(LinuxSyscall.Syscall4(LinuxSyscallId.PRLimit64, 0, (nint)(uint)entry.Resource, (nint)limit, 0));
    }

    /// <summary>Disassociates parts of the process execution context via <c>unshare(2)</c>.</summary>
    public static LinuxResult Unshare(CloneFlags flags) =>
        LinuxResult.FromRaw(LinuxSyscall.Syscall1(LinuxSyscallId.Unshare, (nint)(ulong)flags));

    /// <summary>Reassociates the calling thread with a namespace referenced by <paramref name="fd"/> via <c>setns(2)</c>.</summary>
    public static LinuxResult SetNs(BorrowedFd fd, CloneFlags nsType = CloneFlags.None) =>
        LinuxResult.FromRaw(LinuxSyscall.Syscall2(LinuxSyscallId.SetNs, fd.RawFd, (nint)(ulong)nsType));

    /// <summary>Gets the resource limit for <paramref name="pid"/> (<c>0</c> = calling process) via <c>prlimit64(2)</c>.</summary>
    public static LinuxResult<RLimit64> GetRLimit(RLimitResource resource, int pid = 0)
    {
        RLimit64 current = default;
        nint raw = LinuxSyscall.Syscall4(LinuxSyscallId.PRLimit64, pid, (nint)(uint)resource, 0, (nint)(&current));
        return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<RLimit64>.Success(current);
    }

    /// <summary>Sets the resource limit for <paramref name="pid"/> (<c>0</c> = calling process) via <c>prlimit64(2)</c>.</summary>
    public static LinuxResult SetRLimit(RLimitResource resource, RLimit64 newLimit, int pid = 0)
    {
        nint raw = LinuxSyscall.Syscall4(LinuxSyscallId.PRLimit64, pid, (nint)(uint)resource, (nint)(&newLimit), 0);
        return LinuxResult.FromRaw(raw);
    }

    /// <summary>Invokes <c>reboot(2)</c> with standard Linux magic values.</summary>
    public static LinuxResult Reboot(RebootCommand command) =>
        LinuxResult.FromRaw(LinuxSyscall.Syscall4(
            LinuxSyscallId.Reboot,
            unchecked((nint)RebootMagic1),
            unchecked((nint)RebootMagic2),
            unchecked((nint)(uint)command),
            0));

    /// <summary>Retrieves kernel and host identification via <c>uname(2)</c>.</summary>
    public static LinuxResult<UtsName> Uname()
    {
        byte* buf = stackalloc byte[390]; // 6 * 65 bytes
        new Span<byte>(buf, 390).Clear();
        nint raw = LinuxSyscall.Syscall1(LinuxSyscallId.Uname, (nint)buf);
        if (LinuxError.TryGetError(raw, out var err))
        {
            return err;
        }

        ReadOnlySpan<byte> span = new(buf, 390);
        return LinuxResult<UtsName>.Success(new UtsName(
            DecodeField(span.Slice(0, 65)),
            DecodeField(span.Slice(65, 65)),
            DecodeField(span.Slice(130, 65)),
            DecodeField(span.Slice(195, 65)),
            DecodeField(span.Slice(260, 65)),
            DecodeField(span.Slice(325, 65))));
    }

    /// <summary>Changes the host name of the UTS namespace of the caller via <c>sethostname(2)</c>, which needs <c>CAP_SYS_ADMIN</c>.</summary>
    /// <param name="name">The name in UTF-8, without a zero at the end. Linux accepts at most 64 bytes.</param>
    public static LinuxResult SetHostName(ReadOnlySpan<byte> name)
    {
        fixed (byte* pointer = name)
        {
            return LinuxResult.FromRaw(LinuxSyscall.Syscall2(LinuxSyscallId.SetHostName, (nint)pointer, name.Length));
        }
    }

    /// <summary>Retrieves global system memory, uptime, and load statistics via <c>sysinfo(2)</c>.</summary>
    public static LinuxResult<LinuxSysInfo> SysInfo()
    {
        LinuxSysInfo info = default;
        nint raw = LinuxSyscall.Syscall1(LinuxSyscallId.SysInfo, (nint)(&info));
        return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<LinuxSysInfo>.Success(info);
    }

    /// <summary>Fills <paramref name="buffer"/> with kernel cryptographic random bytes via <c>getrandom(2)</c>.</summary>
    public static LinuxResult<int> GetRandom(Span<byte> buffer, GetRandomFlags flags = GetRandomFlags.None)
    {
        if (buffer.IsEmpty)
        {
            return LinuxResult<int>.Success(0);
        }

        fixed (byte* p = buffer)
        {
            nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.GetRandom, (nint)p, buffer.Length, (nint)(uint)flags);
            return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<int>.Success((int)raw);
        }
    }

    private static string DecodeField(ReadOnlySpan<byte> field)
    {
        int nul = field.IndexOf((byte)0);
        ReadOnlySpan<byte> trimmed = nul >= 0 ? field.Slice(0, nul) : field;
        return Encoding.UTF8.GetString(trimmed);
    }
}
