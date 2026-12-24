// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.Remote;

/// <summary>The key of this PC. A machine that is paired with it lets this PC in, and nobody else.</summary>
public sealed class PcKey : IDisposable
{
    /// <summary>The name of its file.</summary>
    public const string FileName = "pc-key.pfx";

    private PcKey(X509Certificate2 certificate)
    {
        Certificate = certificate;
        Hash = PublicKeyHash.Compute(certificate);
    }

    /// <summary>Gets the certificate that this PC shows, with its private key.</summary>
    public X509Certificate2 Certificate { get; }

    /// <summary>Gets the <see cref="PublicKeyHash"/>, by which a machine knows this PC.</summary>
    public string Hash { get; }

    /// <summary>Reads the key of the user, and creates it at the first use. The file has no password: it is protected as the keys of SSH are, by the rights that only its user has.</summary>
    /// <param name="folder">Where it is, or <see langword="null"/> for <see cref="MelodyHome.Folder"/>.</param>
    /// <returns>The key.</returns>
    /// <exception cref="MelodyDeviceException">The file is there and cannot be used.</exception>
    public static PcKey LoadOrCreate(string? folder = null)
    {
        string path = Path.Combine(folder ?? MelodyHome.Folder, FileName);
        try
        {
            if (!File.Exists(path))
            {
                using IDisposable @lock = MelodyHome.Lock(Path.GetDirectoryName(path)!);
                if (!File.Exists(path)) // Another program can have created it at the same moment.
                {
                    using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    using X509Certificate2 certificate = PairingFile.CreateCertificate(Environment.MachineName, key);
                    MelodyHome.WritePrivateFile(path, certificate.Export(X509ContentType.Pkcs12));
                }
            }
            return new PcKey(Load(MelodyHome.ReadPrivateFile(path)));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            throw new MelodyDeviceException($"The key of this PC cannot be used: {path}. {exception.Message}",
                "Repair the access to the file. If it is damaged, delete it: Melody creates another one, and each machine has to be paired again. A virtual machine is, when it starts the next time.", exception);
        }
    }

    private static X509Certificate2 Load(byte[] file) =>
        (OperatingSystem.IsMacOSVersionAtLeast(15) ? MacOSKeyFile.TryLoad(file) : null) ?? X509CertificateLoader.LoadPkcs12(file, password: null);

    /// <summary>Forgets the key. The file stays.</summary>
    public void Dispose() => Certificate.Dispose();
}
