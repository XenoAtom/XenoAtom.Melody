// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.IO;
using System.Security.Cryptography;
using System.Threading.Tasks;
using XenoAtom.CommandLine;
using XenoAtom.Logging;
using XenoAtom.Melody.Builder.Image;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Builder.Tests;

[TestClass]
public sealed class ImageSignerTests
{
    private string _folder = "", _key = "";

    private string InfoPath => Path.Combine(_folder, "image.json");

    private string SignaturePath => Path.Combine(_folder, "image.sig");

    [TestInitialize]
    public void Initialize()
    {
        _folder = Directory.CreateTempSubdirectory("melody-sign-").FullName;
        _key = Path.Combine(_folder, "image.pem");
        ImageSigner.WriteUnsigned(_folder, DiskImageBuilderTests.CreateStandaloneOptions([1]).ImageInfo!);
    }

    [TestCleanup]
    public void Cleanup() => Directory.Delete(_folder, recursive: true);

    [TestMethod]
    public async Task Sign_WritesASignatureThatTheShownKeyAccepts()
    {
        string created = await RunAsync("sign", "--key", _key, "--new-key");
        Assert.IsFalse(File.Exists(SignaturePath), "Without a folder, it only shows the key.");
        if (!OperatingSystem.IsWindows()) Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_key));

        string signed = await RunAsync("sign", _folder, "--key", _key);
        string publicKey = GetShownKey(signed);
        Assert.AreEqual(publicKey, GetShownKey(created));
        Assert.Contains("quiet melody.os=auto", signed, "Whoever signs sees the command line.");
        Assert.DoesNotContain("PRIVATE", signed);

        // The content of the file is what the contract sends.
        Assert.IsTrue(ImageSignature.Verify(File.ReadAllBytes(InfoPath), File.ReadAllText(SignaturePath), [publicKey], out _));
        File.AppendAllText(InfoPath, " ");
        Assert.IsFalse(ImageSignature.Verify(File.ReadAllBytes(InfoPath), File.ReadAllText(SignaturePath), [publicKey], out _));
    }

    [TestMethod]
    public void ANewImageHasNoOldSignature()
    {
        ImageSigner.CreateKey(_key);
        using (ECDsa key = ImageSigner.LoadKey(_key, out _)) ImageSigner.Sign(_folder, key);
        Assert.IsTrue(File.Exists(SignaturePath));
        ImageSigner.WriteUnsigned(_folder, SystemImageInfo.Parse(File.ReadAllBytes(InfoPath)));
        Assert.IsFalse(File.Exists(SignaturePath));
    }

    [TestMethod]
    public void AKeyIsNeverReplaced()
    {
        ImageSigner.CreateKey(_key);
        string content = File.ReadAllText(_key);
        Assert.Contains("exists already", Assert.ThrowsExactly<IOException>(() => ImageSigner.CreateKey(_key)).Message);
        Assert.AreEqual(content, File.ReadAllText(_key));
    }

    [TestMethod]
    public void AnotherKindOfKeyIsRefused()
    {
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256), large = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using RSA rsa = RSA.Create(2048);
        var password = new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000);
        foreach (string content in new[]
                 {
                     "", "no key", "-----BEGIN PRIVATE KEY-----\nAAAA\n-----END PRIVATE KEY-----", key.ExportSubjectPublicKeyInfoPem(),
                     key.ExportEncryptedPkcs8PrivateKeyPem("secret", password), large.ExportPkcs8PrivateKeyPem(), rsa.ExportPkcs8PrivateKeyPem(),
                 })
        {
            File.WriteAllText(_key, content);
            Assert.Contains("It has to be a private key for ECDSA with the curve P-256", Assert.ThrowsExactly<InvalidDataException>(() => ImageSigner.LoadKey(_key, out _)).Message);
        }

        // The other format of OpenSSL has the same key.
        File.WriteAllText(_key, key.ExportECPrivateKeyPem());
        ImageSigner.LoadKey(_key, out string publicKey).Dispose();
        Assert.AreEqual(Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), publicKey);
    }

    [TestMethod]
    public async Task Sign_FailsWithoutAnImageOrAKey()
    {
        Assert.AreEqual(1, await Program.Main(["sign", _folder]));
        Assert.AreEqual(1, await Program.Main(["sign", _folder, "--key", _key]));
        ImageSigner.CreateKey(_key);
        Assert.AreEqual(1, await Program.Main(["sign", _folder, "--key", _key, "--new-key"]));
        Assert.AreEqual(1, await Program.Main(["sign", Path.Combine(_folder, "missing"), "--key", _key]));
        File.WriteAllText(InfoPath, "{}");
        Assert.AreEqual(1, await Program.Main(["sign", _folder, "--key", _key]));
        Assert.IsFalse(File.Exists(SignaturePath));
        Assert.AreEqual(0, await Program.Main(["sign", "--help"]));
    }

    private static async Task<string> RunAsync(params string[] arguments)
    {
        var output = new StringWriter();
        CommandApp app = Program.BuildCommandApp(LogManager.GetLogger("test"));
        Assert.AreEqual(0, await app.RunAsync(arguments, new CommandRunConfig { Out = output, Error = output }), output.ToString());
        return output.ToString();
    }

    private static string GetShownKey(string output)
    {
        const string start = "[assembly: ImageKey(\"";
        int index = output.IndexOf(start, StringComparison.Ordinal) + start.Length;
        return output[index..output.IndexOf("\")]", index, StringComparison.Ordinal)];
    }
}
