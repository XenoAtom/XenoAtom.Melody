// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Tests;

/// <summary>
/// The two copies of the system on a disk, with folders instead of its partitions.
/// </summary>
[TestClass]
public sealed class SystemCopiesTests
{
    private static readonly Guid Esp = new("01020304-0506-0708-090a-0b0c0d0e0f10");
    private readonly List<string> _events = [];
    private string _root = "";

    private string Trial => Path.Combine(_root, "trial");

    [TestInitialize]
    public void Initialize()
    {
        _root = Directory.CreateTempSubdirectory("melody-system-copies-").FullName;
        foreach (string folder in (string[])["esp/melody/a", "esp/melody/b", "trial"]) Directory.CreateDirectory(Path.Combine(_root, folder));
        WriteCopy('A', "os-1");
        File.WriteAllBytes(Path.Combine(_root, "esp", SystemDiskLayout.DefaultFile), SystemDiskLayout.CreateDefaultFile('A'));
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public void Describes_both_copies()
    {
        using (SystemCopies copies = Open('A'))
        {
            Assert.AreEqual('A', copies.Default);
            Assert.AreEqual(new SystemCopy('B', "os-b", CanStart: false, Image: null), copies.Other);
            Assert.AreEqual("os-1", copies.Current.Image?.Generation);
            Assert.IsTrue(copies.Current.CanStart);
        }

        WriteCopy('B', "os-2");
        File.WriteAllText(Path.Combine(_root, "esp", SystemDiskLayout.DefaultFile), "wrong");
        using (SystemCopies copies = Open('B'))
        {
            Assert.AreEqual('A', copies.Default, "The boot loader starts A when the file is wrong.");
            Assert.AreEqual("os-2", copies.Current.Image?.Generation);
            Assert.AreEqual("os-1", copies.Other.Image?.Generation);
        }
    }

    [TestMethod]
    public void A_copy_that_works_becomes_the_default()
    {
        WriteCopy('B', "os-2");
        new SystemTrial('B', "os-2", DateTimeOffset.UnixEpoch).Save(Trial);
        using (SystemCopies copies = Open('B'))
        {
            copies.ConfirmCurrent();
            Assert.AreEqual('B', copies.Default);
        }

        byte[] content = File.ReadAllBytes(Path.Combine(_root, "esp", SystemDiskLayout.DefaultFile));
        Assert.HasCount(SystemDiskLayout.DefaultFileSize, content);
        Assert.AreEqual((byte)'B', content[0]);
        Assert.IsNull(SystemTrial.Load(Trial));
        Assert.IsEmpty(Directory.GetFiles(Trial));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("A file that is longer than one sector.")]
    public void The_file_with_the_default_copy_gets_its_size_back(string content)
    {
        string path = Path.Combine(_root, "esp", SystemDiskLayout.DefaultFile);
        File.WriteAllText(path, content.PadRight(content.Length == 0 ? 0 : 1000));
        using (SystemCopies copies = Open('B')) copies.ConfirmCurrent();
        CollectionAssert.AreEqual(SystemDiskLayout.CreateDefaultFile('B'), File.ReadAllBytes(path));
    }

    [TestMethod]
    public void The_order_is_stored_after_its_trial()
    {
        WriteCopy('B', "os-2");
        using (SystemCopies copies = Open('A')) copies.StartOtherOnce();

        CollectionAssert.AreEqual(new[] { $"order B on {Esp}, trial of B" }, _events);
        Assert.AreEqual("os-2", SystemTrial.Load(Trial)?.Generation);
        Assert.IsFalse(SystemTrial.Load(Trial)!.Failed);
        Assert.AreEqual((byte)'A', File.ReadAllBytes(Path.Combine(_root, "esp", SystemDiskLayout.DefaultFile))[0]);
    }

    [TestMethod]
    public void Nothing_changes_when_the_firmware_refuses_the_order()
    {
        WriteCopy('B', "os-2");
        using SystemCopies copies = Open('A', static (_, _) => throw new LinuxException(LinuxError.IOError, "order"));
        Assert.ThrowsExactly<LinuxException>(copies.StartOtherOnce);
        Assert.IsNull(SystemTrial.Load(Trial));
    }

    [TestMethod]
    public void Only_a_complete_copy_that_is_not_the_default_one_is_tried()
    {
        using (SystemCopies copies = Open('A')) Assert.ThrowsExactly<InvalidOperationException>(copies.StartOtherOnce);

        // B runs once, so A already starts after any reset. An order for A would be no trial.
        WriteCopy('B', "os-2");
        using (SystemCopies copies = Open('B')) Assert.ThrowsExactly<InvalidOperationException>(copies.StartOtherOnce);
        Assert.IsEmpty(_events);
        Assert.IsNull(SystemTrial.Load(Trial));
    }

    [TestMethod]
    public void The_order_has_the_layout_that_the_boot_loader_reads()
    {
        byte[] order = SystemDiskLayout.CreateBootOnce('B', Esp);

        // The letter, then the GUID as it is in the partition table and in a device path: its first three parts are little-endian.
        Assert.AreEqual("42" + "04030201" + "0605" + "0807" + "090a0b0c0d0e0f10", Convert.ToHexStringLower(order));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => SystemDiskLayout.CreateBootOnce('C', Esp));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("{")]
    [DataRow("null")]
    [DataRow("""{"copy":"C","time":"2026-12-23T10:00:00+00:00"}""")]
    [DataRow("""{"copy":"AB","time":"2026-12-23T10:00:00+00:00"}""")]
    public void A_damaged_trial_is_no_trial(string content)
    {
        File.WriteAllText(Path.Combine(Trial, SystemTrial.FileName), content);
        Assert.IsNull(SystemTrial.Load(Trial));
    }

    private SystemCopies Open(char current, Action<char, Guid>? writeOrder = null) =>
        new(new EspVolume(Path.Combine(_root, "esp")), new BootCopy(current, BootCopyReason.Default, Esp), static copy => $"os-{char.ToLowerInvariant(copy)}", Trial)
        {
            WriteOrder = writeOrder ?? ((copy, esp) => _events.Add($"order {copy} on {esp}, trial of {SystemTrial.Load(Trial)?.Copy}")),
        };

    private void WriteCopy(char copy, string generation)
    {
        SystemImageFile file = SystemImageFile.FromBytes("content"u8);
        string folder = Path.Combine(_root, "esp", SystemDiskLayout.GetCopyFolder(copy));
        File.WriteAllBytes(Path.Combine(folder, SystemDiskLayout.ImageInfoFileName), new SystemImageInfo(1, "1.0", generation, "x64", file, file, file).ToJson());
        File.WriteAllBytes(Path.Combine(folder, SystemDiskLayout.BootConfigFileName), SystemDiskLayout.CreateBootConfig(copy, "quiet"));
    }
}
