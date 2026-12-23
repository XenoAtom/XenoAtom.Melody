// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.UpdateService;

/// <summary>The repository signature of nuget.org on a package: the names of the owners of the package, which nuget.org has signed.</summary>
/// <param name="Owners">The names of the owners on nuget.org that are possible names of an owner.</param>
/// <param name="Certificate">The SHA-256 of the certificate that has signed.</param>
internal sealed record NuGetSigner(string[] Owners, string Certificate);

/// <summary>What <see cref="NuGetSignature.Check"/> has found.</summary>
/// <param name="Signer">The signature of nuget.org, or <see langword="null"/> when the package has none.</param>
/// <param name="Problem">Why it has none, for people, or <see langword="null"/>.</param>
internal sealed record NuGetSignatureCheck(NuGetSigner? Signer, string? Problem);

/// <summary>
/// Checks the signature of nuget.org on a package without the NuGet client. No authority and no date is looked at, so the clock of the machine does not matter: the certificate itself has to be one
/// that the machine knows.
/// </summary>
/// <remarks>
/// The signature is the entry <see cref="FileName"/>, last and not compressed. It signs a text with the SHA-256 of the package as it was before the entry was added. nuget.org signs it as the repository,
/// and puts the owners of the package into the signed attributes. A package that its author has signed is not believed: nuget.org then only countersigns the bytes of the author's signature.
/// </remarks>
internal static class NuGetSignature
{
    /// <summary>The name of the entry with the signature.</summary>
    public const string FileName = ".signature.p7s";

    /// <summary>The address of nuget.org in its signatures.</summary>
    public const string Repository = "https://api.nuget.org/v3/index.json";

    /// <summary>The SHA-256 of the certificates with which nuget.org has signed packages: from 2018, from 2021 and from 2024. An image adds a new one with <see cref="PackageCertificateAttribute"/>.</summary>
    public static readonly string[] Certificates =
    [
        "0e5f38f57dc1bcc806d8494f4f90fbcedd988b46760709cbeec6f4219aa6157d",
        "5a2901d6ada3d18260b9c6dfe2133c95d74b9eef6ae0e5dc334c8454d1477df4",
        "1f4b311d9acc115c8dc8018b5a49e00fce6da8e2855f9f014ca6f34570bc482d",
    ];

    private const int MaxSignatureLength = 1 << 20;
    private const int MaxOwners = 100;
    private const string RepositoryAttribute = "1.3.6.1.4.1.311.84.2.1.1.1", OwnersAttribute = "1.3.6.1.4.1.311.84.2.1.1.2";
    private const string CommitmentTypeAttribute = "1.2.840.113549.1.9.16.2.16", ReceiptCommitment = "1.2.840.113549.1.9.16.6.2";
    private const string Sha256HashLine = "2.16.840.1.101.3.4.2.1-Hash:";

    /// <summary>Checks the signature of a package.</summary>
    /// <param name="archive">The package.</param>
    /// <param name="certificates">The SHA-256 of the certificates of nuget.org that the machine knows.</param>
    /// <returns>The signature of nuget.org, or why the package has none.</returns>
    /// <exception cref="InvalidDataException">The package has a signature that is damaged, or the package was changed after it was signed. The message tells why.</exception>
    public static NuGetSignatureCheck Check(PackageArchive archive, IReadOnlyCollection<string> certificates)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(certificates);
        ArchiveEntry? entry = archive.Entries.FirstOrDefault(static entry => entry.Name.Equals(FileName, StringComparison.OrdinalIgnoreCase));
        if (entry is null) return new(null, "it is not signed");
        if (!ReferenceEquals(entry, archive.Entries[^1]) || entry.Name != FileName) throw new InvalidDataException($"Its signature is not the last entry {FileName}.");
        if (entry.IsCompressed || entry.HasDescriptor || entry.End != archive.CentralDirectoryOffset || entry.RecordOffset + entry.RecordLength != archive.CentralDirectory.Length)
            throw new InvalidDataException("Its signature is not stored as NuGet stores it: last, and not compressed.");
        byte[] signature = archive.ReadAll(entry, MaxSignatureLength);

        var cms = new SignedCms();
        SignerInfo signer;
        try
        {
            cms.Decode(signature);
            if (cms.Detached || cms.SignerInfos.Count != 1) throw new InvalidDataException("Its signature does not have exactly one signer.");
            signer = cms.SignerInfos[0];
            if (!IsRepository(signer))
            {
                // A countersignature signs only the bytes of the author's signature. Without authorities, the certificate of the author proves nothing,
                // and anybody can make one whose key fits these bytes over other content.
                return new(null, signer.CounterSignerInfos.Cast<SignerInfo>().Any(IsRepository)
                    ? "it is signed by its author, and nuget.org has only countersigned this signature, which does not cover the content for a machine without authorities. Melody believes a package that nuget.org alone has signed"
                    : "it is signed by its author only, and not by nuget.org");
            }
            signer.CheckSignature(verifySignatureOnly: true);
        }
        catch (Exception exception) when (exception is CryptographicException || (exception is ArgumentException && OperatingSystem.IsMacOS())) // From .NET on macOS, for a damaged key.
        {
            throw new InvalidDataException($"Its signature is not valid: {exception.Message}", exception);
        }

        string hash = ComputeHash(archive, entry);
        if (ReadHash(cms.ContentInfo.Content) != hash) throw new InvalidDataException("It was changed after it was signed.");

        // CheckSignature has found it, or has failed.
        X509Certificate2 found = signer.Certificate ?? throw new InvalidDataException("Its signature has no certificate.");
        string certificate = Convert.ToHexStringLower(SHA256.HashData(found.RawData));
        if (!certificates.Contains(certificate))
            return new(null, $"it is signed by '{PackageText.Show(found.Subject)}' with the certificate {certificate}, which this machine does not know as one of nuget.org");
        if (ReadText(signer, RepositoryAttribute) is not { } repository || repository != Repository) return new(null, $"it is signed for another repository than {Repository}");
        return new(new NuGetSigner(ReadOwners(signer), certificate), null);
    }

    /// <summary>Computes the hash of the package file as it was before the signature was added.</summary>
    private static string ComputeHash(PackageArchive archive, ArchiveEntry entry)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        archive.AppendToHash(hash, 0, entry.LocalHeaderOffset);
        hash.AppendData(archive.CentralDirectory[..entry.RecordOffset]);

        // The end record had one entry less, and the central directory was shorter and began earlier.
        Span<byte> end = stackalloc byte[archive.EndRecord.Length];
        archive.EndRecord.CopyTo(end);
        BinaryPrimitives.WriteUInt16LittleEndian(end[8..], (ushort)(archive.Entries.Count - 1));
        BinaryPrimitives.WriteUInt16LittleEndian(end[10..], (ushort)(archive.Entries.Count - 1));
        BinaryPrimitives.WriteUInt32LittleEndian(end[12..], (uint)entry.RecordOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(end[16..], (uint)entry.LocalHeaderOffset);
        hash.AppendData(end);
        return Convert.ToBase64String(hash.GetHashAndReset());
    }

    /// <summary>Reads the hash from the signed text, such as <c>Version:1\n\n2.16.840.1.101.3.4.2.1-Hash:…\n\n</c>.</summary>
    private static string ReadHash(byte[] content)
    {
        string? hash = null;
        string[] lines = Encoding.UTF8.GetString(content).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length != 2 || lines[0] != "Version:1") throw new InvalidDataException("Its signature signs a text that this version of Melody does not know.");
        if (lines[1].StartsWith(Sha256HashLine, StringComparison.Ordinal)) hash = lines[1][Sha256HashLine.Length..];
        return hash ?? throw new InvalidDataException("Its signature signs another hash than SHA-256.");
    }

    private static bool IsRepository(SignerInfo signer)
    {
        if (FindAttribute(signer, CommitmentTypeAttribute) is not { } value) return false;
        try
        {
            AsnReader sequence = new AsnReader(value, AsnEncodingRules.DER).ReadSequence();
            return sequence.ReadObjectIdentifier() == ReceiptCommitment && !sequence.HasData;
        }
        catch (AsnContentException exception)
        {
            throw new InvalidDataException("Its signature has a damaged type.", exception);
        }
    }

    private static string? ReadText(SignerInfo signer, string oid)
    {
        if (FindAttribute(signer, oid) is not { } value) return null;
        try
        {
            var reader = new AsnReader(value, AsnEncodingRules.DER);
            string text = reader.ReadCharacterString(UniversalTagNumber.IA5String);
            reader.ThrowIfNotEmpty();
            return text;
        }
        catch (AsnContentException exception)
        {
            throw new InvalidDataException("Its signature has a damaged address of the repository.", exception);
        }
    }

    private static string[] ReadOwners(SignerInfo signer)
    {
        if (FindAttribute(signer, OwnersAttribute) is not { } value) return [];
        var owners = new List<string>();
        try
        {
            var reader = new AsnReader(value, AsnEncodingRules.DER);
            AsnReader sequence = reader.ReadSequence();
            reader.ThrowIfNotEmpty();
            while (sequence.HasData)
            {
                string owner = sequence.ReadCharacterString(UniversalTagNumber.UTF8String);
                if (owners.Count == MaxOwners) throw new InvalidDataException($"Its signature names more than {MaxOwners} owners.");
                if (ImageTrust.IsOwnerName(owner)) owners.Add(owner);
            }
        }
        catch (AsnContentException exception)
        {
            throw new InvalidDataException("Its signature has a damaged list of owners.", exception);
        }
        return [.. owners];
    }

    /// <summary>Finds a signed attribute, which has to be there at most once and with one value: two could be read in two ways.</summary>
    private static byte[]? FindAttribute(SignerInfo signer, string oid)
    {
        CryptographicAttributeObject[] attributes = [.. signer.SignedAttributes.Cast<CryptographicAttributeObject>().Where(attribute => attribute.Oid.Value == oid)];
        if (attributes.Length == 0) return null;
        if (attributes.Length > 1 || attributes[0].Values.Count != 1) throw new InvalidDataException($"Its signature has the attribute {oid} more than once.");
        return attributes[0].Values[0].RawData;
    }
}
