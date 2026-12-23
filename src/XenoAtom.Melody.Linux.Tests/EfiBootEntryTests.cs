// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using XenoAtom.Melody.Linux.Firmware;

namespace XenoAtom.Melody.Linux.Tests;

/// <summary>
/// The entries in the boot menu of a UEFI firmware, with its variables in memory.
/// </summary>
[TestClass]
public sealed class EfiBootEntryTests
{
    // Written by hand from the UEFI specification 2.10, 3.1.3 (EFI_LOAD_OPTION), 10.3.5.1 (hard drive), 10.3.5.4 (file path) and 10.3.1 (end). It is what
    // "efibootmgr --create --disk /dev/nvme0n1 --part 1 --label Melody --loader '\EFI\BOOT\BOOTX64.EFI'" stores for this partition.
    private const string Expected =
        "01000000" + // LOAD_OPTION_ACTIVE
        "5e00" + // 94 bytes of device path: 42 + 48 + 4
        "4d0065006c006f00640079000000" + // Melody
        "04012a00" + // Media, hard drive, 42 bytes
        "01000000" + // Partition 1
        "0008000000000000" + // First sector 2048
        "0000080000000000" + // 524288 sectors
        "0403020106050807090a0b0c0d0e0f10" + // The GUID, with its first three parts little-endian
        "02" + "02" + // GPT, and the signature is a GUID
        "04043000" + // Media, file path, 48 bytes
        "5c00450046004900" + "5c0042004f004f005400" + "5c0042004f004f0054005800360034002e004500460049000000" + // \EFI \BOOT \BOOTX64.EFI
        "7fff0400"; // End of the whole path

    private static readonly EfiPartition s_partition = new(1, 2048, 524288, new Guid("01020304-0506-0708-090a-0b0c0d0e0f10"));
    private static readonly EfiBootEntry s_entry = new("Melody", s_partition, @"\EFI\BOOT\BOOTX64.EFI");

    [TestMethod]
    public void The_bytes_are_those_of_the_specification()
    {
        Assert.AreEqual(Expected, Convert.ToHexStringLower(s_entry.ToBytes()));
        Assert.IsTrue(EfiBootEntry.TryParse(Convert.FromHexString(Expected), out EfiBootEntry? entry));
        Assert.AreEqual(s_entry, entry);

        // Other tools add something for the program that is started.
        Assert.IsTrue(EfiBootEntry.TryParse(Convert.FromHexString(Expected + "57494e444f5753"), out entry));
        Assert.AreEqual(s_entry, entry);
    }

    [TestMethod]
    public void Each_architecture_has_its_loader()
    {
        Assert.AreEqual(@"\EFI\BOOT\BOOTX64.EFI", EfiBootEntry.GetDefaultFile(Architecture.X64));
        Assert.AreEqual(@"\EFI\BOOT\BOOTAA64.EFI", EfiBootEntry.GetDefaultFile(Architecture.Arm64));
        Assert.ThrowsExactly<PlatformNotSupportedException>(() => EfiBootEntry.GetDefaultFile(Architecture.X86));
    }

    [TestMethod]
    public void Damaged_bytes_are_no_entry()
    {
        byte[] good = Convert.FromHexString(Expected);
        for (int length = 0; length < good.Length; length++) Assert.IsFalse(EfiBootEntry.TryParse(good.AsSpan(0, length), out _), $"{length}");

        // The types and the lengths of the nodes, the length of the path, and the two bytes that say that the partition has a GUID.
        foreach (int offset in (int[])[4, 5, 20, 21, 22, 23, 60, 61, 62, 63, 64, 65, 110, 111, 112, 113])
        {
            byte[] bad = [.. good];
            bad[offset] ^= 0x10;
            Assert.IsFalse(EfiBootEntry.TryParse(bad, out _), $"{offset}");
        }
    }

    [TestMethod]
    public void An_entry_without_a_text_or_with_too_much_is_refused()
    {
        foreach (EfiBootEntry entry in (EfiBootEntry[])[s_entry with { Description = "" }, s_entry with { File = "" }, s_entry with { File = "\\a\0" }, s_entry with { Description = new string('m', 1000) }])
        {
            Assert.ThrowsExactly<InvalidOperationException>(() => entry.ToBytes());
        }
    }

    [TestMethod]
    public void The_entry_comes_first_and_the_others_stay()
    {
        // 0002 is only in the order, and 0003 only a variable. Other tools write small letters.
        var firmware = new FakeFirmware { ["BootOrder"] = [0, 0, 2, 0, 1, 0], ["Boot0000"] = Create("Windows"), ["Boot0001"] = [1, 2, 3], ["Boot0003"] = Create("Other"), ["Boot000a"] = Create("Tool"), ["BootCurrent"] = [0, 0], ["Timeout"] = [5, 0] };
        Dictionary<string, byte[]> before = new(firmware.Variables);
        Assert.AreEqual((ushort)4, s_entry.StoreFirst(firmware).ThrowIfError());

        Assert.AreEqual(Expected, Convert.ToHexStringLower(firmware["Boot0004"]));
        CollectionAssert.AreEqual(new byte[] { 4, 0, 0, 0, 2, 0, 1, 0 }, firmware["BootOrder"]);
        foreach ((string name, byte[] value) in before.Where(static variable => variable.Key != "BootOrder")) CollectionAssert.AreEqual(value, firmware[name], name);
        CollectionAssert.AreEqual(new[] { "Boot0004", "BootOrder" }, firmware.Writes, "The order is last.");
    }

    [TestMethod]
    public void The_entry_of_an_earlier_installation_is_replaced()
    {
        EfiBootEntry old = s_entry with { File = @"\EFI\MELODY\OLD.EFI" }, otherDisk = s_entry with { Partition = s_partition with { Id = Guid.NewGuid() } };
        var firmware = new FakeFirmware { ["BootOrder"] = [1, 0, 0x1A, 0, 0, 0], ["Boot0000"] = otherDisk.ToBytes(), ["Boot0001"] = Create("Windows"), ["Boot001A"] = old.ToBytes() };
        Assert.AreEqual((ushort)0x1A, s_entry.StoreFirst(firmware).ThrowIfError());
        Assert.AreEqual(Expected, Convert.ToHexStringLower(firmware["Boot001A"]));
        CollectionAssert.AreEqual(new byte[] { 0x1A, 0, 1, 0, 0, 0 }, firmware["BootOrder"]);
        CollectionAssert.AreEqual(otherDisk.ToBytes(), firmware["Boot0000"], "It is the same system on another disk.");
        Assert.HasCount(4, firmware.Variables);

        // The second time, there is nothing to do.
        firmware.Writes.Clear();
        Assert.AreEqual((ushort)0x1A, s_entry.StoreFirst(firmware).ThrowIfError());
        Assert.IsEmpty(firmware.Writes);
    }

    [TestMethod]
    public void A_firmware_without_an_order_gets_one()
    {
        var firmware = new FakeFirmware();
        Assert.AreEqual((ushort)0, s_entry.StoreFirst(firmware).ThrowIfError());
        CollectionAssert.AreEqual(new byte[] { 0, 0 }, firmware["BootOrder"]);
    }

    [TestMethod]
    [DataRow("Boot0001")]
    [DataRow("BootOrder")]
    public void A_firmware_that_refuses_keeps_its_order(string refused)
    {
        var firmware = new FakeFirmware { ["BootOrder"] = [0, 0], ["Boot0000"] = Create("Windows") };
        firmware.Refused = refused;
        Assert.AreEqual(LinuxError.NoSpaceLeft, s_entry.StoreFirst(firmware).Error);
        CollectionAssert.AreEqual(new byte[] { 0, 0 }, firmware["BootOrder"]);

        // The variable of the first attempt is used again.
        firmware.Refused = null;
        Assert.AreEqual((ushort)1, s_entry.StoreFirst(firmware).ThrowIfError());
        CollectionAssert.AreEqual(new byte[] { 1, 0, 0, 0 }, firmware["BootOrder"]);
        Assert.HasCount(3, firmware.Variables);
    }

    [TestMethod]
    public void An_order_that_cannot_be_read_is_not_replaced()
    {
        var firmware = new FakeFirmware { ["BootOrder"] = [0, 0] };
        firmware.Unreadable = "BootOrder";
        Assert.AreEqual(LinuxError.IOError, s_entry.StoreFirst(firmware).Error);
        Assert.IsEmpty(firmware.Writes);
    }

    [TestMethod]
    public void Without_a_UEFI_firmware_there_is_no_menu()
    {
        if (Directory.Exists(EfiVariables.MountPoint) && Directory.EnumerateFileSystemEntries(EfiVariables.MountPoint).Any()) Assert.Inconclusive("This machine has a UEFI firmware, and its boot menu stays as it is.");
        Assert.IsTrue(s_entry.StoreFirst().IsError);
    }

    private static byte[] Create(string description) => new EfiBootEntry(description, s_partition, @"\EFI\other.efi").ToBytes();

    private sealed class FakeFirmware : EfiBootEntry.IStore
    {
        internal Dictionary<string, byte[]> Variables { get; } = [];

        internal List<string> Writes { get; } = [];

        internal string? Refused { get; set; }

        internal string? Unreadable { get; set; }

        internal byte[] this[string name]
        {
            get => Variables[name];
            set => Variables[name] = value;
        }

        public LinuxResult<string[]> GetNames() => LinuxResult<string[]>.Success([.. Variables.Keys]);

        public LinuxResult<byte[]> Read(string name) =>
            name == Unreadable ? LinuxError.IOError : Variables.TryGetValue(name, out byte[]? value) ? LinuxResult<byte[]>.Success(value) : LinuxError.NoSuchFileOrDirectory;

        public LinuxResult Write(string name, byte[] value)
        {
            if (name == Refused) return LinuxError.NoSpaceLeft;
            Variables[name] = value;
            Writes.Add(name);
            return LinuxResult.Success;
        }
    }
}
