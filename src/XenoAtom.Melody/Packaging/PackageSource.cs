// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Packaging;

/// <summary>Where an installed package comes from: the paired PC, or an owner on nuget.org whose name is in the signature of the package.</summary>
public static class PackageSource
{
    /// <summary>The paired PC, which only a development image trusts.</summary>
    public const string Pc = "pc";

    private const string NuGetPrefix = "nuget.org/";

    /// <summary>Gets the source for the packages of an owner on nuget.org.</summary>
    /// <param name="owner">The name of the owner.</param>
    /// <returns>A text such as <c>nuget.org/XenoAtom</c>.</returns>
    public static string FromOwner(string owner) => NuGetPrefix + owner;

    /// <summary>Gets how much an image trusts a source.</summary>
    /// <param name="source">The source.</param>
    /// <param name="trust">Whom the image trusts.</param>
    /// <param name="isDevelopment">Whether it is a development image.</param>
    /// <returns>The highest level of a right that a package from there can have, or <see langword="null"/> when no package from there can run.</returns>
    public static PermissionLevel? GetLevel(string source, ImageTrust trust, bool isDevelopment)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(trust);
        if (source == Pc) return isDevelopment ? PermissionLevel.Development : null;
        return source.StartsWith(NuGetPrefix, StringComparison.Ordinal) ? trust.FindOwner(source[NuGetPrefix.Length..])?.Level : null;
    }

    /// <summary>Gets whether a text can be a source.</summary>
    internal static bool IsValid(string? source) => source == Pc || (source is not null && source.StartsWith(NuGetPrefix, StringComparison.Ordinal) && ImageTrust.IsOwnerName(source[NuGetPrefix.Length..]));
}
