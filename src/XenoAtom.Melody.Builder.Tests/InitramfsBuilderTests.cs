// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using XenoAtom.Melody.Builder.Initramfs;
using XenoAtom.Melody.Builder.Kernel;
using XenoAtom.UnixTools;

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
        builder.SetNativeShim(shimBytes, "libxenoatom_linux.so.1");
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

        // Verify /lib/libxenoatom_linux.so and SONAME symlink
        Assert.IsTrue(entries.TryGetValue("lib/libxenoatom_linux.so", out var shim));
        CollectionAssert.AreEqual(shimBytes, shim.Data);

        Assert.IsTrue(entries.TryGetValue("lib/libxenoatom_linux.so.1", out var shimLink));
        Assert.AreEqual(CpioFileType.SymbolicLink, shimLink.Entry.FileType);
        Assert.AreEqual("libxenoatom_linux.so", shimLink.Entry.LinkName);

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
