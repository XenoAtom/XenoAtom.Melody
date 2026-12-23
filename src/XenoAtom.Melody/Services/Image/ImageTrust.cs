// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;

namespace XenoAtom.Melody.Services;

/// <summary>From whom the machine accepts packages and images. The image declares it with <see cref="TrustedOwnerAttribute"/>, <see cref="PackageCertificateAttribute"/> and <see cref="ImageKeyAttribute"/>.</summary>
public sealed record ImageTrust : ICanBeEmpty
{
    /// <summary>The length of the longest name that an owner has on nuget.org.</summary>
    private const int MaxOwnerLength = 64;

    /// <summary>The identifier of the curve P-256.</summary>
    private const string ImageKeyCurve = "1.2.840.10045.3.1.7";

    /// <summary>Gets the owners on nuget.org whose packages can be installed.</summary>
    public TrustedOwner[] Owners { get; init => field = value ?? []; } = [];

    /// <summary>Gets the SHA-256 of the certificates that can sign a package besides those of nuget.org that Melody knows.</summary>
    public string[] Certificates { get; init => field = value ?? []; } = [];

    /// <summary>Gets the public keys that can sign an image.</summary>
    public string[] ImageKeys { get; init => field = value ?? []; } = [];

    bool ICanBeEmpty.IsEmpty => Owners.Length == 0 && Certificates.Length == 0 && ImageKeys.Length == 0;

    /// <summary>Finds an owner. Names of nuget.org do not differ in case only.</summary>
    /// <param name="name">The name.</param>
    /// <returns>The owner, or <see langword="null"/> when the image does not trust them.</returns>
    public TrustedOwner? FindOwner(string name) => Array.Find(Owners, owner => string.Equals(owner.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Adds what an image trusts that extends this one.</summary>
    internal ImageTrust Add(ImageTrust extension) => new()
    {
        Owners = [.. Owners, .. extension.Owners],
        Certificates = [.. Certificates, .. extension.Certificates],
        ImageKeys = [.. ImageKeys, .. extension.ImageKeys],
    };

    /// <summary>Leaves each entry only once. The last one for an owner counts.</summary>
    internal ImageTrust Normalize() => new()
    {
        Owners = [.. Owners.Reverse().DistinctBy(static owner => owner.Name, StringComparer.OrdinalIgnoreCase).OrderBy(static owner => owner.Name, StringComparer.OrdinalIgnoreCase)],
        Certificates = [.. Certificates.Distinct().Order(StringComparer.Ordinal)],
        ImageKeys = [.. ImageKeys.Distinct().Order(StringComparer.Ordinal)],
    };

    /// <summary>Finds the first value that is not possible.</summary>
    internal string? FindProblem()
    {
        foreach (TrustedOwner? owner in Owners)
        {
            if (!IsOwnerName(owner?.Name)) return $"The trusted owner '{owner?.Name}' is not a name on nuget.org.";
            if (owner!.Level is not (PermissionLevel.Normal or PermissionLevel.Sensitive or PermissionLevel.Restricted))
                return $"The owner {owner.Name} is trusted with the level {owner.Level}. It has to be {PermissionLevel.Normal}, {PermissionLevel.Sensitive} or {PermissionLevel.Restricted}.";
        }
        if (Array.Find(Certificates, static certificate => !FileHash.IsValid(certificate)) is { } certificate) return $"The package certificate '{certificate}' is not a SHA-256: 64 hexadecimal digits in lower case.";
        foreach (string? key in ImageKeys)
        {
            if (!IsImageKey(key)) return $"The image key '{key}' is not a public key for ECDSA with the curve P-256, as a SubjectPublicKeyInfo in Base64. 'melody-builder sign' shows the right one.";
        }
        return null;
    }

    /// <summary>Checks the name of an owner on nuget.org. The name is also a part of the source of an installed package, so it has no slash.</summary>
    internal static bool IsOwnerName(string? name) =>
        name is { Length: > 0 and <= MaxOwnerLength } && name.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') && char.IsAsciiLetterOrDigit(name[0]);

    /// <summary>Reads a public key that can sign an image.</summary>
    /// <param name="key">The key, as in <see cref="ImageKeyAttribute"/>.</param>
    /// <returns>The key, or <see langword="null"/> when it is not valid.</returns>
    internal static ECDsa? ImportImageKey(string? key)
    {
        ECDsa ecdsa = ECDsa.Create();
        try
        {
            byte[] content = Convert.FromBase64String(key ?? string.Empty);
            ecdsa.ImportSubjectPublicKeyInfo(content, out int read);
            if (read == content.Length && ecdsa.ExportParameters(includePrivateParameters: false).Curve.Oid is { } curve && (curve.Value == ImageKeyCurve || curve.FriendlyName is "nistP256" or "ECDSA_P256"))
                return ecdsa;
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException or PlatformNotSupportedException)
        {
            // Not Base64, not a key, or a curve that the system does not know
        }
        ecdsa.Dispose();
        return null;
    }

    private static bool IsImageKey(string? key)
    {
        using ECDsa? ecdsa = ImportImageKey(key);
        return ecdsa is not null;
    }
}

/// <summary>An owner on nuget.org whose packages the machine can install.</summary>
/// <param name="Name">The name.</param>
/// <param name="Level">The highest level of a right that a package of this owner can have.</param>
public sealed record TrustedOwner(string Name, PermissionLevel Level);
