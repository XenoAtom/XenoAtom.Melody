// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using System.Text;
using XenoAtom.Linux.Process;

namespace XenoAtom.Melody.Diagnostics;

/// <summary>
/// What Melody keeps of the crash of a process. The names in it come from the process, so <see cref="Format"/> and
/// <see cref="Summarize"/> replace their control characters.
/// </summary>
internal sealed class CrashReport
{
    /// <summary>Largest formatted report, in characters.</summary>
    internal const int MaxLength = 64 * 1024;

    /// <summary>Component of a process that runs outside the cgroups of the components, or that was killed before it was read.</summary>
    internal const string UnknownComponent = "unknown";

    private const int MaxNameLength = 1024;

    /// <summary>Gets or sets the component, from the cgroup of the process.</summary>
    internal string Component { get; set; } = UnknownComponent;

    /// <summary>Gets the generation that runs.</summary>
    internal string? GenerationId { get; set; }

    /// <summary>Gets the process ID.</summary>
    internal required int Pid { get; init; }

    /// <summary>Gets the user ID, or <see langword="null"/> when nobody knows it.</summary>
    internal uint? Uid { get; init; }

    /// <summary>Gets the signal that ended the process.</summary>
    internal required int Signal { get; init; }

    /// <summary>Gets the code of the signal.</summary>
    internal int SignalCode { get; init; }

    /// <summary>Gets the time of the crash.</summary>
    internal required DateTimeOffset Time { get; init; }

    /// <summary>Gets the time since the boot, or <see langword="null"/> when it was an earlier boot.</summary>
    internal TimeSpan? Uptime { get; init; }

    /// <summary>Gets or sets the name of the process.</summary>
    internal string? Name { get; set; }

    /// <summary>Gets or sets the command line.</summary>
    internal string? CommandLine { get; set; }

    /// <summary>Gets or sets the number of threads.</summary>
    internal string? Threads { get; set; }

    /// <summary>Gets or sets the resident memory.</summary>
    internal string? ResidentMemory { get; set; }

    /// <summary>Gets or sets what the start of the core dump tells.</summary>
    internal ElfCoreSummary? Core { get; set; }

    /// <summary>Gets or sets the name and the size of the full dump.</summary>
    internal string? Dump { get; set; }

    /// <summary>Gets or sets why a part of the report is missing.</summary>
    internal string? Incomplete { get; set; }

    /// <summary>Describes the crash in one line, for the log.</summary>
    internal string Summarize()
    {
        string generation = GenerationId is null ? string.Empty : $" of generation '{Clean(GenerationId)}'";
        string location = ProgramCounter is { } pc ? $" at {DescribeAddress(pc)}" : string.Empty;
        return $"Component '{Clean(Component)}'{generation} crashed (pid={Pid}): {DescribeSignal()}{location}.";
    }

    /// <summary>Formats the whole report, cut to <see cref="MaxLength"/>.</summary>
    internal string Format()
    {
        var text = new StringBuilder(4096);
        text.Append("Melody crash report\n\n");
        Line("component", Component);
        Line("generation", GenerationId ?? "none");
        string thread = Core is { ThreadId: not 0 } core ? $", thread {core.ThreadId}" : string.Empty;
        Line("process", string.Create(CultureInfo.InvariantCulture, $"{Name ?? "?"}, pid {Pid}{thread}, uid {Uid?.ToString(CultureInfo.InvariantCulture) ?? "?"}"));
        if (CommandLine is not null) Line("command", CommandLine);
        Line("signal", DescribeSignal());
        string uptime = Uptime is { } time ? string.Create(CultureInfo.InvariantCulture, $", {time.TotalSeconds:F1} s after the boot") : string.Empty;
        Line("time", string.Create(CultureInfo.InvariantCulture, $"{Time.UtcDateTime:yyyy-MM-dd'T'HH:mm:ss.fff'Z'}{uptime}"));
        if (Threads is not null) Line("threads", Threads);
        if (ResidentMemory is not null) Line("resident", ResidentMemory);
        if (Dump is not null) Line("dump", Dump);
        if (Incomplete is not null) Line("incomplete", Incomplete);

        if (Core is { Registers.Count: > 0 })
        {
            text.Append(CultureInfo.InvariantCulture, $"\nregisters ({Core.Architecture})\n");
            for (int i = 0; i < Core.Registers.Count; i++)
            {
                ulong value = Core.Registers[i];
                text.Append(CultureInfo.InvariantCulture, $"  {Core.RegisterNames[i],-8} {value:x16}");
                if (Core.Locate(value) is { } location) text.Append("  ").Append(Clean(location));
                text.Append('\n');
            }
        }

        if (Core is { Files.Count: > 0 })
        {
            text.Append("\nmapped files\n");
            string? previous = null;
            foreach (CrashMappedFile file in Core.Files)
            {
                if (file.Path == previous) continue;
                previous = file.Path;
                if (text.Length > MaxLength - MaxNameLength - 64)
                {
                    text.Append("  ...\n");
                    break;
                }

                text.Append(CultureInfo.InvariantCulture, $"  {file.Start:x16}  {Clean(file.Path)}\n");
            }
        }

        return text.Length <= MaxLength ? text.ToString() : text.ToString(0, MaxLength);

        void Line(string name, string value) => text.Append(CultureInfo.InvariantCulture, $"{name,-11} {Clean(value)}\n");
    }

    private ulong? ProgramCounter
    {
        get
        {
            if (Core is not { Registers.Count: > 0 } core) return null;
            for (int i = 0; i < core.RegisterNames.Count; i++)
            {
                if (core.RegisterNames[i] is "rip" or "pc") return core.Registers[i];
            }

            return null;
        }
    }

    private string DescribeAddress(ulong address) => Clean(Core?.Locate(address) ?? $"0x{address:x}");

    // Names and codes of include/uapi/asm-generic/signal.h and siginfo.h, for the signals that dump core (SIG_KERNEL_COREDUMP_MASK).
    private const int SigSegv = 11, SigSys = 31;

    /// <summary>Gets the name of a signal that dumps core, or <see langword="null"/> for another number.</summary>
    internal static string? GetSignalName(int signal) => signal switch
    {
        3 => "SIGQUIT",
        4 => "SIGILL",
        5 => "SIGTRAP",
        6 => "SIGABRT",
        7 => "SIGBUS",
        8 => "SIGFPE",
        SigSegv => "SIGSEGV",
        24 => "SIGXCPU",
        25 => "SIGXFSZ",
        SigSys => "SIGSYS",
        _ => null,
    };

    private string DescribeSignal()
    {
        const int SiUser = 0, SiTKill = -6, SiKernel = 0x80;
        string name = GetSignalName(Signal) ?? "signal";

        string code = (Signal, SignalCode) switch
        {
            (SigSegv, 1) => ", SEGV_MAPERR",
            (SigSegv, 2) => ", SEGV_ACCERR",
            (SigSys, 1) => ", SYS_SECCOMP",
            (_, SiUser or SiTKill) => string.Empty,
            _ => string.Create(CultureInfo.InvariantCulture, $", code {SignalCode}"),
        };

        // The fields after si_code are a union, which the signal and its code select.
        string detail = Core?.Signal is not { } info || SignalCode == SiKernel ? string.Empty
            : SignalCode is SiUser or SiTKill ? string.Create(CultureInfo.InvariantCulture, $", sent by pid {info.Pid}")
            : Signal is 4 or 7 or 8 or SigSegv && SignalCode > 0 ? $", address 0x{(ulong)info.Uid << 32 | (uint)info.Pid:x}"
            : (Signal, SignalCode) is (SigSys, 1) ? string.Create(CultureInfo.InvariantCulture, $", system call {info.Status}")
            : string.Empty;
        return string.Create(CultureInfo.InvariantCulture, $"{name} ({Signal}){code}{detail}");
    }

    /// <summary>Makes a text of the process harmless: at most 1024 characters, on one line.</summary>
    internal static string Clean(string text)
    {
        ReadOnlySpan<char> bounded = text.AsSpan(0, Math.Min(text.Length, MaxNameLength));
        return string.Create(bounded.Length, bounded, static (span, value) =>
        {
            for (int i = 0; i < value.Length; i++) span[i] = SystemLog.CleanChar(value[i]);
        });
    }
}
