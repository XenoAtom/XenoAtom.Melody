// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using XenoAtom.Melody.Linux.Process;

namespace XenoAtom.Melody.CrashService;

/// <summary>A file range mapped in a crashed process.</summary>
internal readonly record struct CrashMappedFile(ulong Start, ulong End, ulong FileOffset, string Path);

/// <summary>
/// What the start of an ELF core dump tells about the thread that crashed. The kernel writes the notes of this thread first,
/// so reading stops long before the memory of the process.
/// </summary>
internal sealed class ElfCoreSummary
{
    // include/uapi/linux/elf.h and elf-em.h, Linux 7.3.
    private const int EhdrSize = 64, PhdrSize = 56;
    private const ushort EtCore = 4, EmX64 = 62, EmArm64 = 183;
    private const uint PtNote = 4, NtPrStatus = 1, NtPrPsInfo = 3, NtAuxV = 6, NtSigInfo = 0x53494749, NtFile = 0x46494C45;

    // struct elf_prstatus of include/linux/elfcore.h: pr_pid, and pr_reg after elf_prstatus_common.
    private const int PrStatusPidOffset = 32, PrStatusRegistersOffset = 112;

    // struct elf_prpsinfo: pr_uid, pr_fname and pr_psargs, the start of the command line.
    private const int PrPsInfoSize = 136, PrPsInfoUidOffset = 16, PrPsInfoNameOffset = 40, PrPsInfoArgumentsOffset = 56;

    // The program headers come before the notes. The kernel dumps at most 65535 of them with a 16-bit count, and more with the
    // extended numbering. A process with more mappings than this gives a report without registers.
    private const ulong MaxNotesOffset = 8 * 1024 * 1024;
    private const int MaxNoteBytes = 1024 * 1024;

    // Elf64_Nhdr, and "CORE" or "LINUX" padded to eight bytes.
    private const int NoteHeaderSize = 20;

    // Each thread has its registers, up to about 12 KiB with all extensions.
    private const ulong MaxThreadNotes = 64 * 1024 * 1024;

    // What Read has left of the notes, and of the note whose header it has read.
    private ulong _remainingNotes, _remainingNote;

    // struct user_regs_struct of arch/x86/include/asm/user_64.h, with the usual names of the registers.
    private static readonly string[] X64Registers =
    [
        "r15", "r14", "r13", "r12", "rbp", "rbx", "r11", "r10", "r9", "r8", "rax", "rcx", "rdx", "rsi", "rdi", "orig_rax",
        "rip", "cs", "eflags", "rsp", "ss", "fs_base", "gs_base", "ds", "es", "fs", "gs",
    ];

    // struct user_pt_regs of arch/arm64/include/uapi/asm/ptrace.h.
    private static readonly string[] Arm64Registers =
        [.. Enumerable.Range(0, 31).Select(static i => $"x{i}"), "sp", "pc", "pstate"];

    private ElfCoreSummary(string architecture, string[] registerNames)
    {
        Architecture = architecture;
        RegisterNames = registerNames;
    }

    /// <summary>Gets the architecture of the process.</summary>
    internal string Architecture { get; }

    /// <summary>Smallest complete file described by the ELF headers. A killed writer can give us a clean EOF before this.</summary>
    internal long MinimumLength { get; private set; }

    /// <summary>Gets the names of <see cref="Registers"/>.</summary>
    internal IReadOnlyList<string> RegisterNames { get; }

    /// <summary>Gets the registers of the thread that crashed, or an empty list.</summary>
    internal IReadOnlyList<ulong> Registers { get; private set; } = [];

    /// <summary>Gets the ID of the thread that crashed, or 0.</summary>
    internal int ThreadId { get; private set; }

    /// <summary>Gets the user ID of the process.</summary>
    internal uint Uid { get; private set; }

    /// <summary>Gets the name of the process, which it can change, or <see langword="null"/>.</summary>
    internal string? Name { get; private set; }

    /// <summary>Gets the first 80 bytes of the command line, or <see langword="null"/>.</summary>
    internal string? Arguments { get; private set; }

    /// <summary>Gets the signal information, or <see langword="null"/>.</summary>
    internal SigInfo? Signal { get; private set; }

    /// <summary>Gets the files mapped in the process.</summary>
    internal IReadOnlyList<CrashMappedFile> Files { get; private set; } = [];

    /// <summary>Reads the start of a core dump, up to the last note of interest.</summary>
    /// <exception cref="InvalidDataException">The stream is not a core dump of a supported architecture.</exception>
    /// <exception cref="IOException">The stream ended too early or cannot be read.</exception>
    internal static ElfCoreSummary Read(Stream stream)
    {
        Span<byte> header = stackalloc byte[EhdrSize + PhdrSize];
        stream.ReadExactly(header);
        ReadOnlySpan<byte> note = header[EhdrSize..];
        ushort machine = BinaryPrimitives.ReadUInt16LittleEndian(header[18..]);
        if (!header.StartsWith("\u007fELF"u8) || header[4] != 2 || header[5] != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(header[16..]) != EtCore || machine is not (EmX64 or EmArm64) ||
            BinaryPrimitives.ReadUInt64LittleEndian(header[32..]) != EhdrSize ||
            BinaryPrimitives.ReadUInt16LittleEndian(header[52..]) != EhdrSize ||
            BinaryPrimitives.ReadUInt16LittleEndian(header[54..]) != PhdrSize ||
            BinaryPrimitives.ReadUInt32LittleEndian(note) != PtNote)
        {
            throw new InvalidDataException("The core dump does not start with the ELF header of a supported architecture and its notes.");
        }

        ulong notesOffset = BinaryPrimitives.ReadUInt64LittleEndian(note[8..]);
        ulong remaining = BinaryPrimitives.ReadUInt64LittleEndian(note[32..]);
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(header[56..]);
        if (notesOffset < EhdrSize + PhdrSize || notesOffset > MaxNotesOffset ||
            (notesOffset - EhdrSize) % PhdrSize != 0 || count != Math.Min((notesOffset - EhdrSize) / PhdrSize, ushort.MaxValue))
        {
            throw new InvalidDataException($"The notes of the core dump are at an unsupported offset ({notesOffset}).");
        }

        var summary = machine == EmX64 ? new ElfCoreSummary("x86_64", X64Registers) : new ElfCoreSummary("aarch64", Arm64Registers);
        summary.MinimumLength = SegmentEnd(notesOffset, remaining);
        // elf_core_dump writes the segments consecutively; the last program header gives the end of the memory.
        if (count > 1)
        {
            Skip(stream, (int)notesOffset - header.Length - PhdrSize);
            Span<byte> last = header[EhdrSize..];
            stream.ReadExactly(last);
            long end = SegmentEnd(BinaryPrimitives.ReadUInt64LittleEndian(last[8..]), BinaryPrimitives.ReadUInt64LittleEndian(last[32..]));
            summary.MinimumLength = Math.Max(summary.MinimumLength, end);
        }

        // Extended numbering adds one Elf64_Shdr after the memory.
        if (count == ushort.MaxValue)
        {
            summary.MinimumLength = Math.Max(summary.MinimumLength, SegmentEnd(BinaryPrimitives.ReadUInt64LittleEndian(header[40..]), 64));
        }

        summary.ReadNotes(stream, remaining);
        return summary;
    }

    /// <summary>Counts the threads of the process. It reads on after <see cref="Read"/>, through the registers of all threads, but not the memory of the process.</summary>
    /// <param name="stream">The stream of <see cref="Read"/>, where that has left it. Call this once.</param>
    /// <exception cref="InvalidDataException">The notes are not those of the kernel, or too many.</exception>
    /// <exception cref="IOException">The stream ended too early or cannot be read.</exception>
    internal int CountThreads(Stream stream)
    {
        if (_remainingNotes > MaxThreadNotes) throw new InvalidDataException("The core dump has too many notes to count its threads.");
        int count = 1;
        Span<byte> header = stackalloc byte[NoteHeaderSize];
        while (true)
        {
            if (_remainingNote > _remainingNotes) throw new InvalidDataException("Invalid core dump note size.");
            Skip(stream, (int)_remainingNote);
            _remainingNotes -= _remainingNote;
            _remainingNote = 0;
            if (_remainingNotes == 0) return count;

            if (_remainingNotes < NoteHeaderSize) throw new InvalidDataException("The core dump notes are truncated.");
            stream.ReadExactly(header);
            _remainingNotes -= NoteHeaderSize;
            if (BinaryPrimitives.ReadUInt32LittleEndian(header) is not (> 4 and <= 8)) throw new InvalidDataException("Invalid core dump note name.");
            _remainingNote = ((ulong)BinaryPrimitives.ReadUInt32LittleEndian(header[4..]) + 3) & ~3UL;
            if (BinaryPrimitives.ReadUInt32LittleEndian(header[8..]) == NtPrStatus && header[12..].StartsWith("CORE\0"u8)) count++;
        }
    }

    /// <summary>Names the file and the offset in it of an address, or returns <see langword="null"/> when no file is mapped there.</summary>
    internal string? Locate(ulong address)
    {
        foreach (CrashMappedFile file in Files)
        {
            if (address >= file.Start && address < file.End) return $"{file.Path}+0x{address - file.Start + file.FileOffset:x}";
        }

        return null;
    }

    private static long SegmentEnd(ulong offset, ulong size)
    {
        if (offset > long.MaxValue || size > long.MaxValue - offset) throw new InvalidDataException("Invalid core dump segment range.");
        return (long)(offset + size);
    }

    private void ReadNotes(Stream stream, ulong remaining)
    {
        // write_note_info in fs/binfmt_elf.c: exactly these CORE notes precede the other regsets.
        // NT_FILE is optional. Never scan an unbounded note segment or skip a large unknown payload.
        ReadOnlySpan<uint> types = [NtPrStatus, NtPrPsInfo, NtSigInfo, NtAuxV, NtFile];
        Span<byte> header = stackalloc byte[NoteHeaderSize];
        foreach (uint expected in types)
        {
            if (remaining == 0 && expected == NtFile) return;
            if (remaining < (ulong)header.Length) throw new InvalidDataException("The core dump notes are truncated.");
            stream.ReadExactly(header);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
            uint type = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
            ulong padded = ((ulong)size + 3) & ~3UL;
            remaining -= (ulong)header.Length;
            _remainingNotes = remaining;
            _remainingNote = padded;
            if (expected == NtFile && type != NtFile) return;
            if (type != expected || BinaryPrimitives.ReadUInt32LittleEndian(header) != 5 || !header[12..].StartsWith("CORE\0"u8) ||
                padded > remaining || (type != NtFile && padded > MaxNoteBytes))
            {
                throw new InvalidDataException("Invalid core dump note type or size.");
            }

            // The kernel can legitimately send a file list larger than our report budget.
            if (padded > MaxNoteBytes) return;
            remaining -= padded;
            _remainingNotes = remaining;
            _remainingNote = 0;
            if (type == NtAuxV)
            {
                Skip(stream, (int)padded);
                continue;
            }

            byte[] note = new byte[(int)padded];
            stream.ReadExactly(note);
            ReadOnlySpan<byte> data = note.AsSpan(0, (int)size);
            switch (type)
            {
                case NtPrStatus:
                    ReadThread(data);
                    break;
                case NtPrPsInfo:
                    ReadProcess(data);
                    break;
                case NtSigInfo:
                    if (!MemoryMarshal.TryRead(data, out SigInfo signal)) throw new InvalidDataException("Truncated signal information.");
                    Signal = signal;
                    break;
                case NtFile:
                    ReadFiles(data);
                    break;
            }
        }
    }

    private void ReadThread(ReadOnlySpan<byte> status)
    {
        if (status.Length < PrStatusRegistersOffset + RegisterNames.Count * sizeof(ulong))
        {
            throw new InvalidDataException("The thread status of the core dump is too small.");
        }

        ThreadId = BinaryPrimitives.ReadInt32LittleEndian(status[PrStatusPidOffset..]);
        var registers = new ulong[RegisterNames.Count];
        for (int i = 0; i < registers.Length; i++)
        {
            registers[i] = BinaryPrimitives.ReadUInt64LittleEndian(status[(PrStatusRegistersOffset + i * sizeof(ulong))..]);
        }

        Registers = registers;
    }

    private void ReadProcess(ReadOnlySpan<byte> info)
    {
        if (info.Length < PrPsInfoSize) throw new InvalidDataException("The process information of the core dump is too small.");
        Uid = BinaryPrimitives.ReadUInt32LittleEndian(info[PrPsInfoUidOffset..]);
        Name = ReadText(info[PrPsInfoNameOffset..PrPsInfoArgumentsOffset]);
        Arguments = ReadText(info[PrPsInfoArgumentsOffset..PrPsInfoSize]);

        static string? ReadText(ReadOnlySpan<byte> field)
        {
            int end = field.IndexOf((byte)0);
            string text = Encoding.UTF8.GetString(end < 0 ? field : field[..end]).TrimEnd();
            return text.Length == 0 ? null : text;
        }
    }

    // fill_files_note of fs/binfmt_elf.c: count, page size, count times { start, end, offset in pages }, then the names.
    private void ReadFiles(ReadOnlySpan<byte> note)
    {
        const int HeaderBytes = 16, EntryBytes = 24;
        if (note.Length < HeaderBytes) throw new InvalidDataException("The file list of the core dump is truncated.");
        ulong count = BinaryPrimitives.ReadUInt64LittleEndian(note);
        ulong pageSize = BinaryPrimitives.ReadUInt64LittleEndian(note[8..]);
        if (pageSize == 0 || count > (ulong)(note.Length - HeaderBytes) / (EntryBytes + 1))
            throw new InvalidDataException("Invalid page size or file count in the core dump.");

        var files = new List<CrashMappedFile>((int)count);
        ReadOnlySpan<byte> names = note[(HeaderBytes + (int)count * EntryBytes)..];
        string path = string.Empty;
        ReadOnlySpan<byte> previous = default;
        for (int i = 0; i < (int)count; i++)
        {
            int end = names.IndexOf((byte)0);
            if (end < 0) throw new InvalidDataException("Unterminated file name in the core dump.");
            ReadOnlySpan<byte> name = names[..end];
            // A file has several consecutive mappings: share its name.
            if (path.Length == 0 || !name.SequenceEqual(previous)) path = Encoding.UTF8.GetString(name);
            previous = name;
            names = names[(end + 1)..];

            ReadOnlySpan<byte> entry = note.Slice(HeaderBytes + i * EntryBytes, EntryBytes);
            ulong start = BinaryPrimitives.ReadUInt64LittleEndian(entry);
            ulong limit = BinaryPrimitives.ReadUInt64LittleEndian(entry[8..]);
            ulong pages = BinaryPrimitives.ReadUInt64LittleEndian(entry[16..]);
            if (limit <= start || pages > (ulong.MaxValue - (limit - start - 1)) / pageSize)
                throw new InvalidDataException("Invalid mapped file range in the core dump.");
            files.Add(new CrashMappedFile(start, limit, pages * pageSize, path));
        }

        Files = files;
    }

    private static void Skip(Stream stream, int count)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            while (count > 0)
            {
                int chunk = Math.Min(count, buffer.Length);
                stream.ReadExactly(buffer, 0, chunk);
                count -= chunk;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
