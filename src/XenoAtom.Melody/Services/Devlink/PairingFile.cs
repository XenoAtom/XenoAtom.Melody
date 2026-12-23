// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Services.Devlink;

/// <summary>
/// What a machine knows about the one PC that can reach it: <c>pairing.json</c>. The PC writes it. A virtual machine gets it from QEMU, and a real one from the stick that it starts from. It has the
/// private key of the machine, so only root can read it there, and only its user on the PC.
/// </summary>
public sealed record PairingFile
{
    /// <summary>The name of the file.</summary>
    public const string FileName = "pairing.json";

    /// <summary>The format that this version of Melody reads and writes.</summary>
    public const int KnownFormat = 1;

    /// <summary>The name under which QEMU passes the file to a virtual machine, with its option <c>-fw_cfg</c>.</summary>
    public const string FirmwareName = "opt/org.xenoatom.melody/pairing";

    /// <summary>Where a virtual machine finds the file, as soon as the driver <c>qemu_fw_cfg</c> is loaded.</summary>
    public const string FirmwarePath = $"/sys/firmware/qemu_fw_cfg/by_name/{FirmwareName}/raw";

    /// <summary>Where a real machine has the file.</summary>
    public const string InstalledPath = $"/melody/{FileName}";

    /// <summary>The name of the descriptor of a service with <see cref="KernelRight.ReadPairing"/>.</summary>
    public const string DescriptorName = "pairing";

    /// <summary>More than a file can have. Whoever reads one stops there.</summary>
    public const int MaxLength = 16 * 1024;

    private const int MaxNameLength = 64;

    /// <summary>Gets the format of the file.</summary>
    public int Format { get; init; } = KnownFormat;

    /// <summary>Gets the name of the machine, such as <c>melody-vm</c>.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the private key of the machine, as PKCS #8.</summary>
    public required byte[] MachineKey { get; init; }

    /// <summary>Gets the <see cref="PublicKeyHash"/> of the PC.</summary>
    public required string PcKey { get; init; }

    /// <summary>Pairs a machine with a PC. The machine gets a new key.</summary>
    /// <param name="name">The name of the machine: letters from a to z, digits and hyphens.</param>
    /// <param name="pcKey">The <see cref="PublicKeyHash"/> of the PC.</param>
    /// <returns>The file for the machine.</returns>
    /// <exception cref="ArgumentException">A value is not possible.</exception>
    public static PairingFile Create(string name, string pcKey)
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var file = new PairingFile { Name = name, MachineKey = key.ExportPkcs8PrivateKey(), PcKey = pcKey };
        return file.FindProblem() is { } problem ? throw new ArgumentException(problem) : file;
    }

    /// <summary>Reads a <c>pairing.json</c>.</summary>
    /// <param name="json">The content of the file.</param>
    /// <returns>The file. All its values are possible.</returns>
    /// <exception cref="InvalidDataException">The file cannot be used. The message tells why, and never has a part of the key.</exception>
    public static PairingFile Parse(ReadOnlySpan<byte> json)
    {
        PairingFile? file;
        try
        {
            file = JsonSerializer.Deserialize(json, PairingJson.Default.PairingFile);
        }
        catch (JsonException exception)
        {
            // Not the message of the exception: it can quote the file.
            throw new InvalidDataException($"{FileName} cannot be read: it is wrong at line {exception.LineNumber + 1}, position {exception.BytePositionInLine + 1}.");
        }
        if (file is null) throw new InvalidDataException($"{FileName} is empty.");
        if (file.Format != KnownFormat) throw new InvalidDataException($"{FileName} has the format {file.Format}. This version of Melody reads the format {KnownFormat}.");
        if (file.FindProblem() is { } problem) throw new InvalidDataException($"{FileName} is not valid: {problem}");
        return file;
    }

    /// <summary>Gets the content of the file.</summary>
    /// <returns>JSON as UTF-8.</returns>
    public byte[] ToJson() => JsonSerializer.SerializeToUtf8Bytes(this, PairingJson.Default.PairingFile);

    /// <summary>Gets the <see cref="PublicKeyHash"/> of the machine, by which the PC knows it.</summary>
    /// <returns>64 hexadecimal digits.</returns>
    public string GetMachineKeyHash()
    {
        using ECDsa key = ImportKey();
        return PublicKeyHash.Compute(key);
    }

    /// <summary>Creates the certificate that the machine shows. Only its key matters.</summary>
    /// <returns>A certificate with its private key.</returns>
    public X509Certificate2 CreateCertificate()
    {
        using ECDsa key = ImportKey();
        return CreateCertificate(Name, key);
    }

    /// <summary>Creates a certificate that says nothing but a key.</summary>
    /// <param name="name">A name for people who look at it.</param>
    /// <param name="key">The key, with its private part.</param>
    /// <returns>A certificate with its private key, which can be exported.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    public static X509Certificate2 CreateCertificate(string name, ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var subject = new X500DistinguishedNameBuilder();
        subject.AddCommonName(name);
        // The dates mean nothing. They are far apart so that no other tool complains.
        X509Certificate2 certificate = new CertificateRequest(subject.Build(), key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero), new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero));
        if (!OperatingSystem.IsWindows()) return certificate;

        // TLS on Windows does not work with a key that exists only in memory.
        using (certificate) return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), password: null, X509KeyStorageFlags.Exportable);
    }

    /// <summary>Does not print the key.</summary>
    /// <returns>The name of the machine.</returns>
    public override string ToString() => $"{FileName} of {Name}";

    /// <summary>Gets the name of the host of a machine in its network. It has a part of the key, so two machines with the same name do not have the same one.</summary>
    /// <param name="machineKey">The <see cref="PublicKeyHash"/> of the machine.</param>
    /// <returns>A name such as <c>melody-1a2b3c4d.local</c>.</returns>
    /// <exception cref="ArgumentException"><paramref name="machineKey"/> is not a <see cref="PublicKeyHash"/>.</exception>
    public static string GetHostName(string machineKey) =>
        PublicKeyHash.IsValid(machineKey) ? $"melody-{machineKey[..8]}.local" : throw new ArgumentException("The key of the machine is not a SHA-256.", nameof(machineKey));

    /// <summary>Gets whether a text can be the name of a machine. It is also the name of a file on the PC.</summary>
    /// <param name="name">The text.</param>
    /// <returns>Whether it has only letters from a to z, digits and hyphens, and starts with a letter.</returns>
    public static bool IsValidName(string? name) =>
        name is { Length: > 0 and <= MaxNameLength } && char.IsAsciiLetterLower(name[0]) && name.All(static character => char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '-');

    private string? FindProblem()
    {
        if (!IsValidName(Name)) return $"'{Name}' is not the name of a machine. It has only letters from a to z, digits and hyphens, starts with a letter, and has at most {MaxNameLength} characters.";
        if (!PublicKeyHash.IsValid(PcKey)) return "The key of the PC is not a SHA-256 of 64 hexadecimal digits.";
        try
        {
            using ECDsa key = ImportKey();
        }
        catch (CryptographicException)
        {
            return "The key of the machine cannot be read. It has to be a private key for ECDSA, as PKCS #8.";
        }
        return null;
    }

    private ECDsa ImportKey()
    {
        ECDsa key = ECDsa.Create();
        try
        {
            key.ImportPkcs8PrivateKey(MachineKey, out _);
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }
}

/// <summary>The types of <c>pairing.json</c>. A member that is not known is an error: an older machine must not ignore a restriction that it does not know.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(PairingFile))]
internal sealed partial class PairingJson : JsonSerializerContext;
