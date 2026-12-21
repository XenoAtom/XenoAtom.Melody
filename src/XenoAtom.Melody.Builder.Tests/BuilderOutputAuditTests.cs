// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using DiscUtils.Fat;
using DiscUtils.Partitions;
using DiscUtils.Streams;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Initramfs;
using XenoAtom.Melody.Builder.Kernel;
using XenoAtom.Melody.Builder.Qemu;

namespace XenoAtom.Melody.Builder.Tests;

[TestClass]
public sealed class BuilderOutputAuditTests
{
    [TestMethod]
    public void Initramfs_IsIndependentOfInsertionOrderAndInodeAllocation()
    {
        byte[] Build(bool reverse)
        {
            var builder = new InitramfsBuilder();
            foreach (var name in reverse ? new[] { "z", "a" } : new[] { "a", "z" })
                builder.AddOrReplaceFile("/" + name, [42], (UnixFileMode)0x1A4);
            using var stream = new MemoryStream();
            builder.WriteTo(stream);
            return stream.ToArray();
        }
        CollectionAssert.AreEqual(Build(false), Build(true));
    }

    [TestMethod]
    public void Initramfs_RejectsUnrepresentableTimestampAndModulePaths()
    {
        var builder = new InitramfsBuilder();
        using var stream = new MemoryStream();
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => builder.WriteTo(stream,
            new InitramfsBuildOptions { NormalizedTimestamp = DateTimeOffset.UnixEpoch.AddSeconds(-1) }));
        Assert.ThrowsExactly<ArgumentException>(() => builder.AddBootModules("../bad", []));
        Assert.ThrowsExactly<ArgumentException>(() => builder.SetNativeShim([1], "../init"));
    }

    [TestMethod]
    public void Initramfs_NewcPreservesSpecialPermissionBits()
    {
        var builder = new InitramfsBuilder(new XenoAtom.UnixTools.UnixInMemoryFileSystem(), false);
        builder.AddOrReplaceFile("/secret", [42], (UnixFileMode)0x9ED); // 04755
        using var output = new MemoryStream();
        builder.WriteTo(output);
        // Root header + "." + NUL is 112 bytes; the following entry is secret.
        Assert.AreEqual(0x89ED, Convert.ToInt32(Encoding.ASCII.GetString(output.ToArray(), 112 + 14, 8), 16));
    }

    [TestMethod]
    public void Initramfs_RejectsInvalidExistingDeviceNodes()
    {
        var fs = new XenoAtom.UnixTools.UnixInMemoryFileSystem();
        fs.CreateFile("/dev/console", new XenoAtom.UnixTools.UnixFileContent([42]), true);
        Assert.ThrowsExactly<InvalidDataException>(() => new InitramfsBuilder(fs));
    }

    [TestMethod]
    public void Modules_BothCompressionFormatsEnforceOutputLimit()
    {
        foreach (var zstd in new[] { false, true })
        {
            using var buffer = new MemoryStream();
            using (Stream compressor = zstd ? new ZstandardStream(buffer, CompressionLevel.Fastest, leaveOpen: true) :
                       new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true))
                compressor.Write(new byte[4096]);
            Assert.ThrowsExactly<InvalidDataException>(() => KernelModulePlanner.DecompressModule(
                zstd ? "a.ko.zst" : "a.ko.gz", buffer.ToArray(), false, 1024));
        }
    }

    [TestMethod]
    public void Disk_BpbFsInfoFatMirrorsLabelAndDataPaddingAreConsistent()
    {
        using var disk = new MemoryStream();
        disk.Write(Enumerable.Repeat((byte)0xA5, 40 * 1024 * 1024).ToArray());
        using var data = new MemoryStream([1, 2, 3]);
        var result = DiskImageBuilder.BuildToStream(disk, new DiskImageBuildOptions
        {
            EfiLoaderBytes = [1, 2, 3], EspSizeBytes = DiskImageBuildOptions.MinimumEspSizeBytes,
            DataPartitionImageStream = data,
        });
        var bytes = disk.GetBuffer();
        var offset = checked((int)(result.EspFirstSector * 512));
        var boot = bytes.AsSpan(offset, 512);
        Assert.AreEqual(512, BinaryPrimitives.ReadUInt16LittleEndian(boot[11..]));
        Assert.AreEqual(0, BinaryPrimitives.ReadUInt16LittleEndian(boot[17..])); // FAT32 root entries
        Assert.AreEqual(0, BinaryPrimitives.ReadUInt16LittleEndian(boot[19..])); // TotSec16
        Assert.AreEqual(0, BinaryPrimitives.ReadUInt16LittleEndian(boot[22..])); // FATSz16
        Assert.AreEqual(2u, BinaryPrimitives.ReadUInt32LittleEndian(boot[44..]));
        Assert.AreEqual(1, BinaryPrimitives.ReadUInt16LittleEndian(boot[48..]));
        Assert.AreEqual(6, BinaryPrimitives.ReadUInt16LittleEndian(boot[50..]));
        Assert.AreEqual("MELODYEFI  ", Encoding.ASCII.GetString(boot.Slice(71, 11)));
        Assert.AreEqual("FAT32   ", Encoding.ASCII.GetString(boot.Slice(82, 8)));
        Assert.AreEqual(0xAA55, BinaryPrimitives.ReadUInt16LittleEndian(boot[510..]));
        CollectionAssert.AreEqual(boot.ToArray(), bytes.AsSpan(offset + 6 * 512, 512).ToArray());
        var info = bytes.AsSpan(offset + 512, 512);
        Assert.AreEqual(0x41615252u, BinaryPrimitives.ReadUInt32LittleEndian(info));
        Assert.AreEqual(0x61417272u, BinaryPrimitives.ReadUInt32LittleEndian(info[484..]));
        Assert.AreEqual(uint.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(info[488..]));
        Assert.AreEqual(uint.MaxValue, BinaryPrimitives.ReadUInt32LittleEndian(info[492..]));
        Assert.AreEqual(0xAA550000u, BinaryPrimitives.ReadUInt32LittleEndian(info[508..]));
        CollectionAssert.AreEqual(info.ToArray(), bytes.AsSpan(offset + 7 * 512, 512).ToArray());
        var reserved = BinaryPrimitives.ReadUInt16LittleEndian(boot[14..]);
        var fatSectors = (int)BinaryPrimitives.ReadUInt32LittleEndian(boot[36..]);
        var sectors = BinaryPrimitives.ReadUInt32LittleEndian(boot[32..]);
        var clusters = (sectors - reserved - 2 * fatSectors) / boot[13];
        Assert.IsTrue(clusters >= 65525);
        Assert.IsTrue((long)fatSectors * 512 / 4 >= clusters + 2);
        var fatOffset = offset + reserved * 512;
        CollectionAssert.AreEqual(bytes.AsSpan(fatOffset, fatSectors * 512).ToArray(),
            bytes.AsSpan(fatOffset + fatSectors * 512, fatSectors * 512).ToArray());
        Assert.AreEqual(0x0FFFFFF8u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(fatOffset)));
        var rootOffset = fatOffset + 2 * fatSectors * 512;
        Assert.AreEqual("MELODYEFI  ", Encoding.ASCII.GetString(bytes, rootOffset, 11));
        Assert.AreEqual(0x08, bytes[rootOffset + 11]); // Volume label directory entry
        Assert.AreEqual(0L, result.DataPartitionFirstSector!.Value % 2048);
        var dataOffset = (int)(result.DataPartitionFirstSector.Value * 512);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 0, 0, 0 }, bytes.AsSpan(dataOffset, 6).ToArray());
        using var raw = new DiscUtils.Raw.Disk(disk, Ownership.None);
        using var partition = new GuidPartitionTable(raw).Partitions[0].Open();
        using var fat = new FatFileSystem(partition, Ownership.None);
        // DiscUtils 1.0.47 formats root volume labels as an 8.3 filename. The
        // on-disk label above is the authoritative eleven-byte FAT label.
        Assert.AreEqual("MELODYEFI", fat.VolumeLabel.Replace(".", "", StringComparison.Ordinal).Trim());
    }

    [TestMethod]
    public void Disk_RejectsOverflowAndUnsafeEspPathsBeforeWriting()
    {
        using var output = new MemoryStream();
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => DiskImageBuilder.BuildToStream(output,
            new DiskImageBuildOptions { EfiLoaderBytes = [1], EspSizeBytes = long.MaxValue }));
        var options = new DiskImageBuildOptions { EfiLoaderBytes = [1] };
        options.ExtraEspFiles["/../bad"] = [2];
        Assert.ThrowsExactly<ArgumentException>(() => DiskImageBuilder.BuildToStream(output, options));
        Assert.AreEqual(0L, output.Length);
    }

    [TestMethod]
    public void Disk_DoesNotCopyPastTheDeclaredDataImageLength()
    {
        using var output = new MemoryStream();
        using var data = new MisreportedLengthStream();
        Assert.ThrowsExactly<InvalidDataException>(() => DiskImageBuilder.BuildToStream(output,
            new DiskImageBuildOptions { EfiLoaderBytes = [1], EspSizeBytes = DiskImageBuildOptions.MinimumEspSizeBytes, DataPartitionImageStream = data }));
    }

    [TestMethod]
    public void Qemu_ValidatesPortsAndEscapesCommasAndUsesPortableRng()
    {
        var options = new QemuProfileOptions
        {
            VmStateDirectory = Path.Combine(Path.GetTempPath(), "melody,vm"),
            DiskImagePath = Path.Combine(Path.GetTempPath(), "disk,one.img"),
            HostPlatform = HostPlatform.Windows, HostArchitecture = Architecture.X64,
        };
        var plan = QemuProfileBuilder.Build(options);
        Assert.IsTrue(plan.Arguments.Contains("rng-builtin,id=rng0"));
        Assert.IsTrue(plan.Arguments.Any(a => a.Contains("disk,,one.img", StringComparison.Ordinal)));
        Assert.IsTrue(plan.Arguments.Any(a => a.Contains("melody,,vm", StringComparison.Ordinal)));
        options.SerialPort = options.QmpPort;
        Assert.ThrowsExactly<ArgumentException>(() => QemuProfileBuilder.Build(options));
        options.SerialPort = 70000;
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => QemuProfileBuilder.Build(options));
    }

    [TestMethod]
    public void Qemu_DoesNotSelectWhpxForWindowsArm64AndRejectsCrossArchitectureAcceleration()
    {
        var options = new QemuProfileOptions
        {
            VmStateDirectory = Path.GetTempPath(), HostPlatform = HostPlatform.Windows,
            HostArchitecture = Architecture.Arm64, TargetArchitecture = TargetArchitecture.Arm64,
        };
        Assert.AreEqual("tcg", QemuProfileBuilder.Build(options).ResolvedAccelerator);
        options.Accelerator = QemuAccelerator.Whpx;
        Assert.ThrowsExactly<ArgumentException>(() => QemuProfileBuilder.Build(options));
        options.TargetArchitecture = TargetArchitecture.X64;
        Assert.ThrowsExactly<ArgumentException>(() => QemuProfileBuilder.Build(options));
    }

    private sealed class MisreportedLengthStream() : MemoryStream([1, 2, 3, 4])
    {
        public override long Length => 3;
    }
}
