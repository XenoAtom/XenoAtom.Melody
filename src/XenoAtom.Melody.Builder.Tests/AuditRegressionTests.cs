// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using XenoAtom.Melody.Builder.Alpine;
using XenoAtom.Melody.Builder.Cache;
using XenoAtom.Melody.Builder.Elf;
using XenoAtom.Melody.Builder.Kernel;
using XenoAtom.Melody.Builder.Packaging;
using XenoAtom.UnixTools;

namespace XenoAtom.Melody.Builder.Tests;

[TestClass]
public sealed class AuditRegressionTests
{
    [TestMethod]
    public void Apk_ControlPathsAreNormalizedBeforeSkipping()
    {
        using var apk = Archive(new PaxTarEntry(TarEntryType.RegularFile, "././.pre-install")
        {
            DataStream = new MemoryStream("control"u8.ToArray()),
        });
        var fs = new UnixInMemoryFileSystem();
        var report = ApkExtractor.ExtractToFileSystem(apk, fs);
        Assert.AreEqual(1, report.SkippedControlEntries.Count);
        Assert.IsFalse(fs.TryGetEntry("/.pre-install", out _));
    }

    [TestMethod]
    public void Apk_CutTarMembersAndStandardMembersAreBothRead()
    {
        using var apk = new MemoryStream();
        foreach (var cut in new[] { true, true, false })
        {
            using var tarBytes = new MemoryStream();
            using (var tar = new TarWriter(tarBytes, TarEntryFormat.Ustar, leaveOpen: true))
            {
                tar.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile, cut ? ".PKGINFO" : "usr/payload")
                {
                    DataStream = new MemoryStream("test"u8.ToArray()),
                });
            }
            using var gz = new GZipStream(apk, CompressionLevel.Fastest, leaveOpen: true);
            gz.Write(tarBytes.ToArray().AsSpan(0, cut ? 1024 : (int)tarBytes.Length));
        }
        apk.Position = 0;
        var fs = new UnixInMemoryFileSystem();
        ApkExtractor.ExtractToFileSystem(apk, fs);
        Assert.IsTrue(fs.TryGetEntry("/usr/payload", out _));
    }

    [TestMethod]
    public void Apk_DecompressedLimitIncludesSkippedControlData()
    {
        using var apk = Archive(new PaxTarEntry(TarEntryType.RegularFile, ".PKGINFO")
        {
            DataStream = new MemoryStream(new byte[4096]),
        });
        Assert.ThrowsExactly<InvalidDataException>(() => ApkExtractor.ExtractToFileSystem(apk,
            new UnixInMemoryFileSystem(), new ApkExtractionOptions { MaxDecompressedBytes = 1024 }));
    }

    [TestMethod]
    public void Apk_HostDoesNotOverwriteExistingFileByDefault()
    {
        WithDirectory(root =>
        {
            var path = Path.Combine(root, "file");
            File.WriteAllText(path, "original");
            using var apk = Archive(new PaxTarEntry(TarEntryType.RegularFile, "file")
            {
                DataStream = new MemoryStream("new"u8.ToArray()),
            });
            Assert.ThrowsExactly<InvalidDataException>(() => ApkExtractor.ExtractToDirectory(apk, root));
            Assert.AreEqual("original", File.ReadAllText(path));
        });
    }

    [TestMethod]
    public void Apk_HostRejectsExistingSymlinkAncestor()
    {
        WithDirectory(root =>
        {
            Directory.CreateDirectory(Path.Combine(root, "real"));
            Directory.CreateSymbolicLink(Path.Combine(root, "link"), "real");
            using var apk = Archive(new PaxTarEntry(TarEntryType.RegularFile, "link/file"));
            Assert.ThrowsExactly<InvalidDataException>(() => ApkExtractor.ExtractToDirectory(apk, root));
            Assert.IsFalse(File.Exists(Path.Combine(root, "real", "file")));
        });
    }

    [TestMethod]
    public void Apk_HardlinksMustReferToRegularFilesWithoutSymlinkAncestors()
    {
        using var apk = Archive(
            new PaxTarEntry(TarEntryType.RegularFile, "real/file"),
            new PaxTarEntry(TarEntryType.SymbolicLink, "link") { LinkName = "real" },
            new PaxTarEntry(TarEntryType.HardLink, "copy") { LinkName = "link/file" });
        Assert.ThrowsExactly<InvalidDataException>(() => ApkExtractor.ExtractToFileSystem(apk, new UnixInMemoryFileSystem()));
    }

    [TestMethod]
    public void Apk_HostRejectsComposedSymlinkEscapeBeforeCreatingLinks()
    {
        WithDirectory(root =>
        {
            using var apk = Archive(
                new PaxTarEntry(TarEntryType.SymbolicLink, "a") { LinkName = "." },
                new PaxTarEntry(TarEntryType.SymbolicLink, "b") { LinkName = "a/../outside" });
            Assert.ThrowsExactly<InvalidDataException>(() => ApkExtractor.ExtractToDirectory(apk, root));
            Assert.AreEqual(0, Directory.GetFileSystemEntries(root).Length);
        });
    }

    [TestMethod]
    public void ApkIndex_RejectsTraversalDuplicateIndexFieldsAndInvalidSizes()
    {
        using var badName = Archive(new PaxTarEntry(TarEntryType.RegularFile, "../APKINDEX") { DataStream = new MemoryStream("P:a\nV:1\n"u8.ToArray()) });
        Assert.ThrowsExactly<InvalidDataException>(() => ApkIndexParser.ParseIndexArchive(badName));
        using var duplicate = Archive(
            new PaxTarEntry(TarEntryType.RegularFile, "APKINDEX") { DataStream = new MemoryStream("P:a\nV:1\n"u8.ToArray()) },
            new PaxTarEntry(TarEntryType.RegularFile, "./APKINDEX") { DataStream = new MemoryStream("P:b\nV:1\n"u8.ToArray()) });
        Assert.ThrowsExactly<InvalidDataException>(() => ApkIndexParser.ParseIndexArchive(duplicate));
        foreach (var text in new[] { "P:a\nP:b\nV:1", "P:a\nV:../1", "P:a\nV:1\nS:-1", "P:a\nV:1\nI:huge" })
            Assert.ThrowsExactly<InvalidDataException>(() => ApkIndexParser.Parse(text));
    }

    [TestMethod]
    public void Feed_EnforcesPackageAndVirtualVersionsAndVirtualConflicts()
    {
        var feed = new AlpinePackageFeed(ApkIndexParser.Parse("P:a\nV:2.0-r1\np:so:liba.so=3\n\nP:b\nV:1\nD:!so:liba.so\n"));
        Assert.IsTrue(feed.TryResolveDependency("a>=2.0", out _));
        Assert.IsFalse(feed.TryResolveDependency("a=1", out _));
        Assert.IsFalse(feed.TryResolveDependency("so:liba.so>=4", out _));
        Assert.IsTrue(feed.TryResolveDependency("so:liba.so>=2", out _));
        Assert.ThrowsExactly<InvalidDataException>(() => feed.ResolveClosure(["a", "b"]));
        Assert.ThrowsExactly<InvalidDataException>(() => new AlpinePackageFeed(ApkIndexParser.Parse("P:a\nV:1\n\nP:a\nV:2\n")));
    }

    [TestMethod]
    public void Elf_UnmappedDynamicStringsFailClosed()
    {
        var bytes = Elf(needed: ["libmissing.so"], sections: false);
        var dynamicOffset = (int)BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(128));
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(dynamicOffset + 8), ulong.MaxValue);
        Assert.ThrowsExactly<InvalidDataException>(() => ElfInspector.Inspect(bytes));
    }

    [TestMethod]
    public void Elf_InvalidDynsymEntrySizeIsRejected()
    {
        var bytes = Elf();
        var sectionOffset = (int)BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(40));
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(sectionOffset + 2 * 64 + 56), 1);
        Assert.ThrowsExactly<InvalidDataException>(() => ElfInspector.Inspect(bytes));
    }

    [TestMethod]
    public void Elf_HeaderRangeLoadRangeAndStringTerminationAreValidated()
    {
        var badHeader = Elf();
        BinaryPrimitives.WriteUInt64LittleEndian(badHeader.AsSpan(32), ulong.MaxValue);
        Assert.ThrowsExactly<InvalidDataException>(() => ElfInspector.Inspect(badHeader));
        var badLoad = Elf(sections: false);
        BinaryPrimitives.WriteUInt64LittleEndian(badLoad.AsSpan(64 + 16), ulong.MaxValue);
        Assert.ThrowsExactly<InvalidDataException>(() => ElfInspector.Inspect(badLoad));
        var strings = Elf(needed: ["library"], sections: false);
        var dynamicOffset = (int)BinaryPrimitives.ReadUInt64LittleEndian(strings.AsSpan(128));
        var strOffset = (int)BinaryPrimitives.ReadUInt64LittleEndian(strings.AsSpan(dynamicOffset + 8));
        var strSize = (int)BinaryPrimitives.ReadUInt64LittleEndian(strings.AsSpan(dynamicOffset + 24));
        strings[strOffset + strSize - 1] = (byte)'x';
        Assert.ThrowsExactly<InvalidDataException>(() => ElfInspector.Inspect(strings));
    }

    [TestMethod]
    public void Elf_RunpathReplacesRpathAndOriginParentPathsResolve()
    {
        byte[] App(string? runpath) => ElfInspectorTests.BuildMinimalElf64(
            ElfType.SharedObject, ElfMachine.X86_64, null, null, ["libneeded.so"], [],
            true, false, true, "$ORIGIN/../lib", runpath);
        var fs = new UnixInMemoryFileSystem();
        fs.CreateFile("/opt/bin/app", new UnixFileContent(App(null)), true);
        fs.CreateFile("/opt/lib/libneeded.so", new UnixFileContent(Elf()), true);
        Assert.IsTrue(ElfInspector.AuditNativeClosure(fs).IsValid);
        fs.GetEntry("/opt/bin/app").Delete();
        fs.CreateFile("/opt/bin/app", new UnixFileContent(App("${ORIGIN}/../missing")), true);
        Assert.IsFalse(ElfInspector.AuditNativeClosure(fs).IsValid);
        fs.GetEntry("/opt/bin/app").Delete();
        fs.CreateFile("/opt/bin/app", new UnixFileContent(App("$ORIGIN_SUFFIX/../lib")), true);
        Assert.IsFalse(ElfInspector.AuditNativeClosure(fs).IsValid);
    }

    [TestMethod]
    public void Elf_StrippedShimCannotClaimThatUndefinedSymbolsWereAudited()
        => Assert.IsFalse(ElfInspector.AuditFreestandingShim(ElfInspector.Inspect(Elf(sections: false))).IsValid);

    [TestMethod]
    public void Elf_ClosureRejectsDanglingLinksDirectoriesAndUnreachableSonames()
    {
        var fs = new UnixInMemoryFileSystem();
        fs.CreateFile("/init", new UnixFileContent(Elf(needed: ["libneeded.so"])), true);
        fs.CreateSymbolicLink("/lib/libneeded.so", "missing", true);
        fs.CreateFile("/unsearched/other.so", new UnixFileContent(Elf(soname: "libneeded.so")), true);
        Assert.IsFalse(ElfInspector.AuditNativeClosure(fs).IsValid);
        fs.GetEntry("/lib/libneeded.so").Delete();
        fs.CreateDirectory("/lib/libneeded.so", true);
        Assert.IsFalse(ElfInspector.AuditNativeClosure(fs).IsValid);
    }

    [TestMethod]
    public void Elf_ClosureResolvesRelativeAbsoluteAndDirectorySymlinks()
    {
        var fs = new UnixInMemoryFileSystem();
        fs.CreateFile("/init", new UnixFileContent(Elf(needed: ["libneeded.so"])), true);
        fs.CreateFile("/usr/lib/real.so", new UnixFileContent(Elf()), true);
        fs.CreateSymbolicLink("/lib", "/usr/lib", true);
        fs.CreateSymbolicLink("/usr/lib/libneeded.so", "./real.so", true);
        Assert.IsTrue(ElfInspector.AuditNativeClosure(fs).IsValid);
    }

    [TestMethod]
    public void Elf_AbsentGnuStackIsNotAcceptedByShimAudit()
    {
        var elf = ElfInspector.Inspect(ElfInspectorTests.BuildMinimalElf64(
            ElfType.SharedObject, ElfMachine.X86_64, null, null, [], [], false, false, true));
        Assert.IsFalse(elf.HasGnuStackHeader);
        Assert.IsFalse(ElfInspector.AuditFreestandingShim(elf).IsValid);
    }

    [TestMethod]
    public void Modules_RejectTraversalAbsolutePathsDuplicatesAndDanglingContinuation()
    {
        foreach (var content in new[] { "../bad.ko:\n", "/bad.ko:\n", "a.ko: ../b.ko\n", "a.ko:\na.ko:\n", "a.ko: \\" })
        {
            Assert.ThrowsExactly<InvalidDataException>(() => KernelModulePlanner.Parse(content), content);
        }
    }

    [TestMethod]
    public void Modules_DoNotReadThroughHostSymlinks()
    {
        WithDirectory(root =>
        {
            File.WriteAllBytes(Path.Combine(root, "regular.ko"), Elf());
            File.CreateSymbolicLink(Path.Combine(root, "linked.ko"), "regular.ko");
            var planner = KernelModulePlanner.Parse("linked.ko:");
            Assert.ThrowsExactly<InvalidDataException>(() => planner.PrepareModulesFromDirectory(root, ["linked"]));
        });
    }

    [TestMethod]
    public void Cache_RejectsMalformedDigestBeforePathConstruction()
    {
        var cache = new ArtifactCache(Path.GetTempPath(), offline: true);
        Assert.ThrowsExactly<ArgumentException>(() => cache.GetCachePath("https://example.invalid/a", "../bad"));
        Assert.ThrowsExactly<ArgumentException>(() => cache.GetCachePath("https://example.invalid/a", new string('z', 64)));
    }

    [TestMethod]
    public void Packer_RejectsNestedOutputBeforeCreatingIt()
    {
        WithDirectory(root =>
        {
            var output = Path.Combine(root, "out");
            Assert.ThrowsExactly<ArgumentException>(() => GuestSourcePacker.Pack(new GuestSourcePackOptions
            {
                SourceRootDirectory = root,
                OutputMelodyDirectory = output,
            }));
            Assert.IsFalse(Directory.Exists(output));
        });
    }

    internal static byte[] Elf(string[]? needed = null, bool sections = true, string? soname = null)
        => ElfInspectorTests.BuildMinimalElf64(ElfType.SharedObject, ElfMachine.X86_64,
            null, soname, needed ?? [], [], true, false, sections);

    internal static MemoryStream Archive(params TarEntry[] entries)
    {
        var result = new MemoryStream();
        using (var gzip = new GZipStream(result, CompressionLevel.Fastest, leaveOpen: true))
        using (var tar = new TarWriter(gzip, leaveOpen: true))
        {
            foreach (var entry in entries) tar.WriteEntry(entry);
        }
        result.Position = 0;
        return result;
    }

    internal static void WithDirectory(Action<string> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "melody-audit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try { action(root); }
        finally { Directory.Delete(root, true); }
    }
}
