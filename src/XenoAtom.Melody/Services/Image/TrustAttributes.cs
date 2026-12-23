// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Services;

/// <summary>Lets a machine with this image install the packages of an owner on nuget.org, whose name is in the signature of each package. Without it, the packages of others are refused.</summary>
/// <param name="name">The name of the owner on nuget.org, such as <c>XenoAtom</c>.</param>
/// <param name="level">The highest level of a right that a package of this owner can have. The person who installs it still has to accept each right above <see cref="PermissionLevel.Normal"/>.</param>
/// <remarks>When there are several ones for the same owner, the last one counts. So an image can change the one that it extends.</remarks>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class TrustedOwnerAttribute(string name, PermissionLevel level) : Attribute
{
    /// <summary>Gets the name of the owner.</summary>
    public string Name { get; } = name;

    /// <summary>Gets the highest level of a right.</summary>
    public PermissionLevel Level { get; } = level;
}

/// <summary>Lets a machine with this image accept another image that was signed with a key. <c>melody-builder sign</c> signs one. A development image also accepts what the paired PC sends without a signature.</summary>
/// <param name="publicKey">The public key: ECDSA with the curve P-256, as a SubjectPublicKeyInfo in Base64. <c>melody-builder sign</c> shows it.</param>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class ImageKeyAttribute(string publicKey) : Attribute
{
    /// <summary>Gets the public key.</summary>
    public string PublicKey { get; } = publicKey;
}

/// <summary>
/// Lets a machine with this image accept packages that were signed with another certificate than those of nuget.org that Melody knows. It is for a new certificate of nuget.org, and for tests. Whoever has
/// its key can write any name of an owner into a package.
/// </summary>
/// <param name="sha256">The SHA-256 of the certificate, as 64 hexadecimal digits in lower case.</param>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class PackageCertificateAttribute(string sha256) : Attribute
{
    /// <summary>Gets the SHA-256 of the certificate.</summary>
    public string Sha256 { get; } = sha256;
}
