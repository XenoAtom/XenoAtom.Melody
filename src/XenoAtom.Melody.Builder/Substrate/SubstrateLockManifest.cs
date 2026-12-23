// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Builder.Substrate;

/// <summary>
/// Root schema for <c>substrate.lock.json</c> pinning all prebuilt native substrate,
/// .NET SDK, and cross-build toolchain artifacts for Melody OS image builds.
/// </summary>
public sealed class SubstrateLockManifest
{
    /// <summary>
    /// Gets or sets the schema version. Currently <c>1</c>.
    /// </summary>
    public int SchemaVersion { get; set; } = 1;

    /// <summary>
    /// Gets or sets the UTC timestamp when this lockfile was last updated.
    /// </summary>
    public DateTimeOffset UpdatedUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>
    /// Gets or sets a human-readable description of the locked substrate snapshot.
    /// </summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the locked Alpine Linux feed and package specification.
    /// </summary>
    public AlpineSubstrateLock Alpine { get; set; } = new();

    /// <summary>
    /// Gets or sets the locked official Microsoft .NET Linux SDK tarballs keyed by RID
    /// (for example <c>linux-musl-x64</c> and <c>linux-musl-arm64</c>).
    /// </summary>
    public Dictionary<string, LockedArtifact> DotNetSdk { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets or sets the locked official Zig cross-compiler archives keyed by host RID
    /// (for example <c>win-x64</c>, <c>linux-x64</c>, <c>linux-arm64</c>, <c>osx-arm64</c>).
    /// </summary>
    public Dictionary<string, LockedArtifact> ZigToolchain { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Locked Alpine Linux release configuration and per-architecture package sets.
/// </summary>
public sealed class AlpineSubstrateLock
{
    /// <summary>
    /// Gets or sets the Alpine Linux release branch (for example <c>v3.25</c>).
    /// </summary>
    public string Release { get; set; } = "v3.25";

    /// <summary>
    /// Gets or sets the HTTPS base mirror URL (for example <c>https://dl-cdn.alpinelinux.org/alpine/v3.25</c>).
    /// </summary>
    public string MirrorBaseUrl { get; set; } = "https://dl-cdn.alpinelinux.org/alpine/v3.25";

    /// <summary>
    /// Gets or sets the default kernel flavor (<c>linux-lts</c> or <c>linux-virt</c>).
    /// </summary>
    public string DefaultKernelFlavor { get; set; } = "linux-lts";

    /// <summary>
    /// Gets or sets the locked architecture entries keyed by Alpine architecture name
    /// (<c>x86_64</c>, <c>aarch64</c>).
    /// </summary>
    public Dictionary<string, AlpineArchitectureLock> Architectures { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Locked Alpine repositories, kernel flavors, and packages for a single CPU architecture.
/// </summary>
public sealed class AlpineArchitectureLock
{
    /// <summary>
    /// Gets or sets the locked Alpine repositories (<c>main</c>, <c>community</c>).
    /// </summary>
    public List<AlpineRepositoryLock> Repositories { get; set; } = [];

    /// <summary>
    /// Gets or sets the supported kernel flavors keyed by package name (<c>linux-lts</c>, <c>linux-virt</c>).
    /// </summary>
    public Dictionary<string, AlpineKernelFlavorLock> KernelFlavors { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Gets or sets the pinned base substrate packages for this architecture.
    /// </summary>
    public List<LockedApkPackage> Packages { get; set; } = [];

    /// <summary>
    /// Gets or sets optional named pinned package groups that are verified by <c>verify-lock</c> and packed only when requested:
    /// <c>gpu-firmware</c> and <c>hardware</c> for real machines, with the firmware of graphics and network cards and the updates for
    /// the processors, and <c>linux-tests</c> for the image that runs the tests
    /// on the kernel of Melody. An image of Melody never contains the latter.
    /// </summary>
    public Dictionary<string, List<LockedApkPackage>>? OptionalPackages { get; set; }
}

/// <summary>
/// Locked Alpine repository <c>APKINDEX.tar.gz</c> metadata.
/// </summary>
public sealed class AlpineRepositoryLock
{
    /// <summary>
    /// Gets or sets the repository name (for example <c>main</c> or <c>community</c>).
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the HTTPS URL to the repository's <c>APKINDEX.tar.gz</c>.
    /// </summary>
    public string IndexUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the lowercase hexadecimal SHA-256 digest of <c>APKINDEX.tar.gz</c>.
    /// </summary>
    public string IndexSha256 { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the expected size in bytes of <c>APKINDEX.tar.gz</c>, if recorded.
    /// </summary>
    public long? IndexSize { get; set; }
}

/// <summary>
/// Locked Alpine kernel flavor metadata and early boot module list.
/// </summary>
public sealed class AlpineKernelFlavorLock
{
    /// <summary>
    /// Gets or sets the Alpine kernel package name (for example <c>linux-lts</c> or <c>linux-virt</c>).
    /// </summary>
    public string PackageName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the pinned kernel package version.
    /// </summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the repository containing this kernel package.
    /// </summary>
    public string Repository { get; set; } = "main";

    /// <summary>
    /// Gets or sets the HTTPS download URL of the kernel <c>.apk</c>.
    /// </summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the lowercase hexadecimal SHA-256 digest of the kernel <c>.apk</c>.
    /// </summary>
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the SPDX license expression for the kernel package.
    /// </summary>
    public string License { get; set; } = "GPL-2.0-only";

    /// <summary>
    /// Gets or sets the <c>mkinitfs</c>-style hardware and filesystem feature set packed into the initramfs
    /// (for example <c>base</c>, <c>virtio</c>, <c>nvme</c>, <c>usb</c>, <c>hid</c>, <c>drm</c>, <c>ext4</c>, <c>vfat</c>).
    /// </summary>
    public List<string> Features { get; set; } = [];

    /// <summary>
    /// Gets or sets optional explicit Stage 1 early boot kernel module names (loaded unconditionally before coldplug).
    /// </summary>
    public List<string> BootModules { get; set; } = [];
}

/// <summary>
/// A pinned Alpine <c>.apk</c> package entry.
/// </summary>
public sealed class LockedApkPackage
{
    /// <summary>
    /// Gets or sets the package name (for example <c>musl</c> or <c>mesa-vulkan-swrast</c>).
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the pinned Alpine package version string (for example <c>1.2.5-r9</c>).
    /// </summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Alpine repository name (<c>main</c> or <c>community</c>).
    /// </summary>
    public string Repository { get; set; } = "main";

    /// <summary>
    /// Gets or sets the HTTPS download URL for the <c>.apk</c> file.
    /// </summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the lowercase hexadecimal SHA-256 digest of the <c>.apk</c> archive.
    /// </summary>
    public string Sha256 { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the APK index checksum field (<c>C:</c>, e.g. <c>Q1...</c>) if recorded.
    /// </summary>
    public string? ApkChecksum { get; set; }

    /// <summary>
    /// Gets or sets the SPDX license string recorded from the package index.
    /// </summary>
    public string License { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the purpose of this package within the Melody native substrate.
    /// </summary>
    public string Purpose { get; set; } = string.Empty;
}

/// <summary>
/// A pinned remote archive artifact (such as a .NET SDK tarball or Zig toolchain archive).
/// </summary>
public sealed class LockedArtifact
{
    /// <summary>
    /// Gets or sets the pinned tool or SDK version string.
    /// </summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the authenticated HTTPS origin URL.
    /// </summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the lowercase hexadecimal SHA-256 digest of the artifact.
    /// </summary>
    public string? Sha256 { get; set; }

    /// <summary>
    /// Gets or sets an optional lowercase hexadecimal SHA-512 digest of the artifact
    /// (for upstream feeds such as Microsoft .NET releases that publish SHA-512).
    /// </summary>
    public string? Sha512 { get; set; }

    /// <summary>
    /// Gets or sets the expected size in bytes, if known.
    /// </summary>
    public long? Size { get; set; }

    /// <summary>
    /// Gets or sets the SPDX license expression.
    /// </summary>
    public string License { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the human-readable provenance source (e.g. official release feed URL).
    /// </summary>
    public string Provenance { get; set; } = string.Empty;
}

/// <summary>
/// Source-generated <see cref="JsonSerializerContext"/> for <see cref="SubstrateLockManifest"/>.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    ReadCommentHandling = System.Text.Json.JsonCommentHandling.Skip)]
[JsonSerializable(typeof(SubstrateLockManifest))]
public sealed partial class SubstrateLockJsonContext : JsonSerializerContext
{
}
