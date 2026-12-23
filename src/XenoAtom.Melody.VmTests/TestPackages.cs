// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Buffers.Binary;
using System.Formats.Asn1;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// Makes packages of services for the boot tests, as <c>dotnet pack</c> and nuget.org make them, from the output of a build. The signature comes from a certificate of the tests, which only
/// <c>XenoAtom.Melody.TestImage</c> trusts, besides the one of nuget.org.
/// </summary>
internal static class TestPackages
{
    /// <summary>The owner on the test repository that the test image trusts, with <see cref="PermissionLevel.Sensitive"/>.</summary>
    public const string TrustedOwner = "melody-tests";

    private const string Repository = "https://api.nuget.org/v3/index.json", SignatureFile = ".signature.p7s";
    private const string Receipt = "1.2.840.113549.1.9.16.6.2";
    private static readonly uint[] s_crcTable = CreateCrcTable();

    // A key of the tests, which signs nothing else. XenoAtom.Melody.TestImage has the SHA-256 of its certificate in [PackageCertificate].
    private static readonly Lazy<X509Certificate2> s_certificate = new(static () =>
    {
        string pem = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "TestRepository.pem"));
        using X509Certificate2 certificate = X509Certificate2.CreateFromPem(pem, pem);

        // A key that only lives in memory cannot sign on Windows.
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
    });

    /// <summary>Gets the framework of the machine, which a package leaves out, as the Melody SDK does.</summary>
    public static async Task<ModuleFramework> GetFrameworkAsync(MelodyDevice device)
    {
        var info = await device.Open<Contracts.IDevlink>().GetDeviceAsync();
        return new ModuleFramework(info.Framework, info.FrameworkVersion, info.Assemblies.ToDictionary(static assembly => assembly.File, static assembly => assembly.Sha256, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Writes the package of a service into the folder of the test.</summary>
    /// <param name="folder">The output of the build, with its <c>service.json</c>.</param>
    /// <param name="version">The version of the package and of the service.</param>
    /// <param name="framework">The framework of the machine.</param>
    /// <param name="change">Changes the manifest, for a package that asks for more, or <see langword="null"/>.</param>
    /// <param name="owners">The owners that the test repository names in its signature, or <see langword="null"/> for a package without a signature.</param>
    /// <returns>The path of the <c>.nupkg</c>.</returns>
    public static string Create(string folder, string version, ModuleFramework framework, Func<ServiceManifest, ServiceManifest>? change = null, string[]? owners = null)
    {
        ServiceManifest manifest = ServiceManifest.Parse(File.ReadAllBytes(Path.Combine(folder, ServiceManifest.FileName))) with { Version = version };
        if (change is not null) manifest = change(manifest);
        string id = string.Join('.', manifest.Id.Split('.').Select(static part => char.ToUpperInvariant(part[0]) + part[1..]));
        List<ModuleFile> files = ModuleFiles.Read(folder, manifest.Entry, framework, new ModuleReadOptions { RollForward = "LatestMajor", ReplacesFramework = true });

        byte[] package;
        using (var stream = new MemoryStream())
        {
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                Add(zip, "_rels/.rels", "<?xml version=\"1.0\" encoding=\"utf-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\" />");
                Add(zip, $"{id}.nuspec", $"""
                    <?xml version="1.0" encoding="utf-8"?>
                    <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">
                      <metadata>
                        <id>{id}</id>
                        <version>{version}</version>
                        <authors>Melody tests</authors>
                        <description>A service of the boot tests.</description>
                        <packageTypes><packageType name="MelodyService" /></packageTypes>
                      </metadata>
                    </package>
                    """);
                Add(zip, $"melody/{ServiceManifest.FileName}", manifest.ToJson());
                foreach (ModuleFile file in files.Where(static file => file.Path != ServiceManifest.FileName)) Add(zip, $"melody/app/{file.Path}", file.Content);
                Add(zip, "[Content_Types].xml", "<?xml version=\"1.0\" encoding=\"utf-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\" />");
            }
            package = stream.ToArray();
        }
        if (owners is not null) package = Sign(package, owners);

        string path = Path.Combine(VmTestFolder.Current.NewFolder("package"), $"{id}.{version}.nupkg");
        File.WriteAllBytes(path, package);
        return path;
    }

    private static void Add(ZipArchive zip, string name, string content) => Add(zip, name, Encoding.UTF8.GetBytes(content));

    private static void Add(ZipArchive zip, string name, byte[] content)
    {
        using Stream entry = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        entry.Write(content);
    }

    /// <summary>Adds the signature of a repository, as nuget.org adds it to each package.</summary>
    private static byte[] Sign(byte[] package, string[] owners)
    {
        string text = $"Version:1\n\n2.16.840.1.101.3.4.2.1-Hash:{Convert.ToBase64String(SHA256.HashData(package))}\n\n";
        var cms = new SignedCms(new ContentInfo(Encoding.UTF8.GetBytes(text)), detached: false);
        var signer = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, s_certificate.Value) { DigestAlgorithm = new Oid("2.16.840.1.101.3.4.2.1"), IncludeOption = X509IncludeOption.EndCertOnly };
        signer.SignedAttributes.Add(new AsnEncodedData("1.2.840.113549.1.9.16.2.16", Encode(writer =>
        {
            using (writer.PushSequence()) writer.WriteObjectIdentifier(Receipt);
        })));
        signer.SignedAttributes.Add(new AsnEncodedData("1.3.6.1.4.1.311.84.2.1.1.1", Encode(writer => writer.WriteCharacterString(UniversalTagNumber.IA5String, Repository))));
        signer.SignedAttributes.Add(new AsnEncodedData("1.3.6.1.4.1.311.84.2.1.1.2", Encode(writer =>
        {
            using (writer.PushSequence())
            {
                foreach (string owner in owners) writer.WriteCharacterString(UniversalTagNumber.UTF8String, owner);
            }
        })));
        cms.ComputeSignature(signer, silent: true);
        return Append(package, cms.Encode());
    }

    /// <summary>Adds the entry of the signature to a zip file without a comment, last and not compressed, as NuGet does it.</summary>
    private static byte[] Append(byte[] package, byte[] signature)
    {
        int end = package.Length - 22;
        int count = BinaryPrimitives.ReadUInt16LittleEndian(package.AsSpan(end + 10));
        int size = BinaryPrimitives.ReadInt32LittleEndian(package.AsSpan(end + 12)), offset = BinaryPrimitives.ReadInt32LittleEndian(package.AsSpan(end + 16));
        byte[] name = Encoding.ASCII.GetBytes(SignatureFile);
        uint crc = Crc32(signature);

        using var file = new MemoryStream();
        file.Write(package, 0, offset);
        Write(file, 0x04034b50u, (ushort)20, (ushort)0, (ushort)0, (ushort)0, (ushort)0, crc, (uint)signature.Length, (uint)signature.Length, (ushort)name.Length, (ushort)0);
        file.Write(name);
        file.Write(signature);
        long directory = file.Position;
        file.Write(package, offset, size);
        Write(file, 0x02014b50u, (ushort)20, (ushort)20, (ushort)0, (ushort)0, (ushort)0, (ushort)0, crc, (uint)signature.Length, (uint)signature.Length, (ushort)name.Length, (ushort)0, (ushort)0,
            (ushort)0, (ushort)0, 0u, (uint)offset);
        file.Write(name);
        Write(file, 0x06054b50u, (ushort)0, (ushort)0, (ushort)(count + 1), (ushort)(count + 1), (uint)(file.Position - directory), (uint)directory, (ushort)0);
        return file.ToArray();
    }

    private static void Write(Stream stream, params object[] values)
    {
        Span<byte> buffer = stackalloc byte[4];
        foreach (object value in values)
        {
            switch (value)
            {
                case ushort number: BinaryPrimitives.WriteUInt16LittleEndian(buffer, number); stream.Write(buffer[..2]); break;
                case uint number: BinaryPrimitives.WriteUInt32LittleEndian(buffer, number); stream.Write(buffer); break;
                default: throw new ArgumentException($"{value.GetType()} is not a field of a zip file.", nameof(values));
            }
        }
    }

    private static byte[] Encode(Action<AsnWriter> write)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        write(writer);
        return writer.Encode();
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte value in data) crc = s_crcTable[(crc ^ value) & 0xFF] ^ (crc >> 8);
        return ~crc;
    }

    private static uint[] CreateCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? 0xEDB88320 ^ (value >> 1) : value >> 1;
            table[i] = value;
        }
        return table;
    }
}
