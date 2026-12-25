// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using XenoAtom.Melody.Builder.Alpine;

namespace XenoAtom.Melody.Builder.Tests;

[TestClass]
public sealed class ApkIndexTests
{
    private const string SampleApkIndex = """
        C:Q1muslhash==
        P:musl
        V:1.2.5-r9
        A:x86_64
        S:400000
        I:650000
        T:the musl c library (libc) implementation
        U:https://musl.libc.org/
        L:MIT
        o:musl
        p:so:libc.musl-x86_64.so.1=1

        C:Q1zlibhash==
        P:zlib
        V:1.3.1-r2
        A:x86_64
        S:55000
        I:110000
        T:A compression/decompression Library
        U:https://zlib.net/
        L:Zlib
        o:zlib
        D:so:libc.musl-x86_64.so.1
        p:so:libz.so.1=1.3.1

        C:Q1drmhash==
        P:libdrm
        V:2.4.123-r0
        A:x86_64
        S:120000
        I:340000
        T:Userspace interface to kernel DRM services
        L:MIT
        o:libdrm
        D:so:libc.musl-x86_64.so.1
        p:so:libdrm.so.2=2.123.0

        C:Q1mesahash==
        P:mesa-vulkan-swrast
        V:24.2.8-r0
        A:x86_64
        S:8000000
        I:30000000
        T:Mesa Lavapipe software Vulkan driver
        L:MIT
        o:mesa
        D:so:libc.musl-x86_64.so.1 so:libdrm.so.2>=2.4 so:libz.so.1
        p:vulkan-icd=1

        C:Q1conflicthash==
        P:musl-alt
        V:1.0.0-r0
        A:x86_64
        S:1000
        I:2000
        L:MIT
        D:!musl

        """;

    [TestMethod]
    public void ParseText_ParsesAllStandardFields()
    {
        var entries = ApkIndexParser.Parse(SampleApkIndex);
        Assert.AreEqual(5, entries.Count);

        var musl = entries[0];
        Assert.AreEqual("musl", musl.Name);
        Assert.AreEqual("1.2.5-r9", musl.Version);
        Assert.AreEqual("x86_64", musl.Architecture);
        Assert.AreEqual(400000, musl.PackageSize);
        Assert.AreEqual(650000, musl.InstalledSize);
        Assert.AreEqual("MIT", musl.License);
        Assert.AreEqual("musl", musl.Origin);
        Assert.AreEqual("Q1muslhash==", musl.Checksum);
        Assert.AreEqual("musl-1.2.5-r9.apk", musl.FileName);
        CollectionAssert.AreEqual(new[] { "so:libc.musl-x86_64.so.1=1" }, musl.Provides.ToArray());

        var mesa = entries[3];
        Assert.AreEqual("mesa", mesa.Origin);
        Assert.AreEqual(3, mesa.Dependencies.Count);
    }

    [TestMethod]
    public void ParseIndexArchive_HandlesConcatenatedSignedGzipIndex()
    {
        using var archive = new MemoryStream();

        // Stream 1: signature tar.gz
        WriteSingleFileTarGz(archive, ".SIGN.RSA.alpine-devel@lists.alpinelinux.org-6165ee59.rsa.pub", "SIGNATURE"u8.ToArray());
        // Stream 2: APKINDEX tar.gz
        WriteSingleFileTarGz(archive, "APKINDEX", Encoding.UTF8.GetBytes(SampleApkIndex));

        archive.Position = 0;
        var entries = ApkIndexParser.ParseIndexArchive(archive);
        Assert.AreEqual(5, entries.Count);
        Assert.AreEqual("mesa-vulkan-swrast", entries[3].Name);
    }

    [TestMethod]
    public void ResolveClosure_ResolvesTransitiveDependenciesInOrder()
    {
        var entries = ApkIndexParser.Parse(SampleApkIndex);
        var feed = new AlpinePackageFeed(entries);

        var closure = feed.ResolveClosure(["mesa-vulkan-swrast"]);
        var names = closure.Select(static e => e.Name).ToList();

        Assert.AreEqual(4, names.Count);
        Assert.IsTrue(names.IndexOf("musl") < names.IndexOf("libdrm"));
        Assert.IsTrue(names.IndexOf("musl") < names.IndexOf("zlib"));
        Assert.IsTrue(names.IndexOf("libdrm") < names.IndexOf("mesa-vulkan-swrast"));
        Assert.IsTrue(names.IndexOf("zlib") < names.IndexOf("mesa-vulkan-swrast"));
        Assert.AreEqual("mesa-vulkan-swrast", names[^1]);
    }

    [TestMethod]
    public void ResolveClosure_DetectsPackageConflict()
    {
        var entries = ApkIndexParser.Parse(SampleApkIndex);
        var feed = new AlpinePackageFeed(entries);

        Assert.ThrowsExactly<InvalidDataException>(() => feed.ResolveClosure(["musl", "musl-alt"]));
    }

    [TestMethod]
    public void Parse_ListInSeveralLines_IsOneList()
    {
        ApkIndexEntry entry = ApkIndexParser.Parse("P:a\nV:1\nD:b c\nD:d\np:so:liba.so=1 cmd:a=1\np:so:libb.so=1\np:so:libc.so=1\n").Single();
        Assert.AreSequenceEqual(["b", "c", "d"], entry.Dependencies);
        Assert.AreSequenceEqual(["so:liba.so=1", "cmd:a=1", "so:libb.so=1", "so:libc.so=1"], entry.Provides);
        InvalidDataException exception = Assert.ThrowsExactly<InvalidDataException>(() => ApkIndexParser.Parse("P:a\nV:1\nV:2\n"));
        Assert.Contains("'V'", exception.Message);
    }

    [TestMethod]
    public void ResolveClosure_ThrowsOnMissingDependency()
    {
        var entries = ApkIndexParser.Parse("""
            P:broken
            V:1.0-r0
            D:so:libmissing.so.99
            """);
        var feed = new AlpinePackageFeed(entries);

        Assert.ThrowsExactly<InvalidDataException>(() => feed.ResolveClosure(["broken"]));
    }

    private static void WriteSingleFileTarGz(Stream output, string name, byte[] content)
    {
        using var gz = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true);
        using var tar = new TarWriter(gz, TarEntryFormat.Ustar, leaveOpen: true);
        var entry = new UstarTarEntry(TarEntryType.RegularFile, name)
        {
            DataStream = new MemoryStream(content),
        };
        tar.WriteEntry(entry);
    }
}
