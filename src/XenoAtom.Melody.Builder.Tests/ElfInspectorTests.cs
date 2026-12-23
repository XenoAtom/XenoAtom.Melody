// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using XenoAtom.Melody.Builder.Elf;
using XenoAtom.UnixTools;

namespace XenoAtom.Melody.Builder.Tests;

[TestClass]
public sealed class ElfInspectorTests
{
    [TestMethod]
    public void Inspect_ParsesInterpDynamicNeededSonameDynSymAndNonExecGnuStack()
    {
        var elfBytes = BuildMinimalElf64(
            fileType: ElfType.SharedObject,
            machine: ElfMachine.X86_64,
            interpreter: "/lib/ld-musl-x86_64.so.1",
            soname: "libsample.so.1",
            needed: ["libc.musl-x86_64.so.1", "libz.so.1"],
            undefinedSymbols: [("write", 1, 2), ("__cxa_finalize", 2, 2)],
            includeGnuStack: true,
            executableStack: false,
            includeSectionHeaders: true);

        var result = ElfInspector.Inspect(elfBytes);

        Assert.AreEqual(ElfType.SharedObject, result.FileType);
        Assert.AreEqual(ElfMachine.X86_64, result.Machine);
        Assert.IsTrue(result.IsLittleEndian);
        Assert.AreEqual("/lib/ld-musl-x86_64.so.1", result.Interpreter);
        Assert.AreEqual("libsample.so.1", result.Soname);
        CollectionAssert.AreEqual(new[] { "libc.musl-x86_64.so.1", "libz.so.1" }, result.NeededLibraries.ToArray());
        Assert.IsTrue(result.HasGnuStackHeader);
        Assert.IsFalse(result.HasExecutableStack);
        Assert.AreEqual(2, result.UndefinedSymbols.Count);
        Assert.AreEqual("write", result.UndefinedSymbols[0].Name);
        Assert.IsFalse(result.UndefinedSymbols[0].IsWeak);
        Assert.AreEqual("__cxa_finalize", result.UndefinedSymbols[1].Name);
        Assert.IsTrue(result.UndefinedSymbols[1].IsWeak);
    }

    [TestMethod]
    public void Inspect_StrippedBinaryWithoutSectionHeaders_ResolvesDtStrTabViaPtLoad()
    {
        var elfBytes = BuildMinimalElf64(
            fileType: ElfType.SharedObject,
            machine: ElfMachine.AArch64,
            interpreter: null,
            soname: "libstripped.so.1",
            needed: ["libc.musl-aarch64.so.1"],
            undefinedSymbols: [],
            includeGnuStack: true,
            executableStack: false,
            includeSectionHeaders: false);

        var result = ElfInspector.Inspect(elfBytes);

        Assert.AreEqual(ElfMachine.AArch64, result.Machine);
        Assert.AreEqual("libstripped.so.1", result.Soname);
        CollectionAssert.AreEqual(new[] { "libc.musl-aarch64.so.1" }, result.NeededLibraries.ToArray());
        Assert.IsTrue(result.HasGnuStackHeader);
        Assert.IsFalse(result.HasExecutableStack);
    }

    [TestMethod]
    public void AuditFreestandingShim_PassesForCleanZeroDependencyNonExecStackShim()
    {
        var shimBytes = BuildMinimalElf64(
            fileType: ElfType.SharedObject,
            machine: ElfMachine.X86_64,
            interpreter: null,
            soname: "libxenoatom_melody_linux.so.1",
            needed: [],
            undefinedSymbols: [],
            includeGnuStack: true,
            executableStack: false,
            includeSectionHeaders: true);

        var inspected = ElfInspector.Inspect(shimBytes);
        var audit = ElfInspector.AuditFreestandingShim(inspected, ElfMachine.X86_64);

        Assert.IsTrue(audit.IsValid, string.Join("; ", audit.Violations));
    }

    [TestMethod]
    public void AuditFreestandingShim_FailsOnLibcDependencyUndefinedSymbolOrExecutableStack()
    {
        var badShimBytes = BuildMinimalElf64(
            fileType: ElfType.SharedObject,
            machine: ElfMachine.X86_64,
            interpreter: null,
            soname: "libxenoatom_melody_linux.so.1",
            needed: ["libc.musl-x86_64.so.1"],
            undefinedSymbols: [("malloc", 1, 2)],
            includeGnuStack: true,
            executableStack: true,
            includeSectionHeaders: true);

        var inspected = ElfInspector.Inspect(badShimBytes);
        var audit = ElfInspector.AuditFreestandingShim(inspected, ElfMachine.X86_64);

        Assert.IsFalse(audit.IsValid);
        Assert.IsTrue(audit.Violations.Any(v => v.Contains("DT_NEEDED", StringComparison.Ordinal)));
        Assert.IsTrue(audit.Violations.Any(v => v.Contains("malloc", StringComparison.Ordinal)));
        Assert.IsTrue(audit.Violations.Any(v => v.Contains("executable stack", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public void AuditNativeClosure_ReportsMissingLibrariesAndPassesWhenComplete()
    {
        var appBytes = BuildMinimalElf64(
            fileType: ElfType.SharedObject,
            machine: ElfMachine.X86_64,
            interpreter: "/lib/ld-musl-x86_64.so.1",
            soname: null,
            needed: ["libc.musl-x86_64.so.1"],
            undefinedSymbols: [],
            includeGnuStack: true,
            executableStack: false,
            includeSectionHeaders: true);

        var libcBytes = BuildMinimalElf64(
            fileType: ElfType.SharedObject,
            machine: ElfMachine.X86_64,
            interpreter: null,
            soname: "libc.musl-x86_64.so.1",
            needed: [],
            undefinedSymbols: [],
            includeGnuStack: true,
            executableStack: false,
            includeSectionHeaders: true);

        var fs = new UnixInMemoryFileSystem();
        fs.CreateFile("/init", new UnixFileContent(appBytes), createIntermediateDirectories: true);

        var missingAudit = ElfInspector.AuditNativeClosure(fs);
        Assert.IsFalse(missingAudit.IsValid);
        Assert.IsTrue(missingAudit.Violations.Any(v => v.Contains("ld-musl-x86_64.so.1", StringComparison.Ordinal)));
        Assert.IsTrue(missingAudit.Violations.Any(v => v.Contains("libc.musl-x86_64.so.1", StringComparison.Ordinal)));

        fs.CreateFile("/lib/libc.musl-x86_64.so.1", new UnixFileContent(libcBytes), createIntermediateDirectories: true);
        fs.CreateSymbolicLink("/lib/ld-musl-x86_64.so.1", "libc.musl-x86_64.so.1", createIntermediateDirectories: true);

        var completeAudit = ElfInspector.AuditNativeClosure(fs);
        Assert.IsTrue(completeAudit.IsValid, string.Join("; ", completeAudit.Violations));
    }

    [TestMethod]
    public void Inspect_RejectsInvalidMagicOrTruncatedBuffer()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => ElfInspector.Inspect("NOTELF"u8));
        Assert.ThrowsExactly<InvalidDataException>(() => ElfInspector.Inspect(new byte[128]));
    }

    internal static byte[] BuildMinimalElf64(
        ElfType fileType,
        ElfMachine machine,
        string? interpreter,
        string? soname,
        string[] needed,
        (string Name, byte Binding, byte Type)[] undefinedSymbols,
        bool includeGnuStack,
        bool executableStack,
        bool includeSectionHeaders,
        string? rpath = null,
        string? runpath = null)
    {
        // Build .dynstr table
        var dynStr = new MemoryStream();
        dynStr.WriteByte(0); // index 0 = empty string
        uint AddStr(string s)
        {
            var off = (uint)dynStr.Position;
            dynStr.Write(Encoding.UTF8.GetBytes(s));
            dynStr.WriteByte(0);
            return off;
        }

        var neededOffsets = needed.Select(AddStr).ToArray();
        uint? sonameOffset = soname is not null ? AddStr(soname) : null;
        uint? rpathOffset = rpath is not null ? AddStr(rpath) : null;
        uint? runpathOffset = runpath is not null ? AddStr(runpath) : null;
        var symEntries = undefinedSymbols.Select(s => (NameOff: AddStr(s.Name), s.Binding, s.Type)).ToArray();
        var dynStrBytes = dynStr.ToArray();

        // Build .dynsym table (index 0 = null symbol)
        var dynSymBytes = new byte[(1 + symEntries.Length) * 24];
        for (var i = 0; i < symEntries.Length; i++)
        {
            var off = (i + 1) * 24;
            BinaryPrimitives.WriteUInt32LittleEndian(dynSymBytes.AsSpan(off, 4), symEntries[i].NameOff);
            dynSymBytes[off + 4] = (byte)((symEntries[i].Binding << 4) | (symEntries[i].Type & 0x0F));
            BinaryPrimitives.WriteUInt16LittleEndian(dynSymBytes.AsSpan(off + 6, 2), 0); // SHN_UNDEF
        }

        var interpBytes = interpreter is not null ? Encoding.UTF8.GetBytes(interpreter + "\0") : Array.Empty<byte>();

        // Program headers: PT_LOAD + PT_DYNAMIC + optional PT_INTERP + optional PT_GNU_STACK
        var phCount = 2 + (interpBytes.Length > 0 ? 1 : 0) + (includeGnuStack ? 1 : 0);
        const int ehdrSize = 64;
        const int phdrSize = 56;
        const int shdrSize = 64;

        var phOff = ehdrSize;
        var dataStart = phOff + phCount * phdrSize;
        var cursor = Align8(dataStart);

        var interpOff = cursor;
        cursor = Align8(cursor + interpBytes.Length);

        var dynStrOff = cursor;
        cursor = Align8(cursor + dynStrBytes.Length);

        var dynSymOff = cursor;
        cursor = Align8(cursor + dynSymBytes.Length);

        // Build PT_DYNAMIC entries: DT_STRTAB, DT_STRSZ, DT_NEEDED..., DT_SONAME?, DT_NULL
        var dynEntries = new List<(long Tag, ulong Val)>
        {
            (5, (ulong)dynStrOff),               // DT_STRTAB (vaddr == file offset because PT_LOAD vaddr=0, offset=0)
            (10, (ulong)dynStrBytes.Length),     // DT_STRSZ
        };
        foreach (var nOff in neededOffsets)
        {
            dynEntries.Add((1, nOff));           // DT_NEEDED
        }

        if (sonameOffset is { } sOff)
        {
            dynEntries.Add((14, sOff));          // DT_SONAME
        }
        if (rpathOffset is { } rp) dynEntries.Add((15, rp));
        if (runpathOffset is { } rnp) dynEntries.Add((29, rnp));

        dynEntries.Add((0, 0));                  // DT_NULL

        var dynamicOff = cursor;
        var dynamicSize = dynEntries.Count * 16;
        cursor = Align8(cursor + dynamicSize);

        var shOff = includeSectionHeaders ? cursor : 0;
        var shCount = includeSectionHeaders ? 4 : 0; // null, .dynstr, .dynsym, .dynamic
        var totalSize = includeSectionHeaders ? cursor + shCount * shdrSize : cursor;

        var buf = new byte[totalSize];

        // ELF64 header
        buf[0] = 0x7F;
        buf[1] = (byte)'E';
        buf[2] = (byte)'L';
        buf[3] = (byte)'F';
        buf[4] = 2; // ELFCLASS64
        buf[5] = 1; // ELFDATA2LSB
        buf[6] = 1; // EV_CURRENT
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(16, 2), (ushort)fileType);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(18, 2), (ushort)machine);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(20, 4), 1); // EV_CURRENT
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(32, 8), (ulong)phOff);
        BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(40, 8), (ulong)shOff);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(52, 2), ehdrSize);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(54, 2), phdrSize);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(56, 2), (ushort)phCount);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(58, 2), shdrSize);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(60, 2), (ushort)shCount);

        // Write payload buffers
        interpBytes.CopyTo(buf, interpOff);
        dynStrBytes.CopyTo(buf, dynStrOff);
        dynSymBytes.CopyTo(buf, dynSymOff);
        for (var i = 0; i < dynEntries.Count; i++)
        {
            var off = dynamicOff + i * 16;
            BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(off, 8), dynEntries[i].Tag);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(off + 8, 8), dynEntries[i].Val);
        }

        // Write program headers
        var phIndex = 0;
        void WritePhdr(uint pType, uint pFlags, ulong pOffset, ulong pVaddr, ulong pFilesz, ulong pMemsz)
        {
            var off = phOff + phIndex++ * phdrSize;
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off, 4), pType);
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off + 4, 4), pFlags);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(off + 8, 8), pOffset);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(off + 16, 8), pVaddr);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(off + 24, 8), pVaddr);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(off + 32, 8), pFilesz);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(off + 40, 8), pMemsz);
            BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(off + 48, 8), 0x1000);
        }

        WritePhdr(1 /* PT_LOAD */, 5, 0, 0, (ulong)totalSize, (ulong)totalSize);
        WritePhdr(2 /* PT_DYNAMIC */, 6, (ulong)dynamicOff, (ulong)dynamicOff, (ulong)dynamicSize, (ulong)dynamicSize);
        if (interpBytes.Length > 0)
        {
            WritePhdr(3 /* PT_INTERP */, 4, (ulong)interpOff, (ulong)interpOff, (ulong)interpBytes.Length, (ulong)interpBytes.Length);
        }

        if (includeGnuStack)
        {
            WritePhdr(0x6474e551 /* PT_GNU_STACK */, executableStack ? 7u : 6u, 0, 0, 0, 0);
        }

        // Write section headers: 0=NULL, 1=.dynstr (SHT_STRTAB=3), 2=.dynsym (SHT_DYNSYM=11), 3=.dynamic (SHT_DYNAMIC=6)
        if (includeSectionHeaders)
        {
            void WriteShdr(int idx, uint shType, ulong offset, ulong size, uint link, uint info, ulong entSize)
            {
                var off = shOff + idx * shdrSize;
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off + 4, 4), shType);
                BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(off + 24, 8), offset);
                BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(off + 32, 8), size);
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off + 40, 4), link);
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off + 44, 4), info);
                BinaryPrimitives.WriteUInt64LittleEndian(buf.AsSpan(off + 56, 8), entSize);
            }

            WriteShdr(1, 3, (ulong)dynStrOff, (ulong)dynStrBytes.Length, 0, 0, 0);
            WriteShdr(2, 11, (ulong)dynSymOff, (ulong)dynSymBytes.Length, 1, 1, 24);
            WriteShdr(3, 6, (ulong)dynamicOff, (ulong)dynamicSize, 1, 0, 16);
        }

        return buf;
    }

    private static int Align8(int value) => (value + 7) & ~7;
}
