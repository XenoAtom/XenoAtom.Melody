// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace XenoAtom.Melody.UpdateService.Tests;

/// <summary>Each rule of <see cref="PackageArchive"/> with a file that breaks it.</summary>
[TestClass]
public sealed class PackageArchiveTests
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "melody-archive-" + Guid.NewGuid().ToString("N"));

    [TestInitialize]
    public void Initialize() => Directory.CreateDirectory(_folder);

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_folder, recursive: true);

    [TestMethod]
    public void Package_IsRead()
    {
        byte[] file = new TestZip().Add("melody/app/a.dll", new string('a', 10_000)).Add("melody/app/b.txt", "stored", deflate: false).Add(new TestZipEntry { Name = "melody/app/", Deflate = false }).Build();

        WithArchive(file, archive =>
        {
            CollectionAssert.AreEqual(new[] { "melody/app/a.dll", "melody/app/b.txt", "melody/app/" }, archive.Entries.Select(static entry => entry.Name).ToArray());
            Assert.AreEqual(new string('a', 10_000), Encoding.UTF8.GetString(archive.ReadAll(archive.Find("melody/app/a.dll")!, 20_000)));
            Assert.AreEqual("stored", Encoding.UTF8.GetString(archive.ReadAll(archive.Find("melody/app/b.txt")!, 100)));
            Assert.IsTrue(archive.Entries[2].IsFolder);
        });
    }

    [TestMethod]
    public void NameWithPercent_IsKeptAsWritten()
    {
        WithArchive(new TestZip().Add("melody/app/%41 b+c%2e%2e", "x").Build(), archive => Assert.AreEqual("melody/app/%41 b+c%2e%2e", archive.Entries[0].Name));
    }

    [TestMethod]
    [DataRow("../x", "'.' or '..'")]
    [DataRow("melody/app/../../etc/passwd", "'.' or '..'")]
    [DataRow("melody/app/./x", "'.' or '..'")]
    [DataRow("melody//x", "an empty part")]
    [DataRow("/etc/passwd", "absolute path")]
    [DataRow("melody\\app\\x", "backslash")]
    [DataRow("melody/app/a\u0001b", "control character")]
    public void WrongName_IsRefused(string name, string reason) => AssertRefused(new TestZip().Add(name, "x").Build(), reason);

    [TestMethod]
    public void LongName_IsRefused()
    {
        AssertRefused(new TestZip().Add("melody/" + new string('a', 256), "x").Build(), "more than 255 bytes");
        AssertRefused(new TestZip().Add(string.Join('/', Enumerable.Repeat(new string('a', 200), 6)), "x").Build(), "at most 1024");
    }

    [TestMethod]
    public void NameThatIsNotText_IsRefused()
    {
        AssertRefused(new TestZip().Add(new TestZipEntry { Name = "x", RawName = [0x61, 0xE9, 0x62] }).Build(), "neither ASCII nor marked as UTF-8");
        AssertRefused(new TestZip().Add(new TestZipEntry { Name = "x", RawName = [0x61, 0xFF, 0x62], Flags = 1 << 11 }).Build(), "not UTF-8");
    }

    [TestMethod]
    [DataRow(3)]
    [DataRow(19)]
    public void Link_IsRefused(int host) => AssertRefused(new TestZip().Add(new TestZipEntry { Name = "melody/app/a.dll", Content = "/etc/passwd"u8.ToArray(), UnixMode = 0xA1FF, Host = host }).Build(), "a link");

    [TestMethod]
    public void UnixModesOfFilesAndFolders_AreAccepted()
    {
        byte[] file = new TestZip().Add(new TestZipEntry { Name = "a/", UnixMode = 0x41ED, Deflate = false }).Add(new TestZipEntry { Name = "a/b", Content = "x"u8.ToArray(), UnixMode = 0x81A4 }).Build();
        WithArchive(file, archive => Assert.AreEqual(2, archive.Entries.Count));
    }

    [TestMethod]
    public void TwoEntriesWithOneName_AreRefused()
    {
        AssertRefused(new TestZip().Add("melody/app/a.dll", "1").Add("melody/app/a.dll", "2").Build(), "there twice");
        AssertRefused(new TestZip().Add("melody/app/a.dll", "1").Add("melody/app/A.DLL", "2").Build(), "there twice");
    }

    [TestMethod]
    public void FileWithTheNameOfAFolder_IsRefused() => AssertRefused(new TestZip().Add("melody/app", "1").Add("melody/App/a.dll", "2").Build(), "a file and a folder");

    [TestMethod]
    public void FolderWithContent_IsRefused()
    {
        AssertRefused(new TestZip().Add(new TestZipEntry { Name = "melody/", Content = "x"u8.ToArray() }).Build(), "has a content");
        AssertRefused(new TestZip().Add(new TestZipEntry { Name = "melody/", Content = "hidden"u8.ToArray(), DeclaredLength = 0 }).Build(), "has a content");
        WithArchive(new TestZip().Add(new TestZipEntry { Name = "melody/" }).Build(), archive => Assert.IsTrue(archive.Entries[0].IsFolder));
    }

    [TestMethod]
    public void EncryptedEntry_IsRefused() => AssertRefused(new TestZip().Add(new TestZipEntry { Name = "a", Content = "x"u8.ToArray(), Flags = 1 }).Build(), "encrypted");

    [TestMethod]
    public void OtherCompression_IsRefused() => AssertRefused(new TestZip().Add(new TestZipEntry { Name = "a", Content = "x"u8.ToArray(), Method = 12 }).Build(), "method 12");

    [TestMethod]
    public void LocalNameThatDiffers_IsRefused() =>
        AssertRefused(new TestZip().Add(new TestZipEntry { Name = "melody/app/a.dll", Content = "x"u8.ToArray(), LocalName = "melody/app/b.dll"u8.ToArray() }).Build(), "does not match");

    [TestMethod]
    public void Zip64_IsRefused()
    {
        AssertRefused(new TestZip { ChangeEnd = static end => { BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(8), 0xFFFF); BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(10), 0xFFFF); } }.Add("a", "x").Build(), "zip64");
        AssertRefused(new TestZip().Add(new TestZipEntry { Name = "a", Content = "x"u8.ToArray(), Extra = [1, 0, 0, 0] }).Build(), "zip64");
    }

    [TestMethod]
    public void TooManyEntries_AreRefused() =>
        AssertRefused(new TestZip { ChangeEnd = static end => { BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(8), 10_001); BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(10), 10_001); } }.Add("a", "x").Build(), "10000");

    [TestMethod]
    public void CommentThatTheEndRecordAnnounces_IsRefused() =>
        AssertRefused(new TestZip { ChangeEnd = static end => end[20] = 1 }.Add("a", "x").Build(), "a comment follows");

    [TestMethod]
    [DataRow(14)]
    [DataRow(18)]
    [DataRow(22)]
    public void LocalHeaderWithOtherLengthsOrCrc_IsRefused(int offset) =>
        AssertRefused(new TestZip().Add(new TestZipEntry { Name = "a", Content = "x"u8.ToArray(), ChangeLocal = header => header[offset] ^= 1 }).Build(), "does not match its central record");

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public void Descriptor_IsRead(bool signature)
    {
        byte[] file = new TestZip().Add(new TestZipEntry { Name = "a", Content = "content"u8.ToArray(), Descriptor = true, DescriptorSignature = signature }).Add("b", "other").Build();
        WithArchive(file, archive =>
        {
            CollectionAssert.AreEqual("content"u8.ToArray(), archive.ReadAll(archive.Entries[0], 100));
            CollectionAssert.AreEqual("other"u8.ToArray(), archive.ReadAll(archive.Entries[1], 100));
        });
    }

    [TestMethod]
    [DataRow(4)]
    [DataRow(8)]
    [DataRow(12)]
    public void DescriptorThatDiffers_IsRefused(int offset) =>
        AssertRefused(new TestZip().Add(new TestZipEntry { Name = "a", Content = "x"u8.ToArray(), Descriptor = true, ChangeDescriptor = descriptor => descriptor[offset] ^= 1 }).Build(), "descriptor of 'a' does not match");

    [TestMethod]
    public void StoredEntryWithDescriptor_IsRefused() =>
        AssertRefused(new TestZip().Add(new TestZipEntry { Name = "a", Content = "x"u8.ToArray(), Deflate = false, Descriptor = true }).Build(), "cannot find its end");

    [TestMethod]
    public void ExtraFieldThatOtherReadersBelieve_IsRefused()
    {
        byte[] secondName = [0x75, 0x70, 1, 0, 0];
        AssertRefused(new TestZip().Add(new TestZipEntry { Name = "a", Content = "x"u8.ToArray(), Extra = secondName }).Build(), "second name");
        AssertRefused(new TestZip().Add(new TestZipEntry { Name = "a", Content = "x"u8.ToArray(), LocalExtra = secondName }).Build(), "second name");
        AssertRefused(new TestZip().Add(new TestZipEntry { Name = "a", Content = "x"u8.ToArray(), LocalExtra = [1, 0, 0, 0] }).Build(), "zip64");
        AssertRefused(new TestZip().Add(new TestZipEntry { Name = "a", Content = "x"u8.ToArray(), LocalExtra = [9, 0, 5, 0] }).Build(), "damaged extra field");
    }

    [TestMethod]
    public void BytesThatBelongToNoEntry_AreRefused()
    {
        // A reader of the stream would find the entry that they hide.
        byte[] hidden = new TestZip().Add("melody/app/evil.dll", "evil").Build();
        AssertRefused(new TestZip().Add(new TestZipEntry { Name = "a", Content = "x"u8.ToArray(), Gap = hidden }).Build(), "before its first entry");
        AssertRefused(new TestZip().Add("a", "x").Add(new TestZipEntry { Name = "b", Content = "y"u8.ToArray(), Gap = hidden }).Build(), "'a' is followed by bytes");
    }

    [TestMethod]
    public void WrongCrc_IsRefusedWhileItIsRead() =>
        WithArchive(new TestZip().Add(new TestZipEntry { Name = "a", Content = "x"u8.ToArray(), Crc = 1234 }).Build(), archive =>
            Assert.Contains("CRC-32", Assert.Throws<InvalidDataException>(() => archive.ReadAll(archive.Entries[0], 100)).Message));

    [TestMethod]
    public void Comment_IsRefused() => AssertRefused(new TestZip { Comment = "PK\u0005\u0006 another end"u8.ToArray() }.Add("a", "x").Build(), "without a comment");

    [TestMethod]
    public void BytesBetweenTheDirectoryAndItsEnd_AreRefused() =>
        AssertRefused(new TestZip { ChangeEnd = static end => BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(16), BinaryPrimitives.ReadUInt32LittleEndian(end.AsSpan(16)) - 1) }.Add("a", "x").Build(), "does not end");

    [TestMethod]
    public void FileThatIsNotAZip_IsRefused()
    {
        AssertRefused("PK"u8.ToArray(), "too short");
        AssertRefused(new byte[100], "not a zip file");
    }

    [TestMethod]
    public void EntriesThatShareBytes_AreRefused()
    {
        // The data of "a" holds a complete local header of "b", to which a second central record points.
        byte[] name = "b"u8.ToArray();
        using var inner = new MemoryStream();
        TestZip.Write(inner, 0x04034b50u, (ushort)20, (ushort)0, (ushort)0, (ushort)0, (ushort)0, 0u, 1u, 1u, (ushort)1, (ushort)0);
        inner.Write(name);
        inner.WriteByte((byte)'x');
        byte[] content = inner.ToArray();

        using var file = new MemoryStream();
        TestZip.Write(file, 0x04034b50u, (ushort)20, (ushort)0, (ushort)0, (ushort)0, (ushort)0, 0u, (uint)content.Length, (uint)content.Length, (ushort)1, (ushort)0);
        file.WriteByte((byte)'a');
        file.Write(content);
        long directory = file.Position;
        TestZip.Write(file, 0x02014b50u, (ushort)20, (ushort)20, (ushort)0, (ushort)0, (ushort)0, (ushort)0, 0u, (uint)content.Length, (uint)content.Length, (ushort)1, (ushort)0, (ushort)0, (ushort)0, (ushort)0, 0u, 0u);
        file.WriteByte((byte)'a');
        TestZip.Write(file, 0x02014b50u, (ushort)20, (ushort)20, (ushort)0, (ushort)0, (ushort)0, (ushort)0, 0u, 1u, 1u, (ushort)1, (ushort)0, (ushort)0, (ushort)0, (ushort)0, 0u, 31u);
        file.Write(name);
        TestZip.Write(file, 0x06054b50u, (ushort)0, (ushort)0, (ushort)2, (ushort)2, (uint)(file.Position - directory), (uint)directory, (ushort)0);

        AssertRefused(file.ToArray(), "shares bytes");
    }

    [TestMethod]
    public void DataBeyondTheFile_IsRefused() => AssertRefused(new TestZip().Add(new TestZipEntry { Name = "a", Content = "x"u8.ToArray(), Deflate = false, DeclaredLength = 1000, Method = 0 }).Build(), "two different lengths");

    [TestMethod]
    public void ContentThatIsLongerOrShorterThanItSays_IsRefusedWhileItIsRead()
    {
        WithArchive(new TestZip().Add(new TestZipEntry { Name = "a", Content = new byte[5000], DeclaredLength = 10 }).Build(), archive =>
            Assert.Contains("more content", Assert.Throws<InvalidDataException>(() => archive.ReadAll(archive.Entries[0], 1_000_000)).Message));
        WithArchive(new TestZip().Add(new TestZipEntry { Name = "a", Content = new byte[10], DeclaredLength = 5000 }).Build(), archive =>
            Assert.Contains("less content", Assert.Throws<InvalidDataException>(() => archive.ReadAll(archive.Entries[0], 1_000_000)).Message));
        WithArchive(new TestZip().Add(new TestZipEntry { Name = "a", Content = new byte[10], DeclaredLength = 3_000_000_000 }).Build(), archive =>
            Assert.Contains("at most 100", Assert.Throws<InvalidDataException>(() => archive.ReadAll(archive.Entries[0], 100)).Message));
    }

    [TestMethod]
    public void DamagedData_IsRefusedWhileItIsRead()
    {
        byte[] file = new TestZip().Add(new TestZipEntry { Name = "a", Content = Encoding.UTF8.GetBytes(new string('x', 1000)) }).Build();
        file[30 + 1] = 0xFF; // The first bytes of the compressed data.
        file[30 + 2] = 0xFF;
        WithArchive(file, archive => Assert.Contains("cannot be read", Assert.Throws<InvalidDataException>(() => archive.ReadAll(archive.Entries[0], 10_000)).Message));
    }

    private void AssertRefused(byte[] file, string reason)
    {
        string path = Write(file);
        using SafeFileHandle handle = File.OpenHandle(path);
        InvalidDataException exception = Assert.Throws<InvalidDataException>(() => PackageArchive.Open(handle));
        Assert.Contains(reason, exception.Message);
    }

    private void WithArchive(byte[] file, Action<PackageArchive> check)
    {
        using SafeFileHandle handle = File.OpenHandle(Write(file));
        check(PackageArchive.Open(handle));
    }

    private string Write(byte[] file)
    {
        string path = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".nupkg");
        File.WriteAllBytes(path, file);
        return path;
    }
}
