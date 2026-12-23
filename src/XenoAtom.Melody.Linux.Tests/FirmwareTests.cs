// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Linux.Firmware;

namespace XenoAtom.Melody.Linux.Tests;

/// <summary>
/// The variables of the firmware, on a machine with UEFI. The boot tests start such a machine with the kernel of Melody.
/// </summary>
[TestClass]
public sealed class FirmwareTests
{
    private static readonly Guid Vendor = new("6d656c6f-6479-4f53-9b1e-000000000001");

    [TestMethod]
    public void A_variable_is_written_replaced_and_deleted()
    {
        if (!OperatingSystem.IsLinux() || !Environment.IsPrivilegedProcess || !Directory.Exists(EfiVariables.MountPoint)) Assert.Inconclusive("Requires root and a machine with UEFI.");
        const string name = "MelodyTest";
        _ = EfiVariables.Delete(name, Vendor);
        Assert.AreEqual(LinuxError.NoSuchFileOrDirectory, EfiVariables.Read(name, Vendor).Error);
        Assert.AreEqual(LinuxError.NoSuchFileOrDirectory, EfiVariables.Delete(name, Vendor).Error);

        EfiVariables.Write(name, Vendor, "B, the first value"u8).ThrowIfError();
        CollectionAssert.AreEqual("B, the first value"u8.ToArray(), EfiVariables.Read(name, Vendor).ThrowIfError());

        // The kernel protects a variable that it does not know, also from who has written it.
        string path = $"{EfiVariables.MountPoint}/{name}-{Vendor}";
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => File.Delete(path));
        CollectionAssert.AreEqual(new byte[] { 7, 0, 0, 0 }, File.ReadAllBytes(path)[..4]);

        EfiVariables.Write(name, Vendor, "A"u8).ThrowIfError();
        CollectionAssert.AreEqual("A"u8.ToArray(), EfiVariables.Read(name, Vendor).ThrowIfError());

        EfiVariables.Delete(name, Vendor).ThrowIfError();
        Assert.IsFalse(File.Exists(path));
    }

    [TestMethod]
    public void A_variable_needs_a_plain_name_and_a_value()
    {
        Assert.ThrowsExactly<ArgumentException>(() => EfiVariables.Read("../name", Vendor));
        Assert.ThrowsExactly<ArgumentException>(() => EfiVariables.Delete("name with spaces", Vendor));
        Assert.AreEqual(LinuxError.InvalidArgument, EfiVariables.Write("Name", Vendor, []).Error);
        Assert.AreEqual(LinuxError.InvalidArgument, EfiVariables.Write("Name", Vendor, new byte[EfiVariables.MaxValueLength + 1]).Error);
    }
}
