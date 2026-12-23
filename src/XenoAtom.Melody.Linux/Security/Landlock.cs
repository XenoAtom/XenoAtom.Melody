using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.Security;

/// <summary>
/// Landlock filesystem access rights bitmask (<c>LANDLOCK_ACCESS_FS_*</c>, ABI v1–v11).
/// </summary>
[Flags]
public enum LandlockAccessFs : ulong
{
    /// <summary>No filesystem rights.</summary>
    None = 0,
    /// <summary>Execute a file (ABI v1, <c>LANDLOCK_ACCESS_FS_EXECUTE</c>).</summary>
    Execute = 1UL << 0,
    /// <summary>Open a file with write access (ABI v1, <c>LANDLOCK_ACCESS_FS_WRITE_FILE</c>).</summary>
    WriteFile = 1UL << 1,
    /// <summary>Open a file with read access (ABI v1, <c>LANDLOCK_ACCESS_FS_READ_FILE</c>).</summary>
    ReadFile = 1UL << 2,
    /// <summary>Open or list a directory (ABI v1, <c>LANDLOCK_ACCESS_FS_READ_DIR</c>).</summary>
    ReadDir = 1UL << 3,
    /// <summary>Remove an empty directory (ABI v1, <c>LANDLOCK_ACCESS_FS_REMOVE_DIR</c>).</summary>
    RemoveDir = 1UL << 4,
    /// <summary>Unlink or rename a file (ABI v1, <c>LANDLOCK_ACCESS_FS_REMOVE_FILE</c>).</summary>
    RemoveFile = 1UL << 5,
    /// <summary>Create a character device (ABI v1, <c>LANDLOCK_ACCESS_FS_MAKE_CHAR</c>).</summary>
    MakeChar = 1UL << 6,
    /// <summary>Create a directory (ABI v1, <c>LANDLOCK_ACCESS_FS_MAKE_DIR</c>).</summary>
    MakeDir = 1UL << 7,
    /// <summary>Create a regular file (ABI v1, <c>LANDLOCK_ACCESS_FS_MAKE_REG</c>).</summary>
    MakeReg = 1UL << 8,
    /// <summary>Create a UNIX domain socket (ABI v1, <c>LANDLOCK_ACCESS_FS_MAKE_SOCK</c>).</summary>
    MakeSock = 1UL << 9,
    /// <summary>Create a named pipe / FIFO (ABI v1, <c>LANDLOCK_ACCESS_FS_MAKE_FIFO</c>).</summary>
    MakeFifo = 1UL << 10,
    /// <summary>Create a block device (ABI v1, <c>LANDLOCK_ACCESS_FS_MAKE_BLOCK</c>).</summary>
    MakeBlock = 1UL << 11,
    /// <summary>Create a symbolic link (ABI v1, <c>LANDLOCK_ACCESS_FS_MAKE_SYM</c>).</summary>
    MakeSym = 1UL << 12,
    /// <summary>Link or rename a file across directories (ABI v2, <c>LANDLOCK_ACCESS_FS_REFER</c>).</summary>
    Refer = 1UL << 13,
    /// <summary>Truncate a file (ABI v3, <c>LANDLOCK_ACCESS_FS_TRUNCATE</c>).</summary>
    Truncate = 1UL << 14,
    /// <summary>Invoke <c>ioctl(2)</c> on newly opened device files (ABI v5, <c>LANDLOCK_ACCESS_FS_IOCTL_DEV</c>).</summary>
    IoctlDev = 1UL << 15,
    /// <summary>
    /// Connect or send to a named UNIX socket created outside of the Landlock domain (ABI v9, <c>LANDLOCK_ACCESS_FS_RESOLVE_UNIX</c>).
    /// This right does not restrict sockets created within the domain. Creating a socket file requires <see cref="MakeSock"/>.
    /// </summary>
    ResolveUnix = 1UL << 16,

    /// <summary>All ABI v1 filesystem rights.</summary>
    AllV1 = (1UL << 13) - 1,
    /// <summary>All ABI v2 filesystem rights.</summary>
    AllV2 = (1UL << 14) - 1,
    /// <summary>All ABI v3/v4 filesystem rights.</summary>
    AllV3 = (1UL << 15) - 1,
    /// <summary>All ABI v5–v8 filesystem rights (including <see cref="IoctlDev"/>).</summary>
    AllV5 = (1UL << 16) - 1,
    /// <summary>All ABI v9–v11 filesystem rights (including <see cref="ResolveUnix"/>).</summary>
    AllV9 = (1UL << 17) - 1,
    /// <summary>Common read-only directory and file access rights.</summary>
    ReadOnly = Execute | ReadFile | ReadDir,
}

/// <summary>
/// Landlock network access rights bitmask (<c>LANDLOCK_ACCESS_NET_*</c>, ABI v4+).
/// </summary>
[Flags]
public enum LandlockAccessNet : ulong
{
    /// <summary>No network rights.</summary>
    None = 0,
    /// <summary>Bind a TCP socket to a local port (ABI v4, <c>LANDLOCK_ACCESS_NET_BIND_TCP</c>).</summary>
    BindTcp = 1UL << 0,
    /// <summary>Connect a TCP socket to a remote port (ABI v4, <c>LANDLOCK_ACCESS_NET_CONNECT_TCP</c>).</summary>
    ConnectTcp = 1UL << 1,
    /// <summary>
    /// Bind a UDP socket to a local port (ABI v10, <c>LANDLOCK_ACCESS_NET_BIND_UDP</c>).
    /// Port 0 allows the ephemeral ports, including the one that a socket gets when it connects or sends without being bound.
    /// </summary>
    BindUdp = 1UL << 2,
    /// <summary>Connect a UDP socket, or send a datagram, to a remote port (ABI v10, <c>LANDLOCK_ACCESS_NET_CONNECT_SEND_UDP</c>).</summary>
    ConnectSendUdp = 1UL << 3,
    /// <summary>All ABI v4–v9 network rights.</summary>
    AllV4 = BindTcp | ConnectTcp,
    /// <summary>All ABI v10/v11 network rights.</summary>
    AllV10 = AllV4 | BindUdp | ConnectSendUdp,
}

/// <summary>
/// Landlock IPC scoping bitmask (<c>LANDLOCK_SCOPE_*</c>, ABI v6+, Linux 6.12+).
/// </summary>
[Flags]
public enum LandlockScope : ulong
{
    /// <summary>No IPC scopes restricted.</summary>
    None = 0,
    /// <summary>Restrict connecting to abstract UNIX sockets outside the Landlock domain (<c>LANDLOCK_SCOPE_ABSTRACT_UNIX_SOCKET</c>).</summary>
    AbstractUnixSocket = 1UL << 0,
    /// <summary>Restrict sending signals to processes outside the Landlock domain (<c>LANDLOCK_SCOPE_SIGNAL</c>).</summary>
    Signal = 1UL << 1,
    /// <summary>All ABI v6 IPC scope restrictions.</summary>
    AllV6 = AbstractUnixSocket | Signal,
}

/// <summary>
/// Flags of <c>landlock_add_rule(2)</c> (<c>LANDLOCK_ADD_RULE_*</c>).
/// </summary>
[Flags]
public enum LandlockAddRuleFlags : uint
{
    /// <summary>No flags.</summary>
    None = 0,
    /// <summary>
    /// Suppress audit messages, not tracepoints, when this is the innermost denying layer and all its denied rights
    /// are quiet for the object of the rule (ABI v10, <c>LANDLOCK_ADD_RULE_QUIET</c>). The rule may allow no rights.
    /// </summary>
    Quiet = 1u << 0,
}

/// <summary>
/// Flags of <c>landlock_restrict_self(2)</c> (<c>LANDLOCK_RESTRICT_SELF_*</c>). The <c>Log</c> flags select the denials that
/// the kernel sends to its audit log: they have no effect on the enforcement nor on the Landlock tracepoints.
/// </summary>
[Flags]
public enum LandlockRestrictSelfFlags : uint
{
    /// <summary>No flags: only the denials of the program that calls <c>landlock_restrict_self(2)</c> are logged, until it executes another one.</summary>
    None = 0,
    /// <summary>Do not log the denials that precede an <c>execve(2)</c> (ABI v7, <c>LANDLOCK_RESTRICT_SELF_LOG_SAME_EXEC_OFF</c>).</summary>
    LogSameExecOff = 1u << 0,
    /// <summary>Log the denials that follow an <c>execve(2)</c> (ABI v7, <c>LANDLOCK_RESTRICT_SELF_LOG_NEW_EXEC_ON</c>).</summary>
    LogNewExecOn = 1u << 1,
    /// <summary>
    /// Do not log the denials of the domains nested later in this one (ABI v7, <c>LANDLOCK_RESTRICT_SELF_LOG_SUBDOMAINS_OFF</c>).
    /// It can be used with <see cref="BorrowedFd.Invalid"/> instead of a ruleset.
    /// </summary>
    LogSubdomainsOff = 1u << 2,
    /// <summary>Apply the ruleset to every thread of the process instead of the calling thread only (ABI v8, <c>LANDLOCK_RESTRICT_SELF_TSYNC</c>).</summary>
    ThreadSync = 1u << 3,
    /// <summary>
    /// Set <c>no_new_privs</c> if, and only if, the ruleset is enforced: no earlier <c>PR_SET_NO_NEW_PRIVS</c> is needed
    /// (ABI v11, <c>LANDLOCK_RESTRICT_SELF_NO_NEW_PRIVS</c>).
    /// </summary>
    NoNewPrivs = 1u << 4,
}

/// <summary>
/// Linux kernel UAPI <c>struct landlock_ruleset_attr</c>: 8 bytes in ABI v1–v3, 16 bytes in v4–v5, 24 bytes in v6–v9 and 48 bytes in v10–v11.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct LandlockRulesetAttr
{
    /// <summary>Bitmask of handled filesystem actions (<c>handled_access_fs</c>).</summary>
    public LandlockAccessFs HandledAccessFs;

    /// <summary>Bitmask of handled network actions (ABI v4+, <c>handled_access_net</c>).</summary>
    public LandlockAccessNet HandledAccessNet;

    /// <summary>Bitmask of restricted IPC scopes (ABI v6+, <c>scoped</c>).</summary>
    public LandlockScope Scoped;

    /// <summary>
    /// Subset of <see cref="HandledAccessFs"/> whose denials are not audited for the objects of the rules added with
    /// <see cref="LandlockAddRuleFlags.Quiet"/> (ABI v10+, <c>quiet_access_fs</c>).
    /// </summary>
    public LandlockAccessFs QuietAccessFs;

    /// <summary>
    /// Subset of <see cref="HandledAccessNet"/> whose denials are not audited for the ports of the rules added with
    /// <see cref="LandlockAddRuleFlags.Quiet"/> (ABI v10+, <c>quiet_access_net</c>).
    /// </summary>
    public LandlockAccessNet QuietAccessNet;

    /// <summary>Subset of <see cref="Scoped"/> whose denials are not audited (ABI v10+, <c>quiet_scoped</c>).</summary>
    public LandlockScope QuietScoped;
}

/// <summary>
/// Linux kernel UAPI <c>struct landlock_path_beneath_attr</c> (12 bytes packed, identical on <c>x86_64</c> and <c>aarch64</c>).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct LandlockPathBeneathAttr
{
    /// <summary>Allowed access rights beneath <see cref="ParentFd"/> (<c>allowed_access</c>).</summary>
    public LandlockAccessFs AllowedAccess;

    /// <summary>Open directory or file FD defining the rule hierarchy (<c>parent_fd</c>).</summary>
    public int ParentFd;
}

/// <summary>
/// Linux kernel UAPI <c>struct landlock_net_port_attr</c> (16 bytes, ABI v4+).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct LandlockNetPortAttr
{
    /// <summary>Allowed TCP and UDP access rights on <see cref="Port"/> (<c>allowed_access</c>).</summary>
    public LandlockAccessNet AllowedAccess;

    /// <summary>Port number in host byte order (<c>port</c>).</summary>
    public ulong Port;
}

/// <summary>
/// Linux Landlock LSM system call wrappers supporting ABI versions 1 through 11 (Linux 7.3).
/// </summary>
public static unsafe class Landlock
{
    /// <summary>The newest Landlock ABI version supported by these bindings (Linux 7.3).</summary>
    public const int LatestAbiVersion = 11;

    private const uint LandlockCreateRulesetVersion = 1u << 0;
    private const uint LandlockRulePathBeneath = 1u;
    private const uint LandlockRuleNetPort = 2u;

    /// <summary>
    /// Probes the highest Landlock ABI version supported and enabled by the running kernel.
    /// Returns <see cref="LinuxError.OperationNotSupported"/> or <see cref="LinuxError.FunctionNotImplemented"/> if disabled.
    /// </summary>
    public static LinuxResult<int> ProbeAbiVersion()
    {
        nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.LandlockCreateRuleset, 0, 0, (nint)LandlockCreateRulesetVersion);
        return LinuxError.TryGetError(raw, out var err) ? err : LinuxResult<int>.Success((int)raw);
    }

    /// <summary>
    /// Returns the bitmask of <see cref="LandlockAccessFs"/> rights supported by the specified Landlock ABI version.
    /// </summary>
    public static LandlockAccessFs GetSupportedAccessFs(int abiVersion) => abiVersion switch
    {
        <= 0 => LandlockAccessFs.None,
        1 => LandlockAccessFs.AllV1,
        2 => LandlockAccessFs.AllV2,
        3 or 4 => LandlockAccessFs.AllV3,
        >= 5 and <= 8 => LandlockAccessFs.AllV5,
        >= 9 => LandlockAccessFs.AllV9,
    };

    /// <summary>
    /// Returns the bitmask of <see cref="LandlockAccessNet"/> rights supported by the specified Landlock ABI version.
    /// </summary>
    public static LandlockAccessNet GetSupportedAccessNet(int abiVersion) => abiVersion switch
    {
        < 4 => LandlockAccessNet.None,
        <= 9 => LandlockAccessNet.AllV4,
        _ => LandlockAccessNet.AllV10,
    };

    /// <summary>
    /// Returns the bitmask of <see cref="LandlockScope"/> restrictions supported by the specified Landlock ABI version.
    /// </summary>
    public static LandlockScope GetSupportedScope(int abiVersion) =>
        abiVersion >= 6 ? LandlockScope.AllV6 : LandlockScope.None;

    /// <summary>
    /// Returns the struct byte size to pass to <c>landlock_create_ruleset(2)</c> for a given Landlock ABI version.
    /// </summary>
    public static int GetRulesetAttrSizeForAbi(int abiVersion) => abiVersion switch
    {
        >= 10 => 48,
        >= 6 => 24,
        >= 4 => 16,
        >= 1 => 8,
        _ => 0,
    };

    /// <summary>
    /// Creates a new Landlock ruleset FD via <c>landlock_create_ruleset(2)</c>, sizing <paramref name="attr"/>
    /// according to <paramref name="abiVersion"/>.
    /// </summary>
    /// <param name="attr">Ruleset attributes describing handled filesystem/network/scope rights.</param>
    /// <param name="abiVersion">Target Landlock ABI version.</param>
    /// <returns>
    /// An <see cref="OwnedFd"/> referencing the created ruleset, or a <see cref="LinuxError"/>:
    /// <see cref="LinuxError.OperationNotSupported"/> when <paramref name="attr"/> uses what <paramref name="abiVersion"/> does not have.
    /// </returns>
    public static LinuxResult<OwnedFd> CreateRuleset(in LandlockRulesetAttr attr, int abiVersion = LatestAbiVersion)
    {
        int size = GetRulesetAttrSizeForAbi(abiVersion);
        if (size <= 0 ||
            (attr.HandledAccessFs & ~GetSupportedAccessFs(abiVersion)) != 0 ||
            (attr.HandledAccessNet & ~GetSupportedAccessNet(abiVersion)) != 0 ||
            (attr.Scoped & ~GetSupportedScope(abiVersion)) != 0 ||
            (abiVersion < 10 && (attr.QuietAccessFs != 0 || attr.QuietAccessNet != 0 || attr.QuietScoped != 0)))
        {
            return LinuxError.OperationNotSupported;
        }

        LandlockRulesetAttr local = attr;
        nint raw = LinuxSyscall.Syscall3(LinuxSyscallId.LandlockCreateRuleset, (nint)(&local), size, 0);
        return LinuxError.TryGetError(raw, out var err)
            ? err
            : LinuxResult<OwnedFd>.Success(new OwnedFd((int)raw));
    }

    /// <summary>
    /// Adds a <c>LANDLOCK_RULE_PATH_BENEATH</c> rule to <paramref name="rulesetFd"/> via <c>landlock_add_rule(2)</c>.
    /// </summary>
    public static LinuxResult AddPathBeneathRule(
        BorrowedFd rulesetFd,
        BorrowedFd parentFd,
        LandlockAccessFs allowedAccess) =>
        AddPathBeneathRule(rulesetFd, parentFd, allowedAccess, LandlockAddRuleFlags.None);

    /// <summary>
    /// Adds a <c>LANDLOCK_RULE_PATH_BENEATH</c> rule with <paramref name="flags"/> to <paramref name="rulesetFd"/> via <c>landlock_add_rule(2)</c>.
    /// </summary>
    public static LinuxResult AddPathBeneathRule(
        BorrowedFd rulesetFd,
        BorrowedFd parentFd,
        LandlockAccessFs allowedAccess,
        LandlockAddRuleFlags flags)
    {
        var attr = new LandlockPathBeneathAttr
        {
            AllowedAccess = allowedAccess,
            ParentFd = parentFd.RawFd,
        };

        nint raw = LinuxSyscall.Syscall4(
            LinuxSyscallId.LandlockAddRule,
            rulesetFd.RawFd,
            (nint)LandlockRulePathBeneath,
            (nint)(&attr),
            (nint)(uint)flags);
        return LinuxResult.FromRaw(raw);
    }

    /// <summary>
    /// Adds a <c>LANDLOCK_RULE_NET_PORT</c> port rule (ABI v4+) to <paramref name="rulesetFd"/> via <c>landlock_add_rule(2)</c>.
    /// </summary>
    public static LinuxResult AddNetPortRule(
        BorrowedFd rulesetFd,
        ushort port,
        LandlockAccessNet allowedAccess) =>
        AddNetPortRule(rulesetFd, port, allowedAccess, LandlockAddRuleFlags.None);

    /// <summary>
    /// Adds a <c>LANDLOCK_RULE_NET_PORT</c> port rule (ABI v4+) with <paramref name="flags"/> to <paramref name="rulesetFd"/> via <c>landlock_add_rule(2)</c>.
    /// </summary>
    public static LinuxResult AddNetPortRule(
        BorrowedFd rulesetFd,
        ushort port,
        LandlockAccessNet allowedAccess,
        LandlockAddRuleFlags flags)
    {
        var attr = new LandlockNetPortAttr
        {
            AllowedAccess = allowedAccess,
            Port = port,
        };

        nint raw = LinuxSyscall.Syscall4(
            LinuxSyscallId.LandlockAddRule,
            rulesetFd.RawFd,
            (nint)LandlockRuleNetPort,
            (nint)(&attr),
            (nint)(uint)flags);
        return LinuxResult.FromRaw(raw);
    }

    /// <summary>
    /// Enforces <paramref name="rulesetFd"/> on the calling thread via <c>landlock_restrict_self(2)</c>.
    /// Requires <c>PR_SET_NO_NEW_PRIVS</c> or <c>CAP_SYS_ADMIN</c>.
    /// </summary>
    public static LinuxResult RestrictSelf(BorrowedFd rulesetFd) =>
        RestrictSelf(rulesetFd, LandlockRestrictSelfFlags.None);

    /// <summary>
    /// Enforces <paramref name="rulesetFd"/> via <c>landlock_restrict_self(2)</c> with <paramref name="flags"/>.
    /// Requires <c>PR_SET_NO_NEW_PRIVS</c>, <c>CAP_SYS_ADMIN</c> or <see cref="LandlockRestrictSelfFlags.NoNewPrivs"/>.
    /// </summary>
    /// <param name="rulesetFd">The ruleset, or <see cref="BorrowedFd.Invalid"/> to only set <see cref="LandlockRestrictSelfFlags.LogSubdomainsOff"/>, alone or with <see cref="LandlockRestrictSelfFlags.ThreadSync"/>.</param>
    /// <param name="flags">The flags. A kernel with an older ABI fails with <see cref="LinuxError.InvalidArgument"/> for the ones it does not know.</param>
    /// <returns><see cref="LinuxResult.Success"/>, or the error of the kernel.</returns>
    public static LinuxResult RestrictSelf(BorrowedFd rulesetFd, LandlockRestrictSelfFlags flags) =>
        LinuxResult.FromRaw(LinuxSyscall.Syscall2(LinuxSyscallId.LandlockRestrictSelf, rulesetFd.RawFd, (nint)(uint)flags));
}
