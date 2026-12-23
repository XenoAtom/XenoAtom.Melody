// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Tests;

[TestClass]
public sealed class SystemImageInfoTests
{
    private const string Json = """
        { "format": 1, "version": "0.1.0-g1a2b3c4d", "generation": "dev-68a00699", "architecture": "x64",
          "os": { "length": 3, "sha256": "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad" },
          "kernel": { "length": 3, "sha256": "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad" },
          "initramfs": { "length": 3, "sha256": "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad" } }
        """;

    [TestMethod]
    public void TheDescriptionIsReadBackAsWritten()
    {
        var info = SystemImageInfo.Parse(Encoding.UTF8.GetBytes(Json));
        Assert.AreEqual("dev-68a00699", info.Generation);
        Assert.AreEqual(SystemImageFile.FromBytes("abc"u8), info.Os);
        Assert.AreEqual(SystemImageFile.FromStream(new MemoryStream("abc"u8.ToArray())), info.Kernel);
        Assert.AreEqual(info, SystemImageInfo.Parse(info.ToJson()));
    }

    [TestMethod]
    [DataRow("", "")]
    [DataRow("{", "")]
    [DataRow("\"format\": 1", "\"format\": 2")]
    [DataRow("dev-68a00699", "../other")]
    [DataRow("x64", "x86")]
    [DataRow("\"length\": 3", "\"length\": 0")]
    [DataRow("ba7816bf", "BA7816BF")]
    [DataRow("0015ad", "0015")]
    [DataRow("\"kernel\"", "\"other\"")]
    [DataRow("0.1.0-g1a2b3c4d", "")]
    public void ADamagedDescriptionIsRefused(string part, string replacement)
    {
        var json = part.Length == 0 ? "" : Json.Replace(part, replacement, StringComparison.Ordinal);
        Assert.ThrowsExactly<InvalidDataException>(() => SystemImageInfo.Parse(Encoding.UTF8.GetBytes(json)));
    }

    [TestMethod]
    public void TheNamesOfTheTwoCopiesAreFixed()
    {
        Assert.AreEqual('B', SystemDiskLayout.GetOtherCopy('A'));
        Assert.AreEqual('A', SystemDiskLayout.GetOtherCopy('B'));
        Assert.AreEqual("MelodyOS-B", SystemDiskLayout.GetOsPartitionName('B'));
        Assert.AreEqual("kernel=/melody/b/vmlinuz\ninitrd=/melody/b/initramfs.cpio.zst\ncmdline=quiet\n", Encoding.ASCII.GetString(SystemDiskLayout.CreateBootConfig('B', "quiet")));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SystemDiskLayout.GetOsPartitionName('a'));
        foreach (var line in new[] { " ", "two\nlines", "é", "a=\"b c", new string('x', SystemDiskLayout.MaxCommandLineLength + 1) })
            Assert.ThrowsExactly<ArgumentException>(() => SystemDiskLayout.CreateBootConfig('A', line));

        // test_boot.c has the same number.
        Assert.AreEqual(1976, SystemDiskLayout.MaxCommandLineLength);
        _ = SystemDiskLayout.CreateBootConfig('A', $"a=\"b c\" {new string('x', 1968)}");
    }
}
