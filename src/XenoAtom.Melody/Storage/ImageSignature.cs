// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Storage;

/// <summary>
/// The signature of an image: the content of <c>image.sig</c>. It covers the exact bytes of <c>image.json</c>, which has the kernel command
/// line and the hashes of the three files, so it covers the whole image.
/// </summary>
/// <remarks>
/// It is one line of Base64 with an ECDSA signature for the curve P-256 and SHA-256, in the format of RFC 3279 (DER), as OpenSSL writes it.
/// </remarks>
public static class ImageSignature
{
    /// <summary>The name of the file beside <see cref="SystemDiskLayout.ImageInfoFileName"/>.</summary>
    public const string FileName = "image.sig";

    // Two numbers of 33 bytes, each with a header of 2, in a sequence with a header of 2.
    private const int MaxLength = 72;

    /// <summary>
    /// Signs an image.
    /// </summary>
    /// <param name="imageJson">The content of <c>image.json</c>.</param>
    /// <param name="key">The key, with its private part. Its curve is P-256.</param>
    /// <returns>The content of <c>image.sig</c>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is null.</exception>
    /// <exception cref="CryptographicException">The key has no private part.</exception>
    public static string Sign(ReadOnlySpan<byte> imageJson, ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Convert.ToBase64String(key.SignData(imageJson, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
    }

    /// <summary>
    /// Checks the signature of an image. No content of the image, the signature or the keys makes it throw.
    /// </summary>
    /// <param name="imageJson">The content of <c>image.json</c>, exactly as it was signed. Nobody should read it before this check.</param>
    /// <param name="signature">The content of <c>image.sig</c>, or <see langword="null"/> when the image has none.</param>
    /// <param name="imageKeys">The keys that the running image trusts, see <see cref="ImageTrust.ImageKeys"/>. One that is not valid is trusted for nothing.</param>
    /// <param name="problem">Why the image is not accepted, and what to do.</param>
    /// <returns>Whether one of the keys has signed the image.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="imageKeys"/> is null.</exception>
    public static bool Verify(ReadOnlySpan<byte> imageJson, [NotNullWhen(true)] string? signature, IReadOnlyList<string> imageKeys, [NotNullWhen(false)] out string? problem)
    {
        ArgumentNullException.ThrowIfNull(imageKeys);
        if (string.IsNullOrWhiteSpace(signature))
        {
            problem = $"The image is not signed. Sign its folder with 'melody-builder sign', which writes {FileName}.";
            return false;
        }

        if (imageKeys.Count == 0)
        {
            problem = "The running image trusts no key, so it accepts no signed image. The project of an image names its keys with [assembly: ImageKey(\"…\")].";
            return false;
        }

        Span<byte> content = stackalloc byte[MaxLength];
        if (!Convert.TryFromBase64String(signature, content, out int length))
        {
            problem = $"The signature of the image is damaged. Sign its folder again with 'melody-builder sign', and send {FileName} as it is.";
            return false;
        }

        foreach (string imageKey in imageKeys)
        {
            using ECDsa? key = ImageTrust.ImportImageKey(imageKey);
            if (key is null || !IsSignedWith(key, imageJson, content[..length])) continue;
            problem = null;
            return true;
        }

        problem = $"No key that the running image trusts has signed this {SystemDiskLayout.ImageInfoFileName}. Sign the folder again after each build, with the key of an [assembly: ImageKey(\"…\")] of the running image.";
        return false;
    }

    private static bool IsSignedWith(ECDsa key, ReadOnlySpan<byte> imageJson, ReadOnlySpan<byte> signature)
    {
        try
        {
            return key.VerifyData(imageJson, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
