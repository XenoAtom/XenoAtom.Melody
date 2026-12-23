// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace XenoAtom.Melody.UpdateService.Tests;

/// <summary>Signs packages as nuget.org does, with a certificate of its own, so that the tests need neither nuget.org nor its keys.</summary>
internal static class TestNuGetSigner
{
    private const string Receipt = "1.2.840.113549.1.9.16.6.2", Origin = "1.2.840.113549.1.9.16.6.1";

    public static X509Certificate2 Certificate { get; } = Create("CN=Melody Test Repository");

    public static X509Certificate2 Author { get; } = Create("CN=Melody Test Author");

    public static string CertificateSha256 { get; } = Convert.ToHexStringLower(SHA256.HashData(Certificate.RawData));

    /// <summary>Adds the signature of a repository to a package file.</summary>
    /// <param name="package">The package without a signature.</param>
    /// <param name="owners">The owners that the repository names.</param>
    /// <param name="repository">The address of the repository.</param>
    /// <param name="byAuthor">Whether the author signs, and the repository countersigns.</param>
    /// <param name="certificate">The certificate of the repository.</param>
    /// <returns>The signed package.</returns>
    public static byte[] Sign(byte[] package, string[] owners, string repository = NuGetSignature.Repository, bool byAuthor = false, X509Certificate2? certificate = null)
    {
        string text = $"Version:1\n\n2.16.840.1.101.3.4.2.1-Hash:{Convert.ToBase64String(SHA256.HashData(package))}\n\n";
        var cms = new SignedCms(new ContentInfo(Encoding.UTF8.GetBytes(text)), detached: false);
        CmsSigner repositorySigner = CreateSigner(certificate ?? Certificate, Receipt);
        repositorySigner.SignedAttributes.Add(new AsnEncodedData("1.3.6.1.4.1.311.84.2.1.1.1", Encode(writer => writer.WriteCharacterString(UniversalTagNumber.IA5String, repository))));
        repositorySigner.SignedAttributes.Add(new AsnEncodedData("1.3.6.1.4.1.311.84.2.1.1.2", Encode(writer =>
        {
            using (writer.PushSequence())
            {
                foreach (string owner in owners) writer.WriteCharacterString(UniversalTagNumber.UTF8String, owner);
            }
        })));
        if (byAuthor)
        {
            cms.ComputeSignature(CreateSigner(Author, Origin), silent: true);
            cms.SignerInfos[0].ComputeCounterSignature(repositorySigner);
        }
        else
        {
            cms.ComputeSignature(repositorySigner, silent: true);
        }
        return Append(package, cms.Encode());
    }

    /// <summary>Adds the entry <c>.signature.p7s</c> to a zip file without a comment, last and not compressed, as NuGet does it.</summary>
    public static byte[] Append(byte[] package, byte[] signature)
    {
        int end = package.Length - 22;
        int count = BinaryPrimitives.ReadUInt16LittleEndian(package.AsSpan(end + 10));
        int size = BinaryPrimitives.ReadInt32LittleEndian(package.AsSpan(end + 12)), offset = BinaryPrimitives.ReadInt32LittleEndian(package.AsSpan(end + 16));
        byte[] name = Encoding.ASCII.GetBytes(NuGetSignature.FileName);
        uint crc = TestZip.Crc32(signature);

        using var file = new MemoryStream();
        file.Write(package, 0, offset);
        TestZip.Write(file, 0x04034b50u, (ushort)20, (ushort)0, (ushort)0, (ushort)0, (ushort)0, crc, (uint)signature.Length, (uint)signature.Length, (ushort)name.Length, (ushort)0);
        file.Write(name);
        file.Write(signature);
        long directory = file.Position;
        file.Write(package, offset, size);
        TestZip.Write(file, 0x02014b50u, (ushort)20, (ushort)20, (ushort)0, (ushort)0, (ushort)0, (ushort)0, crc, (uint)signature.Length, (uint)signature.Length, (ushort)name.Length, (ushort)0, (ushort)0,
            (ushort)0, (ushort)0, 0u, (uint)offset);
        file.Write(name);
        TestZip.Write(file, 0x06054b50u, (ushort)0, (ushort)0, (ushort)(count + 1), (ushort)(count + 1), (uint)(file.Position - directory), (uint)directory, (ushort)0);
        return file.ToArray();
    }

    private static CmsSigner CreateSigner(X509Certificate2 certificate, string commitment)
    {
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, certificate) { DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"), IncludeOption = X509IncludeOption.EndCertOnly };
        signer.SignedAttributes.Add(new AsnEncodedData("1.2.840.113549.1.9.16.2.16", Encode(writer =>
        {
            using (writer.PushSequence()) writer.WriteObjectIdentifier(commitment);
        })));
        return signer;
    }

    private static byte[] Encode(Action<AsnWriter> write)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        write(writer);
        return writer.Encode();
    }

    private static X509Certificate2 Create(string subject)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));

        // A key that only lives in memory cannot sign on Windows.
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    }
}
