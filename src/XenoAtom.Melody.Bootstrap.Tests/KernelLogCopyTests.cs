// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.Bootstrap.Tests;

[TestClass]
public sealed class KernelLogCopyTests
{
    private readonly string _root = Directory.CreateTempSubdirectory("melody-copy-").FullName;

    // PID 1 creates it.
    private string Copies => Path.Combine(_root, "early-log");

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    [TestMethod]
    public void ACopyHasTheRecordsAsTheKernelGivesThem()
    {
        KernelLogCopyHeader header = NewHeader();
        Write(header, "14,7,1000,-;melody-init: d\\xc3\\xa9but\n", "6,8,2000,-;usb 1-1: new device\n SUBSYSTEM=usb\n DEVICE=c189:1\n", "14,5120,3000,-;melody-init: end");

        string[] lines = File.ReadAllText(Path.Combine(Copies, header.BootId + ".txt")).Split('\n');
        Assert.AreEqual($"melody-kernel-log 1 {header.BootId} 7.3.10-0-lts 1797969600000 0000000000000005120", lines[0]);
        Assert.IsTrue(KernelLogCopyHeader.TryParse(lines[0], out KernelLogCopyHeader read));
        Assert.AreEqual(header with { LastSequence = 5120 }, read);
        CollectionAssert.AreEqual(
            new[] { "14,7,1000,-;melody-init: d\\xc3\\xa9but", "6,8,2000,-;usb 1-1: new device", " SUBSYSTEM=usb", " DEVICE=c189:1", "14,5120,3000,-;melody-init: end", "" },
            lines[1..]);
    }

    [TestMethod]
    public void ALaterCopyOfTheSameBootReplacesTheFirst()
    {
        KernelLogCopyHeader header = NewHeader();
        Write(header, "14,0,1,-;melody-init: a much longer first message\n", "14,1,1,-;melody-init: one\n");
        Write(header, "14,2,1,-;melody-init: two\n");
        string text = File.ReadAllText(Directory.GetFiles(Copies).Single());
        StringAssert.EndsWith(text, " 0000000000000000002\n14,2,1,-;melody-init: two\n");
    }

    [TestMethod]
    public void AFailureKeepsTheCopyBefore()
    {
        KernelLogCopyHeader header = NewHeader();
        Write(header, "14,0,1,-;melody-init: zero\n");
        Assert.ThrowsExactly<IOException>(() => KernelLogCopy.Write(Copies, null, header, static onRecord =>
        {
            onRecord("14,1,1,-;melody-init: one\n"u8);
            throw new IOException("the disk is full");
        }));
        StringAssert.EndsWith(File.ReadAllText(Directory.GetFiles(Copies).Single()), "zero\n");
    }

    [TestMethod]
    public void OnlyTheLatestBootsHaveACopy()
    {
        KernelLogCopyHeader[] boots = [.. Enumerable.Range(0, 6).Select(static _ => NewHeader())];
        for (int i = 0; i < boots.Length; i++)
        {
            Write(boots[i], "14,0,1,-;melody-init: text\n");
            File.SetLastWriteTimeUtc(Path.Combine(Copies, boots[i].BootId + ".txt"), new DateTime(2026, 12, 1 + i, 0, 0, 0, DateTimeKind.Utc));
        }

        // A machine without a battery for its clock, whose power was cut during a copy.
        KernelLogCopyHeader last = NewHeader();
        File.WriteAllText(Path.Combine(Copies, boots[0].BootId + ".txt.tmp"), "half");
        foreach (string file in Directory.GetFiles(Copies, "*.txt")) File.SetLastWriteTimeUtc(file, File.GetLastWriteTimeUtc(file).AddYears(10));
        Write(last, "14,0,1,-;melody-init: text\n");

        CollectionAssert.AreEquivalent(
            new[] { boots[3], boots[4], boots[5], last }.Select(static boot => boot.BootId + ".txt").ToArray(),
            Directory.GetFiles(Copies).Select(Path.GetFileName).ToArray());
    }

    [TestMethod]
    public void AnEmptyKernelLogIsAValidCopy()
    {
        KernelLogCopyHeader header = NewHeader();
        Write(header);
        Assert.IsTrue(KernelLogCopyHeader.TryParse(File.ReadAllText(Directory.GetFiles(Copies).Single()).TrimEnd('\n'), out KernelLogCopyHeader read));
        Assert.AreEqual(0, read.LastSequence);
    }

    [TestMethod]
    public void TheCopyIsPrivateAndALinkIsNotFollowed()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Needs the permissions of Linux.");
            return;
        }

        const UnixFileMode file = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead;
        const UnixFileMode directory = file | UnixFileMode.UserExecute | UnixFileMode.GroupExecute;
        Directory.CreateDirectory(Copies, directory | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite);
        KernelLogCopyHeader header = NewHeader();
        string victim = Path.Combine(_root, "victim");
        File.WriteAllText(victim, "untouched");
        File.CreateSymbolicLink(Path.Combine(Copies, header.BootId + ".txt.tmp"), victim);
        File.CreateSymbolicLink(Path.Combine(Copies, header.BootId + ".txt"), victim);
        Write(header, "14,0,1,-;melody-init: text\n");
        Assert.AreEqual("untouched", File.ReadAllText(victim));
        Assert.AreEqual(directory, File.GetUnixFileMode(Copies));
        string copy = Directory.GetFiles(Copies).Single();
        Assert.IsNull(File.ResolveLinkTarget(copy, returnFinalTarget: false));
        Assert.AreEqual(file, File.GetUnixFileMode(copy));

        Directory.Delete(Copies, recursive: true);
        string other = Directory.CreateDirectory(Path.Combine(_root, "other")).FullName;
        Directory.CreateSymbolicLink(Copies, other);
        try
        {
            Write(header, "14,0,1,-;melody-init: text\n");
            Assert.Fail("The directory is a link.");
        }
        catch (Exception ex) when (ex is not AssertFailedException)
        {
            Assert.IsEmpty(Directory.GetFileSystemEntries(other));
        }
    }

    private static KernelLogCopyHeader NewHeader() => new(Guid.NewGuid().ToString("D"), "7.3.10-0-lts", 1797969600000, 0);

    private void Write(KernelLogCopyHeader header, params string[] records) =>
        KernelLogCopy.Write(Copies, readerGroupId: null, header, onRecord =>
        {
            foreach (string record in records) onRecord(Encoding.UTF8.GetBytes(record));
        });
}
