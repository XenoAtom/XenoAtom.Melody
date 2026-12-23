// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Bootstrap.Tests;

[TestClass]
public sealed class KernelPanicsTests
{
    private readonly string _root = Directory.CreateTempSubdirectory("melody-pstore-").FullName;

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    [DataRow("dmesg-efi_pstore-1", "Panic#1 Part1\n<0>[    1.0] The test\n", 1)]
    [DataRow("dmesg-efi_pstore-1", "Panic#12 Part1\n", 1)]
    [DataRow("dmesg-efi_pstore-1", "Panic#1 Part2\n<6>[    0.5] the lines before\n", 0)] // The same panic.
    [DataRow("dmesg-efi_pstore-1", "Panic#1 Part10\n", 0)]
    [DataRow("dmesg-efi_pstore-1", "Oops#1 Part1\n", 0)] // The boot can go on.
    [DataRow("dmesg-efi_pstore-1.enc.z", "\x01\x02", 0)]
    [DataRow("dmesg-efi_pstore-1", "Panic#", 0)]
    [DataRow("dmesg-efi_pstore-1", "Panic#x Part1\n", 0)]
    [DataRow("dmesg-efi_pstore-1", "", 0)]
    [DataRow("console-ramoops-0", "Panic#1 Part1\n", 0)]
    public void Record_IsAPanic(string name, string text, int count)
    {
        File.WriteAllText(Path.Combine(_root, name), text);
        Assert.AreEqual(count, KernelPanics.Count(_root));
    }

    [TestMethod]
    public void EachPanic_CountsOnce()
    {
        Assert.AreEqual(0, KernelPanics.Count(Path.Combine(_root, "none")));
        for (int panic = 1; panic <= 3; panic++)
        {
            for (int part = 1; part <= 4; part++) File.WriteAllText(Path.Combine(_root, $"dmesg-efi_pstore-{panic}{part}"), $"Panic#1 Part{part}\nText\n");
        }

        using FileStream unreadable = OperatingSystem.IsWindows() ? new(Path.Combine(_root, "dmesg-efi_pstore-11"), FileMode.Open, FileAccess.Read, FileShare.None) : null!;
        Assert.AreEqual(OperatingSystem.IsWindows() ? 2 : 3, KernelPanics.Count(_root));
    }
}
