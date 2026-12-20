// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Text;
using XenoAtom.Melody.Builder.Alpine;
using XenoAtom.UnixTools;

namespace XenoAtom.Melody.Builder.Tests;

[TestClass]
public sealed class ApkExtractorTests
{
    [TestMethod]
    public void ExtractToFileSystem_HandlesThreeConcatenatedGzipStreams_PreservesModesAndSymlinks_StripsDocsAndScripts()
    {
        using var apk = new MemoryStream();

        // Stream 1: Alpine signature stream
        WriteTarGzStream(apk, tar =>
        {
            AddRegularFile(tar, ".SIGN.RSA.alpine.rsa.pub", "SIGDATA"u8.ToArray(), UnixFileMode.UserRead);
        });

        // Stream 2: Alpine control metadata + install scripts (must be skipped, never extracted)
        WriteTarGzStream(apk, tar =>
        {
            AddRegularFile(tar, ".PKGINFO", Encoding.UTF8.GetBytes("pkgname = sample\npkgver = 1.0-r0\n"), UnixFileMode.UserRead);
            AddRegularFile(tar, ".pre-install", Encoding.UTF8.GetBytes("#!/bin/sh\nrm -rf /\n"), (UnixFileMode)0x1ED);
            AddRegularFile(tar, ".post-install", Encoding.UTF8.GetBytes("#!/bin/sh\necho pwn\n"), (UnixFileMode)0x1ED);
        });

        // Stream 3: Data payload stream
        WriteTarGzStream(apk, tar =>
        {
            AddDirectory(tar, "usr/lib", (UnixFileMode)0x1ED);
            AddRegularFile(tar, "usr/lib/libsample.so.1.0", "ELFDATA"u8.ToArray(), (UnixFileMode)0x1ED);
            AddSymlink(tar, "usr/lib/libsample.so.1", "libsample.so.1.0");
            AddSymlink(tar, "usr/bin/sample-link", "../lib/libsample.so.1.0");
            AddRegularFile(tar, "usr/include/sample.h", Encoding.UTF8.GetBytes("#pragma once\n"), (UnixFileMode)0x1A4);
            AddRegularFile(tar, "usr/share/doc/sample/README", Encoding.UTF8.GetBytes("docs"), (UnixFileMode)0x1A4);
            AddRegularFile(tar, "usr/share/man/man3/sample.3", Encoding.UTF8.GetBytes("man"), (UnixFileMode)0x1A4);
        });

        apk.Position = 0;
        var fs = new UnixInMemoryFileSystem();
        var report = ApkExtractor.ExtractToFileSystem(apk, fs, new ApkExtractionOptions
        {
            StripDocumentationAndHeaders = true,
            AllowAbsoluteSymlinks = false,
        });

        Assert.AreEqual(3, report.TarStreamCount);
        Assert.AreEqual(4, report.SkippedControlEntries.Count);
        Assert.AreEqual(3, report.StrippedPaths.Count);

        // Scripts and metadata must NOT exist in rootfs
        Assert.IsFalse(fs.TryGetEntry("/.PKGINFO", out _));
        Assert.IsFalse(fs.TryGetEntry("/.pre-install", out _));
        Assert.IsFalse(fs.TryGetEntry("/.post-install", out _));

        // Stripped docs/headers must NOT exist
        Assert.IsFalse(fs.TryGetEntry("/usr/include/sample.h", out _));
        Assert.IsFalse(fs.TryGetEntry("/usr/share/doc/sample/README", out _));
        Assert.IsFalse(fs.TryGetEntry("/usr/share/man/man3/sample.3", out _));

        // Payload file and relative symlinks MUST exist with preserved modes
        Assert.IsTrue(fs.TryGetEntry("/usr/lib/libsample.so.1.0", out var libEntry));
        Assert.IsInstanceOfType<UnixFile>(libEntry);
        Assert.AreEqual((UnixFileMode)0x1ED, libEntry.Mode);

        Assert.IsTrue(fs.TryGetEntry("/usr/lib/libsample.so.1", out var sym1));
        Assert.IsInstanceOfType<UnixSymbolicLink>(sym1);
        Assert.AreEqual("libsample.so.1.0", ((UnixSymbolicLink)sym1).Target);

        Assert.IsTrue(fs.TryGetEntry("/usr/bin/sample-link", out var sym2));
        Assert.IsInstanceOfType<UnixSymbolicLink>(sym2);
        Assert.AreEqual("../lib/libsample.so.1.0", ((UnixSymbolicLink)sym2).Target);
    }

    [TestMethod]
    public void ExtractToFileSystem_RejectsDotDotPathTraversal()
    {
        using var apk = new MemoryStream();
        WriteTarGzStream(apk, tar =>
        {
            AddRegularFile(tar, "usr/../../etc/evil", "pwn"u8.ToArray(), (UnixFileMode)0x1A4);
        });

        apk.Position = 0;
        var fs = new UnixInMemoryFileSystem();
        Assert.ThrowsExactly<InvalidDataException>(() => ApkExtractor.ExtractToFileSystem(apk, fs));
    }

    [TestMethod]
    public void ExtractToFileSystem_RejectsAbsoluteEntryPath()
    {
        using var apk = new MemoryStream();
        WriteTarGzStream(apk, tar =>
        {
            AddRegularFile(tar, "/etc/passwd", "root:x:0:0"u8.ToArray(), (UnixFileMode)0x1A4);
        });

        apk.Position = 0;
        var fs = new UnixInMemoryFileSystem();
        Assert.ThrowsExactly<InvalidDataException>(() => ApkExtractor.ExtractToFileSystem(apk, fs));
    }

    [TestMethod]
    public void ExtractToFileSystem_RejectsRelativeEscapingSymlink()
    {
        using var apk = new MemoryStream();
        WriteTarGzStream(apk, tar =>
        {
            AddSymlink(tar, "usr/bin/escape", "../../../../etc/shadow");
        });

        apk.Position = 0;
        var fs = new UnixInMemoryFileSystem();
        Assert.ThrowsExactly<InvalidDataException>(() => ApkExtractor.ExtractToFileSystem(apk, fs));
    }

    [TestMethod]
    public void ExtractToFileSystem_RejectsAbsoluteEscapingSymlinkByDefault()
    {
        using var apk = new MemoryStream();
        WriteTarGzStream(apk, tar =>
        {
            AddSymlink(tar, "usr/bin/abs", "/etc/shadow");
        });

        apk.Position = 0;
        var fs = new UnixInMemoryFileSystem();
        Assert.ThrowsExactly<InvalidDataException>(() => ApkExtractor.ExtractToFileSystem(apk, fs));
    }

    [TestMethod]
    public void ExtractToFileSystem_RejectsWritingThroughSymlinkAncestor()
    {
        using var apk = new MemoryStream();
        WriteTarGzStream(apk, tar =>
        {
            AddDirectory(tar, "usr/real", (UnixFileMode)0x1ED);
            AddSymlink(tar, "usr/linkdir", "real");
            AddRegularFile(tar, "usr/linkdir/injected.txt", "boom"u8.ToArray(), (UnixFileMode)0x1A4);
        });

        apk.Position = 0;
        var fs = new UnixInMemoryFileSystem();
        Assert.ThrowsExactly<InvalidDataException>(() => ApkExtractor.ExtractToFileSystem(apk, fs));
    }

    [TestMethod]
    public void ExtractToFileSystem_RejectsConflictingDuplicateEntries()
    {
        using var apk = new MemoryStream();
        WriteTarGzStream(apk, tar =>
        {
            AddRegularFile(tar, "usr/lib/dup.so", "v1"u8.ToArray(), (UnixFileMode)0x1A4);
            AddRegularFile(tar, "usr/lib/dup.so", "v2"u8.ToArray(), (UnixFileMode)0x1A4);
        });

        apk.Position = 0;
        var fs = new UnixInMemoryFileSystem();
        Assert.ThrowsExactly<InvalidDataException>(() => ApkExtractor.ExtractToFileSystem(apk, fs));
    }

    private static void WriteTarGzStream(Stream output, Action<TarWriter> writeEntries)
    {
        using var gz = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true);
        using var tar = new TarWriter(gz, TarEntryFormat.Pax, leaveOpen: true);
        writeEntries(tar);
    }

    private static void AddDirectory(TarWriter tar, string name, UnixFileMode mode)
    {
        var entry = new PaxTarEntry(TarEntryType.Directory, name) { Mode = mode };
        tar.WriteEntry(entry);
    }

    private static void AddRegularFile(TarWriter tar, string name, byte[] content, UnixFileMode mode)
    {
        var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
        {
            Mode = mode,
            DataStream = new MemoryStream(content),
        };
        tar.WriteEntry(entry);
    }

    private static void AddSymlink(TarWriter tar, string name, string target)
    {
        var entry = new PaxTarEntry(TarEntryType.SymbolicLink, name)
        {
            LinkName = target,
            Mode = (UnixFileMode)0x1FF,
        };
        tar.WriteEntry(entry);
    }
}
