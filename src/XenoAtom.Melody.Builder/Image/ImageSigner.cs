// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using XenoAtom.Melody.Builder.Dev;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Builder.Image;

/// <summary>
/// Signs the images of the builder, with a key for ECDSA with the curve P-256 in a PEM file.
/// </summary>
internal static class ImageSigner
{
    private const string KeyHelp = "It has to be a private key for ECDSA with the curve P-256, as PEM and without a password. --new-key creates one.";

    /// <summary>
    /// Creates a key. Only the current user can read the file on Linux and macOS. On Windows, the folder decides.
    /// </summary>
    /// <param name="keyPath">The new file.</param>
    /// <exception cref="IOException">The file exists, or cannot be written.</exception>
    public static void CreateKey(string keyPath)
    {
        if (File.Exists(keyPath)) throw new IOException($"The key '{keyPath}' exists already, and a key is never replaced. Leave out --new-key to use it.");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var writer = new StreamWriter(keyPath, options);
        writer.WriteLine(key.ExportPkcs8PrivateKeyPem());
    }

    /// <summary>
    /// Reads a key.
    /// </summary>
    /// <param name="keyPath">The PEM file.</param>
    /// <param name="publicKey">Its public part, as <see cref="ImageKeyAttribute"/> has it.</param>
    /// <returns>The key, with its private part.</returns>
    /// <exception cref="InvalidDataException">The file has no key that can sign an image.</exception>
    /// <exception cref="IOException">The file cannot be read.</exception>
    public static ECDsa LoadKey(string keyPath, out string publicKey)
    {
        if (!File.Exists(keyPath)) throw new FileNotFoundException($"There is no key '{keyPath}'. --new-key creates it.", keyPath);
        var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(File.ReadAllText(keyPath));
            _ = key.ExportParameters(includePrivateParameters: true); // Fails for a public key
            publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
            using ECDsa? imageKey = ImageTrust.ImportImageKey(publicKey);
            if (imageKey is null) throw new InvalidDataException($"The key '{keyPath}' has another curve. {KeyHelp}");
            return key;
        }
        catch (Exception exception) when (exception is ArgumentException or CryptographicException or PlatformNotSupportedException)
        {
            key.Dispose();
            throw new InvalidDataException($"The key '{keyPath}' cannot be used. {KeyHelp}", exception);
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Writes <see cref="ImageSignature.FileName"/> beside the <see cref="SystemDiskLayout.ImageInfoFileName"/> of an image.
    /// </summary>
    /// <param name="folder">The output folder of the builder.</param>
    /// <param name="key">The key.</param>
    /// <returns>What was signed.</returns>
    /// <exception cref="InvalidDataException">The description of the image is not valid, so no machine would accept it.</exception>
    /// <exception cref="IOException">The description is missing, or the signature cannot be written.</exception>
    public static SystemImageInfo Sign(string folder, ECDsa key)
    {
        var infoPath = Path.Combine(folder, SystemDiskLayout.ImageInfoFileName);
        if (!File.Exists(infoPath)) throw new FileNotFoundException($"There is no '{infoPath}'. Name the output folder of 'melody-builder dev --no-run' or 'melody-builder usb'.", infoPath);
        var content = File.ReadAllBytes(infoPath);
        var info = SystemImageInfo.Parse(content);
        MelodyDevOrchestrator.WriteFileAtomic(Path.Combine(folder, ImageSignature.FileName), Encoding.ASCII.GetBytes(ImageSignature.Sign(content, key)));
        return info;
    }

    /// <summary>
    /// Writes the description of a new image. A signature of the one before is deleted, because it does not fit any more.
    /// </summary>
    /// <param name="folder">The output folder of the builder.</param>
    /// <param name="info">The description.</param>
    public static void WriteUnsigned(string folder, SystemImageInfo info)
    {
        File.Delete(Path.Combine(folder, ImageSignature.FileName));
        MelodyDevOrchestrator.WriteFileAtomic(Path.Combine(folder, SystemDiskLayout.ImageInfoFileName), info.ToJson());
    }
}
