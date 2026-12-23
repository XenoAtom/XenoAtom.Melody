// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using LibObjectFile.Elf;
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
    private static readonly ElfReaderOptions MetadataAndDynamicSymbolsOptions = new()
    {
        ReadMode = ElfReadMode.MetadataAndDynamicSymbols,
    };

    private static readonly ElfReaderOptions MetadataOnlyOptions = new()
    {
        ReadMode = ElfReadMode.MetadataOnly,
    };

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
        return Inspect(bytes.AsMemory(), includeDynamicSymbols: true);
    }

    /// <summary>
    /// Inspects an ELF64 binary from a byte span.
    /// </summary>
    /// <param name="data">Raw bytes of the ELF64 file.</param>
    /// <returns>The parsed <see cref="ElfInspectionResult"/>.</returns>
    /// <exception cref="InvalidDataException">Thrown if <paramref name="data"/> is not a valid ELF64 binary or has out-of-bounds headers.</exception>
    public static ElfInspectionResult Inspect(ReadOnlySpan<byte> data)
        => Inspect(data.ToArray().AsMemory(), includeDynamicSymbols: true);

    /// <summary>
    /// Inspects an ELF64 binary from a byte memory buffer without copying.
    /// </summary>
    /// <param name="data">Raw bytes of the ELF64 file.</param>
    /// <param name="includeDynamicSymbols">When <see langword="true"/>, reads <c>SHT_DYNSYM</c> for undefined-symbol auditing.</param>
    /// <returns>The parsed <see cref="ElfInspectionResult"/>.</returns>
    /// <exception cref="InvalidDataException">Thrown if <paramref name="data"/> is not a valid ELF64 binary or has out-of-bounds headers.</exception>
    public static ElfInspectionResult Inspect(ReadOnlyMemory<byte> data, bool includeDynamicSymbols = true)
    {
        var options = includeDynamicSymbols ? MetadataAndDynamicSymbolsOptions : MetadataOnlyOptions;
        if (!ElfFile.TryRead(data, out var elf, out var diagnostics, options))
        {
            var reason = diagnostics is { Messages.Count: > 0 }
                ? string.Join("; ", diagnostics.Messages.Select(static m => m.Message))
                : "Invalid ELF64 binary.";
            throw new InvalidDataException(reason);
        }

        if (elf.FileClass != ElfFileClass.Is64)
        {
            throw new InvalidDataException($"Unsupported ELF class {(byte)elf.FileClass}. Only ELF64 (class 2) is supported.");
        }

        bool hasGnuStack = false;
        bool gnuStackExec = false;
        foreach (var segment in elf.Segments)
        {
            if (segment.Type == ElfSegmentType.GnuStack)
            {
                hasGnuStack = true;
                gnuStackExec |= (segment.Flags.Value & (uint)ElfSegmentFlagsCore.Executable) != 0;
            }
        }

        var undefinedSymbols = new List<ElfUndefinedSymbol>();
        bool hasDynamicSymbolTable = false;
        if (includeDynamicSymbols)
        {
            foreach (var section in elf.Sections)
            {
                if (section is not ElfSymbolTable symTable || symTable.Type != ElfSectionType.DynamicLinkerSymbolTable)
                {
                    continue;
                }

                hasDynamicSymbolTable = true;
                foreach (var sym in symTable.Entries)
                {
                    if (sym.SectionLink.Section is null && sym.SectionLink.SpecialIndex == 0 && !string.IsNullOrEmpty(sym.Name.Value))
                    {
                        undefinedSymbols.Add(new ElfUndefinedSymbol(sym.Name.Value, (byte)sym.Bind, (byte)sym.Type));
                    }
                }
            }
        }

        var dynamicInfo = elf.DynamicInfo;
        return new ElfInspectionResult
        {
            FileType = (ElfType)(ushort)elf.FileType,
            Machine = (ElfMachine)elf.Arch.Value,
            IsLittleEndian = elf.Encoding == ElfEncoding.Lsb,
            Interpreter = elf.Interpreter,
            Soname = dynamicInfo?.Soname,
            NeededLibraries = dynamicInfo?.NeededLibraries ?? [],
            RPath = dynamicInfo?.RPath,
            RunPath = dynamicInfo?.RunPath,
            UndefinedSymbols = undefinedSymbols,
            HasDynamicSymbolTable = hasDynamicSymbolTable,
            HasGnuStackHeader = hasGnuStack,
            HasExecutableStack = hasGnuStack ? gnuStackExec : true,
        };
    }

    /// <summary>
    /// Audits a freestanding native shim (such as <c>libxenoatom_melody_linux.so</c>) to prove:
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
                var elf = Inspect(bytes.AsMemory(), includeDynamicSymbols: false);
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
}
