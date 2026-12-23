using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Linux.Process;

/// <summary>
/// What the server of a core dump socket asks the kernel to do (<c>COREDUMP_*</c>). An acknowledgment has exactly one of
/// <see cref="Kernel"/>, <see cref="UserSpace"/> and <see cref="Reject"/>, and only bits that the request has.
/// </summary>
[Flags]
public enum CoreDumpMode : ulong
{
    /// <summary>No mode. It is not a valid acknowledgment.</summary>
    None = 0,
    /// <summary>The kernel writes the core dump to the socket (<c>COREDUMP_KERNEL</c>).</summary>
    Kernel = 1UL << 0,
    /// <summary>The server reads the memory of the process itself (<c>COREDUMP_USERSPACE</c>).</summary>
    UserSpace = 1UL << 1,
    /// <summary>No core dump is generated (<c>COREDUMP_REJECT</c>).</summary>
    Reject = 1UL << 2,
    /// <summary>The process does not end before the server closes the connection (<c>COREDUMP_WAIT</c>).</summary>
    Wait = 1UL << 3,
}

/// <summary>
/// Answer of the kernel to a <see cref="CoreDumpAck"/> (<c>enum coredump_mark</c>, sent as 4 bytes).
/// </summary>
public enum CoreDumpMark : uint
{
    /// <summary>The acknowledgment is valid (<c>COREDUMP_MARK_REQACK</c>).</summary>
    Accepted = 0,
    /// <summary>The acknowledgment is too small (<c>COREDUMP_MARK_MINSIZE</c>).</summary>
    TooSmall = 1,
    /// <summary>The acknowledgment is larger than the kernel knows (<c>COREDUMP_MARK_MAXSIZE</c>).</summary>
    TooLarge = 2,
    /// <summary>The acknowledgment has a mode that the kernel does not know (<c>COREDUMP_MARK_UNSUPPORTED</c>).</summary>
    Unsupported = 3,
    /// <summary>The acknowledgment has modes that exclude each other (<c>COREDUMP_MARK_CONFLICTING</c>).</summary>
    Conflicting = 4,
}

/// <summary>
/// Linux kernel UAPI <c>struct coredump_req</c> (16 bytes): the first message of the kernel on a connection to the socket that
/// <c>kernel.core_pattern</c> names with <c>@@/path</c>. A later kernel can send a larger one.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct CoreDumpRequest
{
    /// <summary>Size of the request in bytes (<c>size</c>).</summary>
    public uint Size;
    /// <summary>Largest acknowledgment that the kernel accepts, in bytes (<c>size_ack</c>).</summary>
    public uint AckSize;
    /// <summary>Modes that the kernel supports (<c>mask</c>).</summary>
    public CoreDumpMode Mask;
}

/// <summary>
/// Linux kernel UAPI <c>struct coredump_ack</c> (16 bytes): the answer of the server to a <see cref="CoreDumpRequest"/>.
/// The crashed process waits for it, until <c>SIGKILL</c>.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct CoreDumpAck
{
    /// <summary>Size of the acknowledgment in bytes (<c>size</c>).</summary>
    public uint Size;
    private uint _spare;
    /// <summary>Requested mode (<c>mask</c>).</summary>
    public CoreDumpMode Mask;
}
