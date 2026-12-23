// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace XenoAtom.Melody.UpdateService.Tests;

/// <summary>The signature of nuget.org, with real packages from the cache of NuGet and with packages that the tests sign themselves.</summary>
[TestClass]
public sealed class NuGetSignatureTests
{
    private static readonly string[] s_known = [.. NuGetSignature.Certificates, TestNuGetSigner.CertificateSha256];

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "melody-signature-" + Guid.NewGuid().ToString("N"));
    private readonly List<SafeFileHandle> _handles = [];

    [TestInitialize]
    public void Initialize() => Directory.CreateDirectory(_folder);

    [TestCleanup]
    public void Cleanup()
    {
        foreach (SafeFileHandle handle in _handles) handle.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [TestMethod]
    public void PackageSignedByNuGet_HasItsOwners()
    {
        // The project uses this package, so the restore has put it into the cache. nuget.org has signed it as the repository.
        NuGetSignatureCheck check = Check(File.ReadAllBytes(RealPackages.Find("XenoAtom.JsonRpc")), NuGetSignature.Certificates);

        Assert.IsNull(check.Problem);
        CollectionAssert.AreEqual(new[] { "XenoAtom" }, check.Signer!.Owners);
        CollectionAssert.Contains(NuGetSignature.Certificates, check.Signer.Certificate);
    }

    [TestMethod]
    public void PackageSignedByItsAuthorAndCountersignedByNuGet_IsNotBelieved()
    {
        // The countersignature of nuget.org signs only the bytes of the author's signature, whose certificate the machine cannot check.
        NuGetSignatureCheck check = Check(File.ReadAllBytes(RealPackages.Find("MSTest")), NuGetSignature.Certificates);

        Assert.IsNull(check.Signer);
        Assert.Contains("only countersigned", check.Problem ?? string.Empty);
    }

    [TestMethod]
    public void ChangedContent_IsRefused()
    {
        byte[] file = File.ReadAllBytes(RealPackages.Find("XenoAtom.JsonRpc"));
        ArchiveEntry entry = Open(file).Entries.First(static entry => entry.Name.EndsWith(".dll", StringComparison.Ordinal));
        file[entry.DataOffset + entry.CompressedLength / 2] ^= 1;

        Assert.Contains("changed after it was signed", Assert.Throws<InvalidDataException>(() => Check(file, NuGetSignature.Certificates)).Message);
    }

    [TestMethod]
    public void ChangedName_IsRefused()
    {
        // The name changes in its local header and in the central directory, so that the zip file stays one.
        byte[] file = File.ReadAllBytes(RealPackages.Find("XenoAtom.JsonRpc"));
        byte[] name = Encoding.ASCII.GetBytes(Open(file).Entries.First(static entry => entry.Name.EndsWith(".dll", StringComparison.Ordinal)).Name);
        int found = 0;
        for (int index = file.AsSpan().IndexOf(name); index >= 0; index = IndexOf(file, name, index + 1))
        {
            file[index + name.Length - 5] ^= 0x20; // The case of the letter before ".dll".
            found++;
        }
        Assert.AreEqual(2, found);

        Assert.Contains("changed after it was signed", Assert.Throws<InvalidDataException>(() => Check(file, NuGetSignature.Certificates)).Message);
    }

    [TestMethod]
    public void ChangedSignature_IsRefused()
    {
        byte[] file = File.ReadAllBytes(RealPackages.Find("XenoAtom.JsonRpc"));
        PackageArchive archive = Open(file);
        ArchiveEntry entry = archive.Entries[^1];
        var cms = new SignedCms();
        cms.Decode(archive.ReadAll(entry, 1 << 20));
        int value = IndexOf(file, cms.SignerInfos[0].GetSignature(), (int)entry.DataOffset);
        file[value + 10] ^= 1;
        FixCrc(file, archive, entry);

        Assert.Contains("not valid", Assert.Throws<InvalidDataException>(() => Check(file, NuGetSignature.Certificates)).Message);
    }

    [TestMethod]
    public void AnyChangedByteOfTheSignature_ChangesNothingThatIsBelieved()
    {
        // Only what nuget.org has signed counts. A byte elsewhere, as in the time stamp, which Melody does not read, may change.
        byte[] file = File.ReadAllBytes(RealPackages.Find("XenoAtom.JsonRpc"));
        PackageArchive archive = Open(file);
        ArchiveEntry signature = archive.Entries[^1];
        int believed = 0;
        for (long offset = signature.DataOffset; offset < signature.End; offset += 101)
        {
            byte[] changed = (byte[])file.Clone();
            changed[offset] ^= 1;
            FixCrc(changed, archive, signature);
            NuGetSignatureCheck check;
            try
            {
                check = Check(changed, NuGetSignature.Certificates);
            }
            catch (InvalidDataException)
            {
                continue;
            }
            if (check.Signer is { } signer)
            {
                CollectionAssert.AreEqual(new[] { "XenoAtom" }, signer.Owners, $"The byte at {offset} has changed the owners.");
                believed++;
            }
        }
        Assert.IsGreaterThan(0, believed, "No change reached the check of the signature.");
    }

    /// <summary>Gives an entry the CRC-32 of its changed content, so that only the check of the signature can find the change.</summary>
    private static void FixCrc(byte[] file, PackageArchive archive, ArchiveEntry entry)
    {
        uint crc = TestZip.Crc32(file.AsSpan((int)entry.DataOffset, (int)entry.Length));
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan((int)entry.LocalHeaderOffset + 14), crc);
        BinaryPrimitives.WriteUInt32LittleEndian(file.AsSpan((int)archive.CentralDirectoryOffset + entry.RecordOffset + 16), crc);
    }

    [TestMethod]
    public void PackageSignedLikeNuGet_IsAccepted()
    {
        NuGetSignatureCheck check = Check(TestNuGetSigner.Sign(new TestPackage().Build(), ["XenoAtom", "Other"]), s_known);

        CollectionAssert.AreEqual(new[] { "XenoAtom", "Other" }, check.Signer!.Owners);
        Assert.AreEqual(TestNuGetSigner.CertificateSha256, check.Signer.Certificate);
    }

    [TestMethod]
    public void PackageCountersignedLikeNuGet_IsNotBelieved()
    {
        NuGetSignatureCheck check = Check(TestNuGetSigner.Sign(new TestPackage().Build(), ["XenoAtom"], byAuthor: true), s_known);

        Assert.IsNull(check.Signer);
        Assert.Contains("only countersigned", check.Problem ?? string.Empty);
    }

    [TestMethod]
    public void UnknownCertificate_IsNotNuGet()
    {
        NuGetSignatureCheck check = Check(TestNuGetSigner.Sign(new TestPackage().Build(), ["XenoAtom"]), NuGetSignature.Certificates);

        Assert.IsNull(check.Signer);
        Assert.Contains("does not know", check.Problem ?? string.Empty);
    }

    [TestMethod]
    public void OtherRepository_IsNotNuGet() =>
        Assert.Contains("another repository", Check(TestNuGetSigner.Sign(new TestPackage().Build(), ["XenoAtom"], repository: "https://example.com/v3/index.json"), s_known).Problem ?? string.Empty);

    [TestMethod]
    public void PackageWithoutSignature_IsNotNuGet() => Assert.AreEqual("it is not signed", Check(new TestPackage().Build(), s_known).Problem ?? string.Empty);

    [TestMethod]
    public void PackageSignedByItsAuthorOnly_IsNotNuGet()
    {
        byte[] package = new TestPackage().Build();
        string text = $"Version:1\n\n2.16.840.1.101.3.4.2.1-Hash:{Convert.ToBase64String(SHA256.HashData(package))}\n\n";
        var cms = new SignedCms(new ContentInfo(Encoding.UTF8.GetBytes(text)));
        cms.ComputeSignature(new CmsSigner(TestNuGetSigner.Author), silent: true);

        Assert.Contains("author only", Check(TestNuGetSigner.Append(package, cms.Encode()), s_known).Problem ?? string.Empty);
    }

    [TestMethod]
    public void SignatureThatIsNotTheLastEntry_IsRefused()
    {
        byte[] signed = TestNuGetSigner.Sign(new TestPackage().Build(), ["XenoAtom"]);
        PackageArchive archive = Open(signed);
        byte[] signature = archive.ReadAll(archive.Entries[^1], 1 << 20);
        TestZip zip = new TestPackage().ToZip();
        zip.Entries.Insert(1, new TestZipEntry { Name = NuGetSignature.FileName, Content = signature, Deflate = false });

        Assert.Contains("not the last entry", Assert.Throws<InvalidDataException>(() => Check(zip.Build(), s_known)).Message);
    }

    [TestMethod]
    public void CompressedSignature_IsRefused()
    {
        TestZip zip = new TestPackage().ToZip();
        zip.Add(new TestZipEntry { Name = NuGetSignature.FileName, Content = new byte[100] });

        Assert.Contains("not stored as NuGet stores it", Assert.Throws<InvalidDataException>(() => Check(zip.Build(), s_known)).Message);
    }

    [TestMethod]
    public void SignatureWithTwoListsOfOwners_IsRefused()
    {
        // A second list could be read instead of the first one.
        byte[] package = new TestPackage().Build();
        byte[] signed = TestNuGetSigner.Sign(package, ["XenoAtom"]);
        PackageArchive archive = Open(signed);
        var cms = new SignedCms();
        cms.Decode(archive.ReadAll(archive.Entries[^1], 1 << 20));
        var signer = new CmsSigner(TestNuGetSigner.Certificate) { DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1") };
        foreach (CryptographicAttributeObject attribute in cms.SignerInfos[0].SignedAttributes)
        {
            if (attribute.Oid.Value is "1.2.840.113549.1.9.3" or "1.2.840.113549.1.9.4") continue;
            foreach (AsnEncodedData value in attribute.Values) signer.SignedAttributes.Add(new AsnEncodedData(attribute.Oid, value.RawData));
        }
        signer.SignedAttributes.Add(new AsnEncodedData("1.3.6.1.4.1.311.84.2.1.1.2", [0x30, 0x07, 0x0C, 0x05, (byte)'E', (byte)'v', (byte)'i', (byte)'l', (byte)'!']));
        var again = new SignedCms(cms.ContentInfo);
        again.ComputeSignature(signer, silent: true);

        Assert.Contains("more than once", Assert.Throws<InvalidDataException>(() => Check(TestNuGetSigner.Append(package, again.Encode()), s_known)).Message);
    }

    private NuGetSignatureCheck Check(byte[] file, IReadOnlyCollection<string> certificates)
    {
        string path = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".nupkg");
        File.WriteAllBytes(path, file);
        using SafeFileHandle handle = File.OpenHandle(path);
        return NuGetSignature.Check(PackageArchive.Open(handle), certificates);
    }

    private PackageArchive Open(byte[] file)
    {
        string path = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".nupkg");
        File.WriteAllBytes(path, file);
        SafeFileHandle handle = File.OpenHandle(path);
        _handles.Add(handle);
        return PackageArchive.Open(handle);
    }

    private static int IndexOf(byte[] file, byte[] value, int start)
    {
        int index = file.AsSpan(start).IndexOf(value);
        return index < 0 ? -1 : start + index;
    }
}

/// <summary>Finds the packages that the restore of the tests has put into the cache of NuGet.</summary>
internal static class RealPackages
{
    /// <summary>Finds a package in the version that the build of this project uses. The project file names the packages.</summary>
    public static string Find(string id)
    {
        string version = typeof(RealPackages).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(attribute => attribute.Key == $"{id}.Version").Value!;
        id = id.ToLowerInvariant();
        string root = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } packages ? packages : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        string path = Path.Combine(root, id, version, $"{id}.{version}.nupkg");
        return File.Exists(path) ? path : throw new AssertFailedException($"'{path}' is missing. The restore of this project puts it into the cache of NuGet.");
    }
}
