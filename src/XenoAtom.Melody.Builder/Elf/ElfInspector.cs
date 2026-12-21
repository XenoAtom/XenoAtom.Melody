// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using XenoAtom.UnixTools;

namespace XenoAtom.Melody.Builder.Elf;

/// <summary>
/// ELF object file type (<c>e_type</c>).
/// </summary>
public enum ElfType : ushort
{
    /// <summary>No file type.</summary>
    None = 0,

    /// <summary>Relocatable file.</summary>
    Relocatable = 1,

    /// <summary>Executable file.</summary>
    Executable = 2,

    /// <summary>Shared object file (or PIE executable).</summary>
    SharedObject = 3,

    /// <summary>Core file.</summary>
    Core = 4,
}

/// <summary>
/// ELF target machine architecture (<c>e_machine</c>).
/// </summary>
public enum ElfMachine : ushort
{
    /// <summary>Unspecified machine.</summary>
    None = 0,

    /// <summary>AMD x86-64 architecture.</summary>
    X86_64 = 62,

    /// <summary>ARM 64-bit (AArch64) architecture.</summary>
    AArch64 = 183,
}

/// <summary>
/// Represents an undefined symbol imported in <c>SHT_DYNSYM</c>.
/// </summary>
/// <param name="Name">Symbol name.</param>
/// <param name="Binding">ELF symbol binding (<c>STB_LOCAL=0</c>, <c>STB_GLOBAL=1</c>, <c>STB_WEAK=2</c>).</param>
/// <param name="Type">ELF symbol type (<c>STT_NOTYPE=0</c>, <c>STT_OBJECT=1</c>, <c>STT_FUNC=2</c>, etc.).</param>
public sealed record ElfUndefinedSymbol(string Name, byte Binding, byte Type)
{
    /// <summary>
    /// Gets a value indicating whether this symbol has weak binding (<c>STB_WEAK</c>).
    /// </summary>
    public bool IsWeak => Binding == 2;
}

/// <summary>
/// Result of inspecting an ELF64 binary.
/// </summary>
public sealed class ElfInspectionResult
{
    /// <summary>
    /// Gets the ELF object file type.
    /// </summary>
    public required ElfType FileType { get; init; }

    /// <summary>
    /// Gets the ELF target machine architecture.
    /// </summary>
    public required ElfMachine Machine { get; init; }

    /// <summary>
    /// Gets a value indicating whether the binary is little-endian.
    /// </summary>
    public required bool IsLittleEndian { get; init; }

    /// <summary>
    /// Gets the ELF interpreter path from <c>PT_INTERP</c>, or <see langword="null"/> if none.
    /// </summary>
    public string? Interpreter { get; init; }

    /// <summary>
    /// Gets the <c>DT_SONAME</c> value, if present.
    /// </summary>
    public string? Soname { get; init; }

    /// <summary>
    /// Gets the list of <c>DT_NEEDED</c> shared library names.
    /// </summary>
    public IReadOnlyList<string> NeededLibraries { get; init; } = [];

    /// <summary>
    /// Gets the <c>DT_RPATH</c> search path string, if present.
    /// </summary>
    public string? RPath { get; init; }

    /// <summary>
    /// Gets the <c>DT_RUNPATH</c> search path string, if present.
    /// </summary>
    public string? RunPath { get; init; }

    /// <summary>
    /// Gets the list of undefined dynamic symbols from <c>SHT_DYNSYM</c>.
    /// </summary>
    public IReadOnlyList<ElfUndefinedSymbol> UndefinedSymbols { get; init; } = [];

    /// <summary>Gets whether a dynamic symbol table was available for import auditing.</summary>
    public bool HasDynamicSymbolTable { get; init; }

    /// <summary>
    /// Gets a value indicating whether a <c>PT_GNU_STACK</c> program header is present.
    /// </summary>
    public bool HasGnuStackHeader { get; init; }

    /// <summary>
    /// Gets a value indicating whether the stack is executable (<c>PF_X</c> set on <c>PT_GNU_STACK</c>,
    /// conservatively reported as <see langword="true"/> when <c>PT_GNU_STACK</c> is absent).
    /// </summary>
    public bool HasExecutableStack { get; init; }
}

/// <summary>
/// Result of auditing a freestanding shim or a native filesystem dependency closure.
/// </summary>
/// <param name="Violations">List of audit violations. Empty when the audit passes.</param>
public sealed record ElfAuditResult(IReadOnlyList<string> Violations)
{
    /// <summary>
    /// Gets a value indicating whether the audit succeeded with zero violations.
    /// </summary>
    public bool IsValid => Violations.Count == 0;
}

/// <summary>
/// Pure C# ELF64 parser and binary security/closure auditor.
/// Reads <c>PT_INTERP</c>, <c>PT_DYNAMIC</c> (<c>DT_NEEDED</c>, <c>DT_SONAME</c>, <c>DT_RPATH</c>, <c>DT_RUNPATH</c>),
/// <c>PT_GNU_STACK</c>, and <c>SHT_DYNSYM</c> without executing any extracted binary.
/// </summary>
public static class ElfInspector
{
    private const byte ElfClass64 = 2;
    private const byte ElfData2Lsb = 1;
    private const byte ElfData2Msb = 2;

    private const uint PtLoad = 1;
    private const uint PtDynamic = 2;
    private const uint PtInterp = 3;
    private const uint PtGnuStack = 0x6474e551;

    private const uint PfX = 0x1;

    private const uint ShtStrTab = 3;
    private const uint ShtDynamic = 6;
    private const uint ShtDynSym = 11;

    private const long DtNull = 0;
    private const long DtNeeded = 1;
    private const long DtStrTab = 5;
    private const long DtStrSz = 10;
    private const long DtSoname = 14;
    private const long DtRPath = 15;
    private const long DtRunPath = 29;

    private const int Elf64HeaderSize = 64;
    private const int Elf64PhdrMinSize = 56;
    private const int Elf64ShdrMinSize = 64;
    private const int Elf64SymMinSize = 24;

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="data"/> starts with the 4-byte ELF magic (<c>\x7fELF</c>).
    /// </summary>
    /// <param name="data">Candidate binary prefix.</param>
    /// <returns><see langword="true"/> if ELF magic matches.</returns>
    public static bool IsElf(ReadOnlySpan<byte> data)
        => data.Length >= 4 && data[0] == 0x7F && data[1] == (byte)'E' && data[2] == (byte)'L' && data[3] == (byte)'F';

    /// <summary>
    /// Inspects an ELF64 binary file on disk.
    /// </summary>
    /// <param name="filePath">Path to the ELF64 file.</param>
    /// <returns>The parsed <see cref="ElfInspectionResult"/>.</returns>
    public static ElfInspectionResult InspectFile(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var bytes = File.ReadAllBytes(filePath);
        return Inspect(bytes);
    }

    /// <summary>
    /// Inspects an ELF64 binary from a byte span.
    /// </summary>
    /// <param name="data">Raw bytes of the ELF64 file.</param>
    /// <returns>The parsed <see cref="ElfInspectionResult"/>.</returns>
    /// <exception cref="InvalidDataException">Thrown if <paramref name="data"/> is not a valid ELF64 binary or has out-of-bounds headers.</exception>
    public static ElfInspectionResult Inspect(ReadOnlySpan<byte> data)
    {
        if (data.Length < Elf64HeaderSize)
        {
            throw new InvalidDataException($"Buffer too small ({data.Length} bytes) to be an ELF64 binary.");
        }

        if (!IsElf(data))
        {
            throw new InvalidDataException("Invalid ELF magic header.");
        }

        if (data[4] != ElfClass64)
        {
            throw new InvalidDataException($"Unsupported ELF class {data[4]}. Only ELF64 (class 2) is supported.");
        }

        var isLittleEndian = data[5] switch
        {
            ElfData2Lsb => true,
            ElfData2Msb => false,
            _ => throw new InvalidDataException($"Invalid ELF endianness indicator {data[5]}."),
        };

        var fileType = (ElfType)ReadUInt16(data, 16, isLittleEndian);
        var machine = (ElfMachine)ReadUInt16(data, 18, isLittleEndian);
        var phoff = ReadUInt64(data, 32, isLittleEndian);
        var shoff = ReadUInt64(data, 40, isLittleEndian);
        var phentsize = ReadUInt16(data, 54, isLittleEndian);
        var phnum = ReadUInt16(data, 56, isLittleEndian);
        var shentsize = ReadUInt16(data, 58, isLittleEndian);
        var shnum = ReadUInt16(data, 60, isLittleEndian);
        if (data[6] != 1 || ReadUInt32(data, 20, isLittleEndian) != 1 ||
            ReadUInt16(data, 52, isLittleEndian) != Elf64HeaderSize)
        {
            throw new InvalidDataException("Invalid ELF64 header version or size.");
        }
        if (phnum == ushort.MaxValue || (shoff != 0 && shnum == 0))
        {
            throw new InvalidDataException("Extended ELF header counts are not supported.");
        }
        if (phnum > 0) ValidateRange(data.Length, phoff, (ulong)phnum * phentsize, "program header table");
        if (shnum > 0) ValidateRange(data.Length, shoff, (ulong)shnum * shentsize, "section header table");

        var loadSegments = new List<(ulong VAddr, ulong Offset, ulong FileSz, ulong MemSz)>();
        string? interpreter = null;
        var hasGnuStack = false;
        var gnuStackExec = false;
        (ulong Offset, ulong Size)? ptDynamicRange = null;

        if (phnum > 0)
        {
            if (phentsize < Elf64PhdrMinSize)
            {
                throw new InvalidDataException($"Invalid ELF64 program header size {phentsize}.");
            }

            for (var i = 0; i < phnum; i++)
            {
                var entryOffset = checked((ulong)phoff + (ulong)i * phentsize);
                ValidateRange(data.Length, entryOffset, Elf64PhdrMinSize, "program header");
                var off = (int)entryOffset;

                var pType = ReadUInt32(data, off, isLittleEndian);
                var pFlags = ReadUInt32(data, off + 4, isLittleEndian);
                var pOffset = ReadUInt64(data, off + 8, isLittleEndian);
                var pVaddr = ReadUInt64(data, off + 16, isLittleEndian);
                var pFilesz = ReadUInt64(data, off + 32, isLittleEndian);
                var pMemsz = ReadUInt64(data, off + 40, isLittleEndian);

                switch (pType)
                {
                    case PtLoad:
                        ValidateRange(data.Length, pOffset, pFilesz, "PT_LOAD");
                        if (pFilesz > pMemsz || pMemsz > ulong.MaxValue - pVaddr)
                        {
                            throw new InvalidDataException("Invalid PT_LOAD memory range.");
                        }
                        loadSegments.Add((pVaddr, pOffset, pFilesz, pMemsz));
                        break;

                    case PtInterp:
                        if (pFilesz > 0)
                        {
                            ValidateRange(data.Length, pOffset, pFilesz, "PT_INTERP");
                            var interpSlice = data.Slice((int)pOffset, (int)pFilesz);
                            var nul = interpSlice.IndexOf((byte)0);
                            if (nul <= 0) throw new InvalidDataException("PT_INTERP must contain a terminated nonempty path.");
                            interpSlice = interpSlice[..nul];

                            interpreter = Encoding.UTF8.GetString(interpSlice);
                        }

                        break;

                    case PtDynamic:
                        if (ptDynamicRange is not null) throw new InvalidDataException("Duplicate PT_DYNAMIC.");
                        ValidateRange(data.Length, pOffset, pFilesz, "PT_DYNAMIC");
                        ptDynamicRange = (pOffset, pFilesz);
                        break;

                    case PtGnuStack:
                        hasGnuStack = true;
                        gnuStackExec |= (pFlags & PfX) != 0;
                        break;
                }
            }
        }

        var sections = new List<SectionHeader>();
        if (shnum > 0)
        {
            if (shentsize < Elf64ShdrMinSize)
            {
                throw new InvalidDataException($"Invalid ELF64 section header size {shentsize}.");
            }

            for (var i = 0; i < shnum; i++)
            {
                var entryOffset = checked(shoff + (ulong)i * shentsize);
                ValidateRange(data.Length, entryOffset, Elf64ShdrMinSize, "section header");
                var off = (int)entryOffset;

                sections.Add(new SectionHeader(
                    Type: ReadUInt32(data, off + 4, isLittleEndian),
                    Offset: ReadUInt64(data, off + 24, isLittleEndian),
                    Size: ReadUInt64(data, off + 32, isLittleEndian),
                    Link: ReadUInt32(data, off + 40, isLittleEndian),
                    EntSize: ReadUInt64(data, off + 56, isLittleEndian)));
            }
        }

        // Parse dynamic table (from PT_DYNAMIC, or fallback to SHT_DYNAMIC).
        var needed = new List<string>();
        string? soname = null;
        string? rpath = null;
        string? runpath = null;

        SectionHeader? shtDynamic = null;
        foreach (var sec in sections)
        {
            if (sec.Type == ShtDynamic)
            {
                shtDynamic = sec;
                break;
            }
        }

        (ulong Offset, ulong Size)? dynamicRange = ptDynamicRange;
        if (dynamicRange is null && shtDynamic is { } dynSec)
        {
            ValidateRange(data.Length, dynSec.Offset, dynSec.Size, "SHT_DYNAMIC");
            dynamicRange = (dynSec.Offset, dynSec.Size);
        }

        if (dynamicRange is { } dyn)
        {
            if (dyn.Size == 0 || dyn.Size % 16 != 0)
            {
                throw new InvalidDataException("Invalid dynamic table size.");
            }
            var neededOffsets = new List<ulong>();
            ulong? sonameOff = null;
            ulong? rpathOff = null;
            ulong? runpathOff = null;
            ulong? dtStrTabVaddr = null;
            ulong? dtStrSz = null;

            var count = dyn.Size / 16;
            var terminated = false;
            for (ulong i = 0; i < count; i++)
            {
                var off = (int)(dyn.Offset + i * 16);
                var tag = ReadInt64(data, off, isLittleEndian);
                var val = ReadUInt64(data, off + 8, isLittleEndian);

                if (tag == DtNull)
                {
                    terminated = true;
                    break;
                }

                switch (tag)
                {
                    case DtNeeded:
                        neededOffsets.Add(val);
                        break;
                    case DtSoname:
                        sonameOff = val;
                        break;
                    case DtRPath:
                        rpathOff = val;
                        break;
                    case DtRunPath:
                        runpathOff = val;
                        break;
                    case DtStrTab:
                        dtStrTabVaddr = val;
                        break;
                    case DtStrSz:
                        dtStrSz = val;
                        break;
                }
            }

            if (!terminated) throw new InvalidDataException("Dynamic table is missing DT_NULL.");
            // The loader uses PT_DYNAMIC, not section metadata, when both exist.
            ReadOnlySpan<byte> dynStr = default;
            if (dtStrTabVaddr is { } strVaddr && dtStrSz is { } strSize && ptDynamicRange is not null)
            {
                if (!TryMapVaddrToOffset(loadSegments, strVaddr, strSize, out var strFileOffset))
                {
                    throw new InvalidDataException("DT_STRTAB is not wholly backed by a PT_LOAD file range.");
                }
                ValidateRange(data.Length, strFileOffset, strSize, "DT_STRTAB");
                dynStr = data.Slice((int)strFileOffset, (int)strSize);
            }
            else if (ptDynamicRange is null && shtDynamic is { } dynSection && dynSection.Link < sections.Count && sections[(int)dynSection.Link].Type == ShtStrTab)
            {
                var strSec = sections[(int)dynSection.Link];
                ValidateRange(data.Length, strSec.Offset, strSec.Size, "dynamic string table section");
                dynStr = data.Slice((int)strSec.Offset, (int)strSec.Size);
            }
            if (dynStr.IsEmpty && (neededOffsets.Count > 0 || sonameOff is not null || rpathOff is not null || runpathOff is not null))
            {
                throw new InvalidDataException("Dynamic strings require a valid string table.");
            }

            if (!dynStr.IsEmpty)
            {
                foreach (var nOff in neededOffsets)
                {
                    needed.Add(ReadNullTerminatedString(dynStr, nOff));
                }

                if (sonameOff is { } sOff)
                {
                    soname = ReadNullTerminatedString(dynStr, sOff);
                }

                if (rpathOff is { } rpOff)
                {
                    rpath = ReadNullTerminatedString(dynStr, rpOff);
                }

                if (runpathOff is { } rnpOff)
                {
                    runpath = ReadNullTerminatedString(dynStr, rnpOff);
                }
            }
        }

        // Parse SHT_DYNSYM undefined symbols.
        var undefinedSymbols = new List<ElfUndefinedSymbol>();
        foreach (var sec in sections)
        {
            if (sec.Type != ShtDynSym)
            {
                continue;
            }

            if (sec.Link >= sections.Count || sections[(int)sec.Link].Type != ShtStrTab)
            {
                throw new InvalidDataException("SHT_DYNSYM references an invalid string table section.");
            }

            ValidateRange(data.Length, sec.Offset, sec.Size, "SHT_DYNSYM");
            var strSec = sections[(int)sec.Link];
            ValidateRange(data.Length, strSec.Offset, strSec.Size, "SHT_DYNSYM string table");
            var symStr = data.Slice((int)strSec.Offset, (int)strSec.Size);

            if (sec.EntSize < Elf64SymMinSize || sec.Size % sec.EntSize != 0)
            {
                throw new InvalidDataException("Invalid SHT_DYNSYM entry size or truncated symbol table.");
            }
            var entSize = sec.EntSize;
            var symCount = sec.Size / entSize;

            for (ulong i = 0; i < symCount; i++)
            {
                var off = (int)(sec.Offset + i * entSize);
                var stName = ReadUInt32(data, off, isLittleEndian);
                var stInfo = data[off + 4];
                var stShndx = ReadUInt16(data, off + 6, isLittleEndian);

                if (stShndx == 0 && stName != 0)
                {
                    var symName = ReadNullTerminatedString(symStr, stName);
                    if (symName.Length > 0)
                    {
                        var binding = (byte)(stInfo >> 4);
                        var type = (byte)(stInfo & 0x0F);
                        undefinedSymbols.Add(new ElfUndefinedSymbol(symName, binding, type));
                    }
                }
            }
        }

        return new ElfInspectionResult
        {
            FileType = fileType,
            Machine = machine,
            IsLittleEndian = isLittleEndian,
            Interpreter = interpreter,
            Soname = soname,
            NeededLibraries = needed,
            RPath = rpath,
            RunPath = runpath,
            UndefinedSymbols = undefinedSymbols,
            HasDynamicSymbolTable = sections.Exists(static s => s.Type == ShtDynSym),
            HasGnuStackHeader = hasGnuStack,
            HasExecutableStack = hasGnuStack ? gnuStackExec : true,
        };
    }

    /// <summary>
    /// Audits a freestanding native shim (such as <c>libxenoatom_linux.so</c>) to prove:
    /// shared object (<c>ET_DYN</c>), no <c>PT_INTERP</c>, zero <c>DT_NEEDED</c> libraries,
    /// zero strong undefined dynamic symbols (zero libc imports), and an explicit non-executable <c>PT_GNU_STACK</c>.
    /// </summary>
    /// <param name="inspection">The parsed ELF64 inspection result.</param>
    /// <param name="expectedMachine">Optional expected machine architecture.</param>
    /// <returns>The audit result containing any violations.</returns>
    public static ElfAuditResult AuditFreestandingShim(ElfInspectionResult inspection, ElfMachine? expectedMachine = null)
    {
        ArgumentNullException.ThrowIfNull(inspection);

        var violations = new List<string>();

        if (inspection.FileType != ElfType.SharedObject)
        {
            violations.Add($"Expected ELF SharedObject (ET_DYN), found {inspection.FileType}.");
        }

        if (expectedMachine is { } expected && inspection.Machine != expected)
        {
            violations.Add($"Expected ELF machine {expected}, found {inspection.Machine}.");
        }

        if (!string.IsNullOrEmpty(inspection.Interpreter))
        {
            violations.Add($"Freestanding shim must not declare PT_INTERP (found '{inspection.Interpreter}').");
        }

        if (inspection.NeededLibraries.Count > 0)
        {
            violations.Add($"Freestanding shim must have zero DT_NEEDED dependencies (found: {string.Join(", ", inspection.NeededLibraries)}).");
        }

        var strongUndef = new List<string>();
        if (!inspection.HasDynamicSymbolTable)
        {
            violations.Add("No SHT_DYNSYM table is available; absence of external imports cannot be verified.");
        }
        foreach (var sym in inspection.UndefinedSymbols)
        {
            if (!sym.IsWeak)
            {
                strongUndef.Add(sym.Name);
            }
        }

        if (strongUndef.Count > 0)
        {
            violations.Add($"Freestanding shim has undefined strong symbols (libc/external imports forbidden): {string.Join(", ", strongUndef)}.");
        }

        if (!inspection.HasGnuStackHeader)
        {
            violations.Add("Missing PT_GNU_STACK header; stack executability is not explicitly disabled.");
        }
        else if (inspection.HasExecutableStack)
        {
            violations.Add("PT_GNU_STACK has PF_X (executable stack) enabled.");
        }

        return new ElfAuditResult(violations);
    }

    /// <summary>
    /// Audits an entire <see cref="UnixInMemoryFileSystem"/> to verify that every ELF64 binary's
    /// <c>PT_INTERP</c> and <c>DT_NEEDED</c> dependencies exist within standard library search paths
    /// (<c>/lib</c>, <c>/usr/lib</c>, plus any <c>DT_RPATH</c>/<c>DT_RUNPATH</c>).
    /// </summary>
    /// <param name="fileSystem">The assembled in-memory Unix filesystem.</param>
    /// <param name="extraSearchPaths">Optional additional search directories (e.g. <c>/usr/dotnet/shared/...</c>).</param>
    /// <returns>The audit result listing any missing interpreters or shared libraries.</returns>
    public static ElfAuditResult AuditNativeClosure(
        UnixInMemoryFileSystem fileSystem,
        IEnumerable<string>? extraSearchPaths = null)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);

        var defaultSearchPaths = new List<string> { "/lib", "/usr/lib" };
        if (extraSearchPaths is not null)
        {
            foreach (var p in extraSearchPaths)
            {
                if (!string.IsNullOrWhiteSpace(p) && !defaultSearchPaths.Contains(p))
                {
                    defaultSearchPaths.Add(p);
                }
            }
        }

        var allFiles = new List<(string Path, UnixFile File)>();
        var allPaths = new HashSet<string>(StringComparer.Ordinal);
        CollectEntries(fileSystem.RootDirectory, allFiles, allPaths);

        var violations = new List<string>();
        var inspected = new List<(string Path, ElfInspectionResult Elf)>();
        var parsedFiles = new Dictionary<string, ElfInspectionResult>(StringComparer.Ordinal);

        foreach (var (path, file) in allFiles)
        {
            byte[] bytes;
            if (file.Content.Data is byte[] rawBytes)
            {
                bytes = rawBytes;
            }
            else
            {
                using var ms = new MemoryStream();
                file.Content.CopyTo(ms);
                bytes = ms.ToArray();
            }
            if (!IsElf(bytes))
            {
                continue;
            }

            try
            {
                var elf = Inspect(bytes);
                inspected.Add((path, elf));
                parsedFiles[path] = elf;
            }
            catch (InvalidDataException ex)
            {
                violations.Add($"Failed to parse ELF binary '{path}': {ex.Message}");
            }
        }

        foreach (var (path, elf) in inspected)
        {
            bool IsCompatibleFile(string candidate)
            {
                var resolved = ResolveGuestFile(fileSystem, candidate);
                return resolved is not null && parsedFiles.TryGetValue(resolved.FullPath, out var dependency) &&
                       dependency.Machine == elf.Machine && dependency.IsLittleEndian == elf.IsLittleEndian &&
                       dependency.FileType is ElfType.SharedObject or ElfType.Executable;
            }
            if (!string.IsNullOrEmpty(elf.Interpreter) && !IsCompatibleFile(elf.Interpreter))
            {
                violations.Add($"ELF '{path}' requires missing interpreter '{elf.Interpreter}'.");
            }

            var originDir = GetParentDirectory(path);
            var searchDirs = BuildSearchPaths(originDir, elf.RPath, elf.RunPath, defaultSearchPaths);

            foreach (var needed in elf.NeededLibraries)
            {
                var found = false;
                if (needed.Contains('/'))
                {
                    found = needed.StartsWith('/') && IsCompatibleFile(needed);
                }
                else foreach (var dir in searchDirs)
                {
                    var candidate = dir == "/" ? "/" + needed : dir.TrimEnd('/') + "/" + needed;
                    if (IsCompatibleFile(candidate))
                    {
                        found = true;
                        break;
                    }
                }

                if (!found)
                {
                    violations.Add($"ELF '{path}' requires missing shared library '{needed}'.");
                }
            }
        }

        return new ElfAuditResult(violations);
    }

    private static List<string> BuildSearchPaths(string originDir, string? rpath, string? runpath, List<string> defaults)
    {
        var result = new List<string>();
        void AddColonPaths(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            foreach (var item in raw.Split(':', StringSplitOptions.RemoveEmptyEntries))
            {
                var expanded = Regex.Replace(item, @"\$(?:ORIGIN(?![A-Za-z0-9_])|\{ORIGIN\})", _ => originDir);
                if (expanded.StartsWith('/') && !expanded.Contains('$') && !result.Contains(expanded))
                {
                    result.Add(expanded);
                }
            }
        }

        AddColonPaths(runpath ?? rpath);
        foreach (var d in defaults)
        {
            if (!result.Contains(d))
            {
                result.Add(d);
            }
        }

        return result;
    }

    private static void CollectEntries(
        UnixDirectory dir,
        List<(string Path, UnixFile File)> files,
        HashSet<string> allPaths)
    {
        foreach (var entry in dir.Entries)
        {
            var fullPath = entry.FullPath;
            allPaths.Add(fullPath);
            if (entry is UnixFile file)
            {
                files.Add((fullPath, file));
            }
            else if (entry is UnixDirectory subDir)
            {
                CollectEntries(subDir, files, allPaths);
            }
        }
    }

    private static string GetParentDirectory(string path)
    {
        var idx = path.LastIndexOf('/');
        return idx <= 0 ? "/" : path[..idx];
    }

    private static UnixFile? ResolveGuestFile(UnixInMemoryFileSystem fs, string path)
    {
        if (!path.StartsWith('/')) return null;
        var remaining = new LinkedList<string>(path.Split('/', StringSplitOptions.RemoveEmptyEntries));
        var resolved = new List<string>();
        var links = 0;
        UnixFileSystemEntry? entry = fs.RootDirectory;
        while (remaining.First is { } node)
        {
            remaining.RemoveFirst();
            var part = node.Value;
            if (part == ".") continue;
            if (part == "..")
            {
                if (resolved.Count == 0) return null;
                resolved.RemoveAt(resolved.Count - 1);
                entry = resolved.Count == 0 ? fs.RootDirectory : fs.GetEntry("/" + string.Join('/', resolved));
                continue;
            }
            var candidate = "/" + string.Join('/', resolved.Append(part));
            if (!fs.TryGetEntry(candidate, out entry)) return null;
            if (entry is UnixSymbolicLink link)
            {
                if (++links > 40 || string.IsNullOrEmpty(link.Target)) return null;
                if (link.Target.StartsWith('/')) resolved.Clear();
                var target = link.Target.Split('/', StringSplitOptions.RemoveEmptyEntries);
                for (var i = target.Length - 1; i >= 0; i--) remaining.AddFirst(target[i]);
            }
            else
            {
                resolved.Add(part);
                if (remaining.Count > 0 && entry is not UnixDirectory) return null;
            }
        }
        return entry as UnixFile;
    }

    private static bool TryMapVaddrToOffset(
        List<(ulong VAddr, ulong Offset, ulong FileSz, ulong MemSz)> loadSegments,
        ulong vaddr,
        ulong size,
        out ulong fileOffset)
    {
        foreach (var seg in loadSegments)
        {
            if (vaddr >= seg.VAddr && vaddr - seg.VAddr <= seg.FileSz &&
                size <= seg.FileSz - (vaddr - seg.VAddr))
            {
                fileOffset = seg.Offset + (vaddr - seg.VAddr);
                return true;
            }
        }

        fileOffset = 0;
        return false;
    }

    private static string ReadNullTerminatedString(ReadOnlySpan<byte> table, ulong offset)
    {
        if (offset >= (ulong)table.Length)
        {
            throw new InvalidDataException($"ELF string table offset {offset} is out of bounds (table size {table.Length}).");
        }

        var slice = table[(int)offset..];
        var nul = slice.IndexOf((byte)0);
        if (nul < 0)
        {
            throw new InvalidDataException("Unterminated ELF string.");
        }

        return Encoding.UTF8.GetString(slice[..nul]);
    }

    private static void ValidateRange(int bufferLength, ulong offset, ulong size, string context)
    {
        if (offset > (ulong)bufferLength || size > (ulong)bufferLength - offset)
        {
            throw new InvalidDataException(
                $"ELF64 {context} range [offset={offset}, size={size}] exceeds file length {bufferLength}.");
        }
    }

    private static ushort ReadUInt16(ReadOnlySpan<byte> data, int offset, bool littleEndian)
        => littleEndian
            ? BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset, 2))
            : BinaryPrimitives.ReadUInt16BigEndian(data.Slice(offset, 2));

    private static uint ReadUInt32(ReadOnlySpan<byte> data, int offset, bool littleEndian)
        => littleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4))
            : BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));

    private static ulong ReadUInt64(ReadOnlySpan<byte> data, int offset, bool littleEndian)
        => littleEndian
            ? BinaryPrimitives.ReadUInt64LittleEndian(data.Slice(offset, 8))
            : BinaryPrimitives.ReadUInt64BigEndian(data.Slice(offset, 8));

    private static long ReadInt64(ReadOnlySpan<byte> data, int offset, bool littleEndian)
        => littleEndian
            ? BinaryPrimitives.ReadInt64LittleEndian(data.Slice(offset, 8))
            : BinaryPrimitives.ReadInt64BigEndian(data.Slice(offset, 8));

    private readonly record struct SectionHeader(uint Type, ulong Offset, ulong Size, uint Link, ulong EntSize);
}
