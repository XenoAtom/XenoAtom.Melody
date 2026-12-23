using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.Security;

/// <summary>
/// Linux audit architecture constants checked in seccomp BPF filters (<c>seccomp_data.arch</c>).
/// </summary>
public enum SeccompAuditArch : uint
{
    /// <summary>64-bit x86 (<c>AUDIT_ARCH_X86_64</c>).</summary>
    X64 = 0xC000003Eu,
    /// <summary>64-bit ARM (<c>AUDIT_ARCH_AARCH64</c>).</summary>
    Arm64 = 0xC00000B7u,
}

/// <summary>
/// Seccomp BPF return actions (<c>SECCOMP_RET_*</c>).
/// </summary>
public enum SeccompReturn : uint
{
    /// <summary>Kill the entire process immediately (<c>SECCOMP_RET_KILL_PROCESS</c>).</summary>
    KillProcess = 0x80000000u,
    /// <summary>Kill only the offending thread (<c>SECCOMP_RET_KILL_THREAD</c>).</summary>
    KillThread = 0x00000000u,
    /// <summary>Deliver <c>SIGSYS</c> (<c>SECCOMP_RET_TRAP</c>).</summary>
    Trap = 0x00030000u,
    /// <summary>Return an errno (combine with errno in low 16 bits via <see cref="Seccomp.ReturnErrno"/>).</summary>
    Errno = 0x00050000u,
    /// <summary>Notify a ptrace tracer (<c>SECCOMP_RET_TRACE</c>).</summary>
    Trace = 0x7FF00000u,
    /// <summary>Allow and log the syscall (<c>SECCOMP_RET_LOG</c>).</summary>
    Log = 0x7FFC0000u,
    /// <summary>Allow the syscall (<c>SECCOMP_RET_ALLOW</c>).</summary>
    Allow = 0x7FFF0000u,
}

/// <summary>
/// Flags for <c>seccomp(SECCOMP_SET_MODE_FILTER, ...)</c>.
/// </summary>
[Flags]
public enum SeccompFilterFlags : uint
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>Synchronize filter across all threads in the thread group (<c>SECCOMP_FILTER_FLAG_TSYNC</c>).</summary>
    ThreadSync = 1u << 0,
    /// <summary>Log all non-allow actions (<c>SECCOMP_FILTER_FLAG_LOG</c>).</summary>
    Log = 1u << 1,
    /// <summary>Disable speculative store bypass mitigation (<c>SECCOMP_FILTER_FLAG_SPEC_ALLOW</c>).</summary>
    SpecAllow = 1u << 2,
}

/// <summary>
/// Linux kernel UAPI <c>struct sock_filter</c> (8 bytes, identical on <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public readonly struct SockFilter
{
    /// <summary>BPF opcode (<c>code</c>).</summary>
    public readonly ushort Code;
    /// <summary>Jump offset if true (<c>jt</c>).</summary>
    public readonly byte Jt;
    /// <summary>Jump offset if false (<c>jf</c>).</summary>
    public readonly byte Jf;
    /// <summary>Generic multiuse constant (<c>k</c>).</summary>
    public readonly uint K;

    /// <summary>Initializes a new classic BPF instruction.</summary>
    public SockFilter(ushort code, byte jt, byte jf, uint k)
    {
        Code = code;
        Jt = jt;
        Jf = jf;
        K = k;
    }

    /// <summary>Creates a <c>BPF_STMT(code, k)</c> instruction.</summary>
    public static SockFilter Stmt(ushort code, uint k) => new(code, 0, 0, k);

    /// <summary>Creates a <c>BPF_JUMP(code, k, jt, jf)</c> instruction.</summary>
    public static SockFilter Jump(ushort code, uint k, byte jt, byte jf) => new(code, jt, jf, k);
}

/// <summary>
/// Linux kernel UAPI <c>struct sock_fprog</c> (16 bytes on 64-bit platforms).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct SockFprog
{
    /// <summary>Number of BPF instructions (<c>len</c>).</summary>
    public ushort Len;
    private ushort _pad0;
    private uint _pad1;
    /// <summary>Pointer to the <see cref="SockFilter"/> instruction array (<c>filter</c>).</summary>
    public nint Filter;
}

/// <summary>
/// Linux kernel UAPI <c>struct seccomp_data</c> (64 bytes, identical on <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public unsafe struct SeccompData
{
    /// <summary>System call number (<c>nr</c>, offset 0).</summary>
    public int Nr;
    /// <summary>Audit architecture (<c>arch</c>, offset 4).</summary>
    public uint Arch;
    /// <summary>CPU instruction pointer (<c>instruction_pointer</c>, offset 8).</summary>
    public ulong InstructionPointer;
    /// <summary>Up to 6 system call arguments (<c>args[6]</c>, offset 16).</summary>
    public fixed ulong Args[6];
}

/// <summary>
/// Immutable compiled classic BPF seccomp filter program.
/// </summary>
public sealed class SeccompFilter
{
    private readonly SockFilter[] _instructions;

    /// <summary>
    /// Initializes a new <see cref="SeccompFilter"/> from a validated BPF instruction array.
    /// </summary>
    /// <param name="instructions">Classic BPF instruction sequence (1 to 4096 instructions).</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="instructions"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when instruction count is 0 or exceeds 4096.</exception>
    public SeccompFilter(SockFilter[] instructions)
    {
        ArgumentNullException.ThrowIfNull(instructions);
        if (instructions.Length is 0 or > Seccomp.MaxInstructions)
        {
            throw new ArgumentOutOfRangeException(
                nameof(instructions),
                $"Seccomp BPF filter must contain between 1 and {Seccomp.MaxInstructions} instructions.");
        }

        _instructions = (SockFilter[])instructions.Clone();
    }

    /// <summary>Gets the number of BPF instructions in this filter.</summary>
    public int Count => _instructions.Length;

    /// <summary>Gets a read-only view of the compiled BPF instructions.</summary>
    public ReadOnlySpan<SockFilter> Instructions => _instructions;
}

/// <summary>
/// Ergonomic builder for classic BPF seccomp filters with strict architecture validation.
/// </summary>
public sealed class SeccompFilterBuilder
{
    // Classic BPF opcodes (from <linux/bpf_common.h>)
    private const ushort BpfLd = 0x00;
    private const ushort BpfW = 0x00;
    private const ushort BpfAbs = 0x20;
    private const ushort BpfJmp = 0x05;
    private const ushort BpfJeq = 0x10;
    private const ushort BpfK = 0x00;
    private const ushort BpfRet = 0x06;

    private const uint OffsetNr = 0;
    private const uint OffsetArch = 4;

    private readonly LinuxArchitecture _architecture;
    private readonly uint _defaultAction;
    private readonly uint _archMismatchAction;
    private readonly Dictionary<int, uint> _rules = new();

    /// <summary>
    /// Initializes a new <see cref="SeccompFilterBuilder"/> targeting <paramref name="architecture"/>.
    /// </summary>
    /// <param name="architecture">Target Linux architecture whose <c>AUDIT_ARCH_*</c> and syscall numbers are encoded.</param>
    /// <param name="defaultAction">Default seccomp return value for syscalls with no explicit rule.</param>
    /// <param name="archMismatchAction">Action returned when <c>seccomp_data.arch</c> does not match <paramref name="architecture"/>.</param>
    public SeccompFilterBuilder(
        LinuxArchitecture architecture,
        uint defaultAction = (uint)SeccompReturn.KillProcess,
        uint archMismatchAction = (uint)SeccompReturn.KillProcess)
    {
        if (architecture is not (LinuxArchitecture.X64 or LinuxArchitecture.Arm64))
        {
            throw new ArgumentOutOfRangeException(nameof(architecture), "Seccomp filter requires X64 or Arm64.");
        }

        _architecture = architecture;
        _defaultAction = defaultAction;
        _archMismatchAction = archMismatchAction;
    }

    /// <summary>Adds an <c>ALLOW</c> rule for <paramref name="syscall"/>.</summary>
    public SeccompFilterBuilder Allow(LinuxSyscallId syscall) =>
        AddRule(SyscallNumbers.GetNumber(syscall, _architecture), (uint)SeccompReturn.Allow);

    /// <summary>Adds an <c>ALLOW</c> rule for a raw numeric syscall number.</summary>
    public SeccompFilterBuilder AllowRaw(int syscallNumber) =>
        AddRule(syscallNumber, (uint)SeccompReturn.Allow);

    /// <summary>Adds an <c>ERRNO</c> rule for <paramref name="syscall"/> returning <paramref name="error"/>.</summary>
    public SeccompFilterBuilder DenyWithErrno(LinuxSyscallId syscall, LinuxError error) =>
        AddRule(SyscallNumbers.GetNumber(syscall, _architecture), Seccomp.ReturnErrno(error));

    /// <summary>Adds a <c>KILL_PROCESS</c> rule for <paramref name="syscall"/>.</summary>
    public SeccompFilterBuilder Kill(LinuxSyscallId syscall) =>
        AddRule(SyscallNumbers.GetNumber(syscall, _architecture), (uint)SeccompReturn.KillProcess);

    /// <summary>Adds an explicit seccomp return action for a raw syscall number.</summary>
    public SeccompFilterBuilder AddRule(int syscallNumber, uint action)
    {
        if (syscallNumber < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(syscallNumber), "Syscall number must be non-negative.");
        }

        _rules[syscallNumber] = action;
        return this;
    }

    /// <summary>
    /// Compiles the configured rules into an immutable <see cref="SeccompFilter"/>.
    /// Emits architecture verification first, then checks each syscall rule with safe short jumps (never overflowing 8-bit jump offsets).
    /// The x64 profile always rejects the unsupported x32 syscall ABI.
    /// </summary>
    /// <returns>The compiled <see cref="SeccompFilter"/>.</returns>
    /// <exception cref="InvalidOperationException">Thrown if the generated program exceeds 4096 instructions.</exception>
    public SeccompFilter Build() => Build([]);

    /// <summary>
    /// Compiles the filter with additional classic BPF checks after the explicit syscall rules and before the default return.
    /// </summary>
    /// <param name="beforeDefault">Instructions for unmatched syscalls. The accumulator holds the syscall number on entry.
    /// Fall through to return the configured default action. The caller is responsible for valid instructions and jumps.</param>
    /// <returns>The compiled <see cref="SeccompFilter"/>.</returns>
    /// <exception cref="InvalidOperationException">The complete program exceeds <see cref="Seccomp.MaxInstructions"/>.</exception>
    public SeccompFilter Build(ReadOnlySpan<SockFilter> beforeDefault)
    {
        uint auditArch = _architecture == LinuxArchitecture.Arm64
            ? (uint)SeccompAuditArch.Arm64
            : (uint)SeccompAuditArch.X64;

        // x32 shares AUDIT_ARCH_X86_64 but is not a supported syscall ABI.
        long expectedCount = 4 + (_architecture == LinuxArchitecture.X64 ? 2 : 0) + (_rules.Count * 2L) + beforeDefault.Length + 1;
        if (expectedCount > Seccomp.MaxInstructions)
        {
            throw new InvalidOperationException(
                $"Seccomp BPF program requires {expectedCount} instructions, exceeding Linux BPF_MAXINSNS ({Seccomp.MaxInstructions}).");
        }

        var insns = new List<SockFilter>((int)expectedCount)
        {
            // [0] A = seccomp_data.arch
            SockFilter.Stmt(BpfLd | BpfW | BpfAbs, OffsetArch),
            // [1] if (A == auditArch) jump over [2] (jt=1), else fall through to [2] (jf=0)
            SockFilter.Jump(BpfJmp | BpfJeq | BpfK, auditArch, jt: 1, jf: 0),
            // [2] return archMismatchAction
            SockFilter.Stmt(BpfRet | BpfK, _archMismatchAction),
            // [3] A = seccomp_data.nr
            SockFilter.Stmt(BpfLd | BpfW | BpfAbs, OffsetNr),
        };

        if (_architecture == LinuxArchitecture.X64)
        {
            insns.Add(SockFilter.Jump(0x45, 0x40000000u, jt: 0, jf: 1));
            insns.Add(SockFilter.Stmt(BpfRet | BpfK, (uint)SeccompReturn.KillProcess));
        }

        // Sort syscall numbers for deterministic filter output.
        var sorted = new List<KeyValuePair<int, uint>>(_rules);
        sorted.Sort((a, b) => a.Key.CompareTo(b.Key));

        foreach (var pair in sorted)
        {
            // if (A == nr) fall through to return action (jt=0), else skip 1 instruction (jf=1).
            // Using jt=0, jf=1 guarantees 8-bit jump offsets NEVER overflow regardless of rule count.
            insns.Add(SockFilter.Jump(BpfJmp | BpfJeq | BpfK, (uint)pair.Key, jt: 0, jf: 1));
            insns.Add(SockFilter.Stmt(BpfRet | BpfK, pair.Value));
        }

        insns.AddRange(beforeDefault);
        insns.Add(SockFilter.Stmt(BpfRet | BpfK, _defaultAction));
        return new SeccompFilter(insns.ToArray());
    }
}

/// <summary>
/// Linux <c>seccomp(2)</c> system call wrappers and helpers.
/// </summary>
public static unsafe class Seccomp
{
    /// <summary>Maximum number of classic BPF instructions accepted by the Linux kernel (<c>BPF_MAXINSNS</c>).</summary>
    public const int MaxInstructions = 4096;

    private const uint SeccompSetModeFilter = 1u;

    /// <summary>Encodes a <c>SECCOMP_RET_ERRNO</c> return value with the specified <see cref="LinuxError"/>.</summary>
    public static uint ReturnErrno(LinuxError error) =>
        (uint)SeccompReturn.Errno | ((uint)error.Code & 0xFFFFu);

    /// <summary>
    /// Installs <paramref name="filter"/> on the calling thread via <c>seccomp(SECCOMP_SET_MODE_FILTER, ...)</c>.
    /// Requires <c>PR_SET_NO_NEW_PRIVS</c> or <c>CAP_SYS_ADMIN</c>.
    /// A positive TID returned for failed thread synchronization is reported as <see cref="LinuxError.Busy"/>.
    /// </summary>
    /// <param name="filter">The compiled seccomp BPF filter.</param>
    /// <param name="flags">Optional seccomp filter flags.</param>
    /// <returns><see cref="LinuxResult.Success"/> on success or a <see cref="LinuxError"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="filter"/> is <see langword="null"/>.</exception>
    public static LinuxResult SetModeFilter(SeccompFilter filter, SeccompFilterFlags flags = SeccompFilterFlags.None)
    {
        ArgumentNullException.ThrowIfNull(filter);
        // Listener-returning modes need a separate owned-FD API; never discard their return value.
        if (((uint)flags & ~7u) != 0) return LinuxError.InvalidArgument;
        ReadOnlySpan<SockFilter> insns = filter.Instructions;
        fixed (SockFilter* pInsns = insns)
        {
            var prog = new SockFprog
            {
                Len = (ushort)insns.Length,
                Filter = (nint)pInsns,
            };

            nint raw = LinuxSyscall.Syscall3(
                LinuxSyscallId.Seccomp,
                (nint)SeccompSetModeFilter,
                (nint)(uint)flags,
                (nint)(&prog));
            // TSYNC can return the positive TID that prevented synchronization.
            return raw > 0 ? LinuxError.Busy : LinuxResult.FromRaw(raw);
        }
    }
}
