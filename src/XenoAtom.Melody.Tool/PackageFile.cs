// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.RegularExpressions;
using XenoAtom.Melody.Packaging;
using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.Tool;

/// <summary>
/// The file of a package that somebody wants to install. It is there already, or a project is packed, or NuGet gets it. All of this happens on the PC: the machine knows neither a feed nor an account.
/// </summary>
internal sealed partial class PackageFile : IDisposable
{
    private const string Extension = ".nupkg";

    private readonly string? _temporary;

    private PackageFile(string path, string? temporary = null) => (FilePath, _temporary) = (path, temporary);

    /// <summary>Gets the file.</summary>
    public string FilePath { get; }

    /// <summary>Gets the folder in which NuGet keeps each package that a project of this user has used.</summary>
    private static string CacheFolder => Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } folder
        ? Path.GetFullPath(folder)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

    /// <summary>Finds a package.</summary>
    /// <param name="package">A <c>.nupkg</c> file, a project or its folder, or an id with or without <c>@</c> and a version.</param>
    /// <param name="tell">Is told what happens meanwhile.</param>
    /// <param name="cancellationToken">Ends it.</param>
    /// <returns>The file. A temporary one disappears with this object.</returns>
    /// <exception cref="MelodyDeviceException">There is no such package.</exception>
    public static async Task<PackageFile> FindAsync(string package, Action<string> tell, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(package);
        if (Directory.Exists(package))
        {
            if (!Directory.EnumerateFiles(package, "*.*proj").Any())
                throw new MelodyDeviceException($"The folder '{package}' has no project.", "Give the folder of the project of a service, not the one of its output. For a package that is built already, give its .nupkg file.");
            return await PackAsync(package, tell, cancellationToken);
        }
        if (File.Exists(package))
        {
            if (package.EndsWith(Extension, StringComparison.OrdinalIgnoreCase)) return new PackageFile(Path.GetFullPath(package));
            if (package.EndsWith("proj", StringComparison.OrdinalIgnoreCase)) return await PackAsync(package, tell, cancellationToken);
            throw new MelodyDeviceException($"'{package}' is no package.", $"Give a {Extension} file, the folder of a project, or the id of a package.");
        }

        string[] parts = package.Split('@');
        if (package.EndsWith(Extension, StringComparison.OrdinalIgnoreCase) || parts.Length > 2 || parts[0].Length > 100 || !PackageId.IsMatch(parts[0]))
            throw new MelodyDeviceException($"There is no file or folder '{package}'.", $"Give a {Extension} file, the folder of a project, or the id of a package, such as Sample.Clock@1.2.0.");
        return parts.Length == 2 ? await FindVersionAsync(parts[0], parts[1], tell, cancellationToken) : FindLatest(parts[0], tell);
    }

    public void Dispose()
    {
        if (_temporary is not null) Directory.Delete(_temporary, recursive: true);
    }

    private static async Task<PackageFile> PackAsync(string project, Action<string> tell, CancellationToken cancellationToken)
    {
        project = Path.GetFullPath(project);
        tell($"  packing {project}");
        string output = CreateTemporaryFolder();
        try
        {
            await DotnetCommand.RunAsync(Directory.Exists(project) ? project : Path.GetDirectoryName(project)!, ["pack", project, "--configuration", "Release", "--output", output, "-nologo", "-verbosity:quiet"], tell,
                "The project was not packed. Nothing was changed.", "Correct the errors, and install it again.", cancellationToken);
            string[] files = Directory.GetFiles(output, $"*{Extension}");
            return files.Length == 1 ? new PackageFile(files[0], output) : throw new MelodyDeviceException(files.Length == 0
                ? $"'dotnet pack' has made no package of {project}."
                : $"'dotnet pack' has made {files.Length} packages of {project}: {string.Join(", ", files.Select(Path.GetFileName))}.", "Give the project of one service. It has <OutputType>MelodyService</OutputType> and uses the XenoAtom.Melody.Sdk.");
        }
        catch
        {
            Directory.Delete(output, recursive: true);
            throw;
        }
    }

    private static PackageFile FindLatest(string id, Action<string> tell)
    {
        if (FindInCache(id, null) is not { } file)
            throw new MelodyDeviceException($"This PC has no version of the package {id} in {CacheFolder}.", $"Name the version, and NuGet downloads it: 'melody install {id}@<version>'. https://www.nuget.org/packages/{id} lists them.");
        tell($"  {Path.GetFileNameWithoutExtension(file)} is the highest version that this PC has");
        return new PackageFile(file);
    }

    private static async Task<PackageFile> FindVersionAsync(string id, string text, Action<string> tell, CancellationToken cancellationToken)
    {
        text = text.Split('+')[0]; // What follows does not count, and only a version without it is checked here.
        if (PackageVersion.Parse(text) is not { } version) throw new MelodyDeviceException($"'{text}' is not a version.", $"Write it as in {id}@1.2.0 or {id}@1.2.0-beta.1.");
        if (FindInCache(id, version) is { } file) return new PackageFile(file);

        tell($"  downloading {id} {text}");
        string folder = CreateTemporaryFolder(), project = Path.Combine(folder, "download.csproj");
        try
        {
            await File.WriteAllTextAsync(project, $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net11.0</TargetFramework>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageDownload Include="{id}" Version="[{text}]" />
                  </ItemGroup>
                </Project>
                """, cancellationToken);
            await DotnetCommand.RunAsync(folder, ["restore", project, "--packages", CacheFolder, "-nologo", "-verbosity:quiet"], tell,
                $"NuGet does not get the package {id} {text}.", $"Check the id and the version: https://www.nuget.org/packages/{id} lists them. You can also give the {Extension} file.", cancellationToken);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
        return new PackageFile(FindInCache(id, version) ?? throw new MelodyDeviceException($"NuGet has downloaded {id} {text}, but it is not in {CacheFolder}.", $"Give the {Extension} file."));
    }

    /// <summary>Finds a package that NuGet has downloaded before.</summary>
    /// <param name="id">The id.</param>
    /// <param name="version">The version, or <see langword="null"/> for the highest one.</param>
    private static string? FindInCache(string id, PackageVersion? version)
    {
        string name = id.ToLowerInvariant(), folder = Path.Combine(CacheFolder, name);
        if (!Directory.Exists(folder)) return null;
        return Directory.EnumerateDirectories(folder)
            .Select(path => (Version: PackageVersion.Parse(Path.GetFileName(path)), File: Path.Combine(path, $"{name}.{Path.GetFileName(path)}{Extension}")))
            .Where(item => item.Version is not null && (version is null || item.Version.CompareTo(version) == 0) && File.Exists(item.File))
            .OrderByDescending(static item => item.Version)
            .FirstOrDefault().File;
    }

    /// <summary>Creates a folder below the one of the user. In the folder for temporary files of a Linux, somebody else could put a <c>Directory.Build.props</c> above the project.</summary>
    private static string CreateTemporaryFolder() => Directory.CreateDirectory(Path.Combine(MelodyHome.Folder, $"package-{Guid.NewGuid():N}")).FullName;

    [GeneratedRegex(@"^[A-Za-z0-9_]+(?:[.-][A-Za-z0-9_]+)*$")]
    private static partial Regex PackageId { get; }
}
