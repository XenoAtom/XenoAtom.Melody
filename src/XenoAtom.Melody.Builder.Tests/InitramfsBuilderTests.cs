// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using XenoAtom.Melody.Builder.Initramfs;
using XenoAtom.Melody.Builder.Kernel;
using XenoAtom.UnixTools;
using XenoAtom.UnixTools.Cpio;

namespace XenoAtom.Melody.Builder.Tests;

[TestClass]
public sealed class InitramfsBuilderTests
{
    [TestMethod]
    public void WriteTo_ProducesValidNewcCpio_ReadableViaCpioReader_WithDevicesInitShimAndModules()
    {
        var initBytes = "FAKE_INIT_BINARY"u8.ToArray();
        var shimBytes = "FAKE_SHIM_SO"u8.ToArray();
        var modBytes = new byte[] { 0x7F, (byte)'E', (byte)'L', (byte)'F', 2, 1, 1, 0 };

        var builder = new InitramfsBuilder();
        builder.SetInitBinary(initBytes);
        builder.SetNativeShim(shimBytes, "libxenoatom_melody_linux.so.1");
        builder.AddBootModules("6.12.21-0-lts",
        [
            new PreparedKernelModule("virtio", "kernel/drivers/virtio/virtio.ko.gz", "kernel/drivers/virtio/virtio.ko", modBytes),
            new PreparedKernelModule("virtio_pci", "kernel/drivers/virtio/virtio_pci.ko.zst", "kernel/drivers/virtio/virtio_pci.ko", modBytes),
        ]);

        using var cpioStream = new MemoryStream();
        builder.WriteTo(cpioStream, new InitramfsBuildOptions { CompressGzip = false });
        cpioStream.Position = 0;

        var entries = new Dictionary<string, (CpioEntry Entry, byte[]? Data)>();
        using (var reader = new CpioReader(cpioStream, leaveOpen: true))
        {
            while (reader.TryGetNextEntry(out var entry))
            {
                byte[]? data = null;
                if (entry.DataStream is not null)
                {
                    using var ms = new MemoryStream();
                    entry.DataStream.CopyTo(ms);
                    data = ms.ToArray();
                }

                entries[entry.Name] = (entry, data);
            }
        }

        // Verify /dev/console (char 5:1, mode 0600)
        Assert.IsTrue(entries.TryGetValue("dev/console", out var console));
        Assert.AreEqual(CpioFileType.CharacterSpecialDevice, console.Entry.FileType);
        Assert.AreEqual(new DeviceId(5, 1), console.Entry.Device);
        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, console.Entry.Mode);

        // Verify /dev/kmsg (char 1:11, mode 0600), which PID 1 opens before it mounts anything
        Assert.IsTrue(entries.TryGetValue("dev/kmsg", out var kmsg));
        Assert.AreEqual(CpioFileType.CharacterSpecialDevice, kmsg.Entry.FileType);
        Assert.AreEqual(new DeviceId(1, 11), kmsg.Entry.Device);
        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, kmsg.Entry.Mode);

        // Verify /dev/null (char 1:3, mode 0666)
        Assert.IsTrue(entries.TryGetValue("dev/null", out var devNull));
        Assert.AreEqual(CpioFileType.CharacterSpecialDevice, devNull.Entry.FileType);
        Assert.AreEqual(new DeviceId(1, 3), devNull.Entry.Device);
        Assert.AreEqual(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite,
            devNull.Entry.Mode);

        // Verify /init (regular file, mode 0755)
        Assert.IsTrue(entries.TryGetValue("init", out var init));
        Assert.AreEqual(CpioFileType.RegularFile, init.Entry.FileType);
        Assert.AreEqual((UnixFileMode)0x1ED, init.Entry.Mode);
        CollectionAssert.AreEqual(initBytes, init.Data);

        // Verify /lib/libxenoatom_melody_linux.so and SONAME symlink
        Assert.IsTrue(entries.TryGetValue("lib/libxenoatom_melody_linux.so", out var shim));
        CollectionAssert.AreEqual(shimBytes, shim.Data);

        Assert.IsTrue(entries.TryGetValue("lib/libxenoatom_melody_linux.so.1", out var shimLink));
        Assert.AreEqual(CpioFileType.SymbolicLink, shimLink.Entry.FileType);
        Assert.AreEqual("libxenoatom_melody_linux.so", shimLink.Entry.LinkName);

        // Verify boot modules + load order list
        Assert.IsTrue(entries.TryGetValue("lib/modules/6.12.21-0-lts/kernel/drivers/virtio/virtio.ko", out var mod1));
        CollectionAssert.AreEqual(modBytes, mod1.Data);

        Assert.IsTrue(entries.TryGetValue("etc/melody/boot-modules.list", out var loadList));
        var loadListText = Encoding.UTF8.GetString(loadList.Data!);
        Assert.AreEqual(
            "/lib/modules/6.12.21-0-lts/kernel/drivers/virtio/virtio.ko\n/lib/modules/6.12.21-0-lts/kernel/drivers/virtio/virtio_pci.ko\n",
            loadListText);

        // Verify deterministic timestamp & root ownership normalization
        Assert.AreEqual(0u, init.Entry.Uid);
        Assert.AreEqual(0u, init.Entry.Gid);
        Assert.AreEqual(InitramfsBuildOptions.DefaultTimestamp, init.Entry.ModificationTime);

        // Verify baseline /dev pseudo-devices and /etc/passwd + /etc/group
        Assert.IsTrue(entries.TryGetValue("dev/urandom", out var urandom));
        Assert.AreEqual(new DeviceId(1, 9), urandom.Entry.Device);
        Assert.IsTrue(entries.TryGetValue("dev/tty", out var tty));
        Assert.AreEqual(new DeviceId(5, 0), tty.Entry.Device);
        Assert.IsTrue(entries.TryGetValue("dev/ptmx", out var ptmx));
        Assert.AreEqual(new DeviceId(5, 2), ptmx.Entry.Device);
        Assert.IsTrue(entries.TryGetValue("etc/group", out var etcGroup));
        var groupText = Encoding.UTF8.GetString(etcGroup.Data!);
        StringAssert.Contains(groupText, "video:x:27:");
        StringAssert.Contains(groupText, "input:x:97:");
        StringAssert.Contains(groupText, "render:x:98:");

        // Names: localhost always, and the others from the servers that the network service learns.
        Assert.AreEqual("127.0.0.1 localhost\n::1 localhost\n", Encoding.UTF8.GetString(entries["etc/hosts"].Data!));
        Assert.AreEqual(CpioFileType.SymbolicLink, entries["etc/resolv.conf"].Entry.FileType);
        Assert.AreEqual("/run/melody/network/resolv.conf", entries["etc/resolv.conf"].Entry.LinkName);
    }

    [TestMethod]
    [DataRow(InitramfsCompression.Gzip)]
    [DataRow(InitramfsCompression.Zstd)]
    public void WriteTo_PutsTheUpdatesForTheProcessorsBeforeTheCompressedPart(InitramfsCompression compression)
    {
        byte[] intel = CreateUpdate("kernel/x86/microcode/GenuineIntel.bin", "for Intel"u8, padding: 512);
        byte[] amd = CreateUpdate("kernel/x86/microcode/AuthenticAMD.bin", "for AMD"u8, padding: 1); // Its length is no multiple of 4.
        var builder = new InitramfsBuilder();
        builder.SetInitBinary("init"u8.ToArray());

        using var output = new MemoryStream();
        builder.WriteTo(output, new InitramfsBuildOptions { Compression = compression, ProcessorUpdates = [amd, intel] });
        byte[] bytes = output.ToArray();

        // The kernel finds both before it can decompress anything: it goes from header to header, and between two archives over zeros.
        Dictionary<string, string> early = ReadLikeTheKernel(bytes, out int compressedStart);
        Assert.AreEqual("for AMD", early["kernel/x86/microcode/AuthenticAMD.bin"]);
        Assert.AreEqual("for Intel", early["kernel/x86/microcode/GenuineIntel.bin"]);

        var rest = new MemoryStream(bytes, compressedStart, bytes.Length - compressedStart);
        using Stream decompressed = compression == InitramfsCompression.Gzip ? new GZipStream(rest, CompressionMode.Decompress) : new ZstandardStream(rest, CompressionMode.Decompress);
        using var reader = new CpioReader(decompressed);
        List<string> names = [];
        while (reader.TryGetNextEntry(out var entry))
        {
            names.Add(entry.Name);
            entry.DataStream?.CopyTo(Stream.Null);
        }
        CollectionAssert.Contains(names, "init");
        Assert.IsFalse(names.Exists(static name => name.StartsWith("kernel", StringComparison.Ordinal)));
    }

    [TestMethod]
    public void WriteTo_RefusesAnUpdateForTheProcessorsThatIsCompressed()
    {
        // The kernel would not find it, and would say nothing.
        var options = new InitramfsBuildOptions { ProcessorUpdates = [[0x1F, 0x8B, 8, 0]] };
        Assert.ThrowsExactly<ArgumentException>(() => new InitramfsBuilder().WriteTo(new MemoryStream(), options));
    }

    private static byte[] CreateUpdate(string name, ReadOnlySpan<byte> content, int padding)
    {
        var files = new UnixInMemoryFileSystem();
        files.CreateFile("/" + name, new UnixFileContent(content.ToArray()), createIntermediateDirectories: true);
        using var stream = new MemoryStream();
        using (var writer = new CpioWriter(stream, leaveOpen: true)) files.WriteTo(writer, new CpioWriteOptions());
        stream.Write(new byte[(4 - (int)stream.Length % 4) % 4 + padding]);
        return stream.ToArray();
    }

    /// <summary>Reads the archives that are not compressed as <c>find_cpio_data</c> in <c>lib/earlycpio.c</c> of the kernel does.</summary>
    private static Dictionary<string, string> ReadLikeTheKernel(ReadOnlySpan<byte> bytes, out int end)
    {
        const int HeaderLength = 110;
        Dictionary<string, string> files = [];
        end = 0;
        while (bytes.Length - end > HeaderLength)
        {
            if (bytes[end] == 0)
            {
                end += 4;
                continue;
            }
            if (!bytes[end..].StartsWith("070701"u8)) break;
            int size = ReadNumber(bytes, end, 6), nameSize = ReadNumber(bytes, end, 11);
            int data = Align(end + HeaderLength + nameSize);
            string name = Encoding.ASCII.GetString(bytes.Slice(end + HeaderLength, nameSize - 1));
            if (size > 0) files[name] = Encoding.ASCII.GetString(bytes.Slice(data, size));
            end = Align(data + size);
        }
        return files;

        static int ReadNumber(ReadOnlySpan<byte> bytes, int header, int field) => int.Parse(Encoding.ASCII.GetString(bytes.Slice(header + 6 + field * 8, 8)), System.Globalization.NumberStyles.HexNumber, null);
        static int Align(int value) => (value + 3) & ~3;
    }

    [TestMethod]
    public void AddKernelModulePackage_PacksCompressedModulesAndMetadataFiles()
    {
        byte[] gzData = [0x1F, 0x8B, 0x08, 0x00, 0xAA, 0xBB];
        var builder = new InitramfsBuilder();
        builder.AddKernelModulePackage(new KernelModulePackageSet
        {
            KernelRelease = "6.12.120-0-lts",
            Modules = [new PackagedKernelModule("virtio_pci", "kernel/drivers/virtio/virtio_pci.ko.gz", gzData)],
            ModulesDepContent = "kernel/drivers/virtio/virtio_pci.ko.gz:\n",
            ModulesAliasContent = "alias pci:v00001AF4d* virtio_pci\n",
            ModulesSoftDepContent = string.Empty,
            ModulesBuiltinContent = string.Empty,
            ModulesOrderContent = "kernel/drivers/virtio/virtio_pci.ko\n",
        });

        Assert.IsTrue(builder.FileSystem.TryGetEntry("/lib/modules/6.12.120-0-lts/kernel/drivers/virtio/virtio_pci.ko.gz", out _));
        Assert.IsTrue(builder.FileSystem.TryGetEntry("/lib/modules/6.12.120-0-lts/modules.dep", out _));
        Assert.IsTrue(builder.FileSystem.TryGetEntry("/lib/modules/6.12.120-0-lts/modules.alias", out _));
        Assert.IsTrue(builder.FileSystem.TryGetEntry("/lib/modules/6.12.120-0-lts/modules.softdep", out _));
        Assert.IsTrue(builder.FileSystem.TryGetEntry("/lib/modules/6.12.120-0-lts/modules.builtin", out _));
        Assert.IsTrue(builder.FileSystem.TryGetEntry("/lib/modules/6.12.120-0-lts/modules.order", out _));
    }

    [TestMethod]
    public void WriteTo_IsDeterministicAcrossIndependentBuilds_AndSupportsGzip()
    {
        byte[] BuildOnce(bool gzip)
        {
            var b = new InitramfsBuilder();
            b.SetInitBinary("INIT_V1"u8.ToArray());
            b.SetNativeShim("SHIM_V1"u8.ToArray());
            using var ms = new MemoryStream();
            b.WriteTo(ms, new InitramfsBuildOptions { CompressGzip = gzip });
            return ms.ToArray();
        }

        var raw1 = BuildOnce(gzip: false);
        var raw2 = BuildOnce(gzip: false);
        CollectionAssert.AreEqual(raw1, raw2);

        var gz1 = BuildOnce(gzip: true);
        var gz2 = BuildOnce(gzip: true);
        CollectionAssert.AreEqual(gz1, gz2);

        // Verify gzip decompresses to exact raw CPIO bytes
        using var gzIn = new MemoryStream(gz1);
        using var decomp = new GZipStream(gzIn, CompressionMode.Decompress);
        using var outMs = new MemoryStream();
        decomp.CopyTo(outMs);
        CollectionAssert.AreEqual(raw1, outMs.ToArray());
    }
}
