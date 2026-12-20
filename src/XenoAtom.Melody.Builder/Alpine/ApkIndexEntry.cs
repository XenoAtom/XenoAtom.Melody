// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Collections.Generic;

namespace XenoAtom.Melody.Builder.Alpine;

/// <summary>
/// Represents a parsed package stanza from an Alpine Linux <c>APKINDEX</c> file.
/// </summary>
public sealed class ApkIndexEntry
{
    /// <summary>
    /// Gets or sets the package checksum (<c>C:</c> field, e.g. <c>Q1...</c>).
    /// </summary>
    public string Checksum { get; init; } = string.Empty;

    /// <summary>
    /// Gets or sets the package name (<c>P:</c> field).
    /// </summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// Gets or sets the package version (<c>V:</c> field).
    /// </summary>
    public string Version { get; init; } = string.Empty;

    /// <summary>
    /// Gets or sets the target architecture (<c>A:</c> field, e.g. <c>x86_64</c>, <c>aarch64</c>, <c>noarch</c>).
    /// </summary>
    public string Architecture { get; init; } = string.Empty;

    /// <summary>
    /// Gets or sets the compressed <c>.apk</c> package size in bytes (<c>S:</c> field).
    /// </summary>
    public long PackageSize { get; init; }

    /// <summary>
    /// Gets or sets the installed size in bytes (<c>I:</c> field).
    /// </summary>
    public long InstalledSize { get; init; }

    /// <summary>
    /// Gets or sets the package description (<c>T:</c> field).
    /// </summary>
    public string Description { get; init; } = string.Empty;

    /// <summary>
    /// Gets or sets the upstream project URL (<c>U:</c> field).
    /// </summary>
    public string Url { get; init; } = string.Empty;

    /// <summary>
    /// Gets or sets the SPDX license string (<c>L:</c> field).
    /// </summary>
    public string License { get; init; } = string.Empty;

    /// <summary>
    /// Gets or sets the origin package name (<c>o:</c> field).
    /// </summary>
    public string Origin { get; init; } = string.Empty;

    /// <summary>
    /// Gets or sets the runtime dependency tokens (<c>D:</c> field).
    /// </summary>
    public IReadOnlyList<string> Dependencies { get; init; } = [];

    /// <summary>
    /// Gets or sets the virtual/shared-library provides tokens (<c>p:</c> field).
    /// </summary>
    public IReadOnlyList<string> Provides { get; init; } = [];

    /// <summary>
    /// Gets the standard <c>.apk</c> filename (<c>{Name}-{Version}.apk</c>).
    /// </summary>
    public string FileName => $"{Name}-{Version}.apk";
}
