// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;

namespace XenoAtom.Melody.Packaging;

/// <summary>
/// The files of the installed packages, in the state directory of <c>melody.update</c>. Only this service writes them. System reads the current set at the start of the machine, and gives the folder
/// <see cref="AppFolder"/> of a package to its service.
/// </summary>
public static class PackageLayout
{
    /// <summary>The service that installs packages.</summary>
    public const string UpdateService = "melody.update";

    /// <summary>The setting of <see cref="UpdateService"/> that refuses packages and images from the paired PC when it is <c>1</c>, as a release image does.</summary>
    public const string StrictSetting = "strict";

    /// <summary>The file with the number of the set that runs. It is replaced as a whole, after the set has worked.</summary>
    public const string CurrentFile = "current";

    /// <summary>The folder with one file for each set.</summary>
    public const string SetsFolder = "sets";

    /// <summary>The folder with the extracted packages.</summary>
    public const string PackagesFolder = "packages";

    /// <summary>The folder of a package with its program.</summary>
    public const string AppFolder = "app";

    /// <summary>The folder of a package with the descriptions of its contracts.</summary>
    public const string ContractsFolder = "contracts";

    /// <summary>Gets the path of the file of a set.</summary>
    /// <param name="number">The number of the set.</param>
    /// <returns>The path below the state directory, with <c>/</c>.</returns>
    public static string GetSetPath(int number) => $"{SetsFolder}/{number.ToString(CultureInfo.InvariantCulture)}.json";

    /// <summary>Gets the folder of a package. Its content never changes, so the name has the whole hash: a part of it would be easy to give to another package.</summary>
    /// <param name="package">The package.</param>
    /// <returns>The path below the state directory, with <c>/</c>.</returns>
    public static string GetFolder(PackageEntry package)
    {
        ArgumentNullException.ThrowIfNull(package);
        return $"{PackagesFolder}/{package.Id}/{package.Version}-{package.Sha256}";
    }

    /// <summary>Reads the number of the set that runs.</summary>
    /// <param name="content">The content of <see cref="CurrentFile"/>.</param>
    /// <returns>The number, or <see langword="null"/> when the content is not one.</returns>
    public static int? ParseCurrent(string content) => int.TryParse(content.AsSpan().TrimEnd('\n'), NumberStyles.None, CultureInfo.InvariantCulture, out int number) ? number : null;
}
