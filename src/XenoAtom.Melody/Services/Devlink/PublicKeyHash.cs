// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace XenoAtom.Melody.Services.Devlink;

/// <summary>
/// The name of a public key: the SHA-256 of its <c>SubjectPublicKeyInfo</c>, as 64 hexadecimal digits. The machine and the PC know each other only by it. Names, dates and authorities of a
/// certificate do not matter, because the clock of a new machine can be wrong.
/// </summary>
public static class PublicKeyHash
{
    /// <summary>Gets the name of the key of a certificate.</summary>
    /// <param name="certificate">The certificate.</param>
    /// <returns>64 hexadecimal digits in lower case.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="certificate"/> is <see langword="null"/>.</exception>
    public static string Compute(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        return Convert.ToHexStringLower(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));
    }

    /// <summary>Gets the name of a key.</summary>
    /// <param name="key">The key, with or without its private part.</param>
    /// <returns>64 hexadecimal digits in lower case.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="key"/> is <see langword="null"/>.</exception>
    public static string Compute(AsymmetricAlgorithm key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo()));
    }

    /// <summary>Checks the certificate that the other side has shown. Its private key is proven by TLS.</summary>
    /// <param name="certificate">The certificate, or <see langword="null"/> when the other side has none.</param>
    /// <param name="expected">The name of the only key that is accepted.</param>
    /// <returns>Whether it is the expected key.</returns>
    /// <exception cref="ArgumentException"><paramref name="expected"/> is not the name of a key.</exception>
    public static bool Matches(X509Certificate? certificate, string expected)
    {
        if (!IsValid(expected)) throw new ArgumentException($"'{expected}' is not the SHA-256 of a public key.", nameof(expected));
        try
        {
            return certificate is X509Certificate2 known && Compute(known) == expected;
        }
        catch (CryptographicException)
        {
            return false; // A certificate with a key that cannot be read.
        }
    }

    /// <summary>Gets whether a text is the name of a key.</summary>
    /// <param name="hash">The text.</param>
    /// <returns>Whether it has 64 hexadecimal digits in lower case.</returns>
    public static bool IsValid(string? hash) => hash?.Length == SHA256.HashSizeInBytes * 2 && hash.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0;
}
