// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using XenoAtom.Melody.Packaging;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.UpdateService;

/// <summary>A file of a package that the machine keeps.</summary>
/// <param name="Path">Its path in the folder of the package, with <c>/</c>, such as <c>app/Clock.Service.dll</c>.</param>
/// <param name="Entry">Its entry in the package file.</param>
internal sealed record PackageFile(string Path, ArchiveEntry Entry);

/// <summary>A package that was checked.</summary>
/// <param name="Manifest">What its service offers and asks for.</param>
/// <param name="Signature">Its signature of nuget.org, or why it has none.</param>
/// <param name="Files">The files that the machine keeps: <c>service.json</c>, <c>contracts/…</c> and <c>app/…</c>.</param>
/// <param name="Length">The bytes of these files.</param>
internal sealed record PackageContent(ServiceManifest Manifest, NuGetSignatureCheck Signature, PackageFile[] Files, long Length);

/// <summary>
/// Reads a Melody package: a NuGet package of the type <see cref="PackageType"/> with the folder <c>melody</c>. It runs no code of the package, and believes only what it has checked. The machine keeps
/// <c>melody/service.json</c>, <c>melody/contracts</c> and <c>melody/app</c>, and nothing else of the package.
/// </summary>
internal static class PackageReader
{
    /// <summary>The type of a package with a service, in its <c>.nuspec</c>.</summary>
    public const string PackageType = "MelodyService";

    /// <summary>The most bytes of the files that the machine keeps of one package.</summary>
    public const long MaxLength = 1L << 30;

    private const string MelodyFolder = "melody/", ManifestPath = "melody/service.json", ContractsFolder = "melody/contracts/", AppFolder = "melody/app/";
    private const string ContractExtension = ".openrpc.json";
    private const string MelodyFramework = "XenoAtom.Melody.App";
    private const int MaxSmallFileLength = 1 << 20, MaxContractLength = 4 << 20;
    private const string UsePackage = "Pack the project of the service with 'dotnet pack' and the Melody SDK.";

    /// <summary>Reads a package and checks it.</summary>
    /// <param name="archive">The package file.</param>
    /// <param name="certificates">The SHA-256 of the certificates of nuget.org that the machine knows.</param>
    /// <param name="hasAspNetCore">Whether the image has <see cref="ModuleFiles.AspNetCoreFramework"/>.</param>
    /// <returns>The package.</returns>
    /// <exception cref="InvalidDataException">The package cannot be installed on this machine. The message tells why, and what to do.</exception>
    public static PackageContent Read(PackageArchive archive, IReadOnlyCollection<string> certificates, bool hasAspNetCore)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(certificates);

        // First the signature: what a signature does not cover is not looked at.
        NuGetSignatureCheck signature = NuGetSignature.Check(archive, certificates);
        (string nuspecId, string nuspecVersion) = ReadNuspec(archive);

        ArchiveEntry manifestEntry = archive.Find(ManifestPath) ?? throw new InvalidDataException($"It has no {ManifestPath}, so it is not the package of a Melody service. {UsePackage}");
        byte[] manifestJson = archive.ReadAll(manifestEntry, MaxSmallFileLength);
        if (IsApp(manifestJson)) throw new InvalidDataException("It is an app. This version of Melody can only install services.");
        ServiceManifest manifest;
        try
        {
            manifest = ServiceManifest.Parse(manifestJson);
        }
        catch (InvalidDataException exception)
        {
            // The message can have names from the file.
            throw new InvalidDataException($"{PackageText.Show(exception.Message, 1000)} {UsePackage}", exception);
        }
        if (!manifest.Id.Equals(nuspecId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Its .nuspec has the id '{PackageText.Show(nuspecId)}', and {ManifestPath} the id '{manifest.Id}'. Both have to be the same, apart from upper and lower case. {UsePackage}");
        if (manifest.Version != nuspecVersion)
            throw new InvalidDataException($"Its .nuspec has the version '{PackageText.Show(nuspecVersion)}', and {ManifestPath} the version '{manifest.Version}'. Both have to be the same. {UsePackage}");
        if (PackageVersion.Parse(manifest.Version) is null) throw new InvalidDataException($"'{manifest.Version}' is not a version of NuGet. {UsePackage}");

        var files = new List<PackageFile> { new(ManifestPath[MelodyFolder.Length..], manifestEntry) };
        string[] contracts = [.. manifest.Provides.Select(static contract => contract.Contract)];
        foreach (ArchiveEntry entry in archive.Entries)
        {
            if (entry.IsFolder || !entry.Name.StartsWith(MelodyFolder, StringComparison.Ordinal) || ReferenceEquals(entry, manifestEntry)) continue;
            if (entry.Name.StartsWith(AppFolder, StringComparison.Ordinal))
            {
                files.Add(new PackageFile(entry.Name[MelodyFolder.Length..], entry));
            }
            else if (entry.Name.StartsWith(ContractsFolder, StringComparison.Ordinal) && IsContractFile(entry.Name[ContractsFolder.Length..], contracts))
            {
                if (entry.Length > MaxContractLength) throw new InvalidDataException($"'{PackageText.Show(entry.Name)}' has {entry.Length} bytes, and the description of a contract has at most {MaxContractLength}.");
                files.Add(new PackageFile(entry.Name[MelodyFolder.Length..], entry));
            }
            else
            {
                throw new InvalidDataException($"It has '{PackageText.Show(entry.Name)}', which this version of Melody does not know. Update the image of the machine, or pack the service with the Melody SDK of this image.");
            }
        }

        string name = manifest.Entry[..^4], runtimeConfig = $"{name}.runtimeconfig.json";
        foreach (string required in new[] { manifest.Entry, runtimeConfig, $"{name}.deps.json" })
        {
            if (archive.Find(AppFolder + required) is not { Length: > 0 }) throw new InvalidDataException($"{AppFolder} has no '{required}', which its service needs to start. {UsePackage}");
        }
        CheckFrameworks(archive.ReadAll(files.Single(file => file.Entry.Name == AppFolder + runtimeConfig).Entry, MaxSmallFileLength), AppFolder + runtimeConfig, hasAspNetCore);

        long length = files.Sum(static file => file.Entry.Length);
        if (length > MaxLength) throw new InvalidDataException($"Its files have {length} bytes, and those of a package have at most {MaxLength}.");
        return new PackageContent(manifest, signature, [.. files], length);
    }

    /// <summary>Writes the files of a package into a folder. They are readable for everybody, because the service of the package runs as another user.</summary>
    /// <param name="archive">The package file.</param>
    /// <param name="content">What <see cref="Read"/> has found in it.</param>
    /// <param name="folder">An empty folder.</param>
    /// <param name="progress">Gets the bytes that are written, after each file.</param>
    /// <param name="cancellationToken">Stops between two blocks.</param>
    /// <exception cref="InvalidDataException">The data of a file is damaged.</exception>
    /// <exception cref="IOException">A file cannot be written.</exception>
    public static void Extract(PackageArchive archive, PackageContent content, string folder, Action<long>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(archive);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrEmpty(folder);
        string root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
        long written = 0;
        foreach (PackageFile file in content.Files)
        {
            // The names were checked. This is only a second lock on the same door.
            string path = Path.GetFullPath(Path.Combine(root, file.Path));
            if (!path.StartsWith(root, StringComparison.Ordinal)) throw new InvalidDataException($"'{PackageText.Show(file.Path)}' is outside of the package.");
            CreateFolders(root, Path.GetDirectoryName(path) ?? root);
            using (var stream = new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None }))
            {
                archive.CopyTo(file.Entry, stream, cancellationToken);
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(stream.SafeFileHandle, ModuleFile.Readable);
            }
            written += file.Entry.Length;
            progress?.Invoke(written);
        }
        GenerationStore.FlushDirectoryTree(folder);
    }

    private static void CreateFolders(string root, string folder)
    {
        if (Directory.Exists(folder)) return;
        CreateFolders(root, Path.GetDirectoryName(folder) ?? root);
        Directory.CreateDirectory(folder);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, ModuleFile.Executable);
    }

    /// <summary>Reads the id and the version from the <c>.nuspec</c>, and checks that the package is one of a service.</summary>
    private static (string Id, string Version) ReadNuspec(PackageArchive archive)
    {
        ArchiveEntry[] nuspecs = [.. archive.Entries.Where(static entry => !entry.Name.Contains('/') && entry.Name.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase))];
        if (nuspecs.Length != 1) throw new InvalidDataException(nuspecs.Length == 0 ? "It has no .nuspec, so it is not a NuGet package." : "It has more than one .nuspec.");
        XElement metadata;
        try
        {
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxSmallFileLength, IgnoreComments = true, IgnoreProcessingInstructions = true };
            using var reader = XmlReader.Create(new MemoryStream(archive.ReadAll(nuspecs[0], MaxSmallFileLength)), settings);
            XElement package = XDocument.Load(reader).Root ?? throw new InvalidDataException("Its .nuspec is empty.");
            metadata = package.Name.LocalName == "package" ? Single(package, "metadata") ?? throw new InvalidDataException("Its .nuspec has no metadata.") : throw new InvalidDataException("Its .nuspec has no element 'package'.");
        }
        catch (XmlException exception)
        {
            throw new InvalidDataException($"Its .nuspec cannot be read: {PackageText.Show(exception.Message)}", exception);
        }

        string id = Single(metadata, "id")?.Value.Trim() ?? throw new InvalidDataException("Its .nuspec has no id.");
        string version = Single(metadata, "version")?.Value.Trim() ?? throw new InvalidDataException("Its .nuspec has no version.");
        string[] types = [.. (Single(metadata, "packageTypes")?.Elements() ?? []).Where(static type => type.Name.LocalName == "packageType").Select(static type => (string?)type.Attribute("name") ?? string.Empty)];
        if (!types.SequenceEqual([PackageType])) throw new InvalidDataException($"It is not the package of a Melody service: its .nuspec does not have the one package type {PackageType}. {UsePackage}");
        if (Single(metadata, "dependencies")?.Descendants().Any(static element => element.Name.LocalName == "dependency") == true)
            throw new InvalidDataException($"Its .nuspec names dependencies. A Melody package has everything that it needs in {AppFolder}. {UsePackage}");
        return (id, version);

        static XElement? Single(XElement parent, string name)
        {
            XElement[] found = [.. parent.Elements().Where(element => element.Name.LocalName == name)];
            return found.Length <= 1 ? found.FirstOrDefault() : throw new InvalidDataException($"Its .nuspec has the element '{name}' twice.");
        }
    }

    /// <summary>Finds out whether a manifest describes an app, which plan 11 adds as <c>"kind": "app"</c>.</summary>
    private static bool IsApp(byte[] json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("kind", out JsonElement kind) && kind.ValueKind == JsonValueKind.String
                && kind.ValueEquals("app");
        }
        catch (JsonException)
        {
            // ServiceManifest.Parse tells what is wrong.
            return false;
        }
    }

    /// <summary>Finds out whether a name is the one of the description of a provided contract, such as <c>sample.clock.openrpc.json</c> or <c>sample.clock.v2.openrpc.json</c>.</summary>
    private static bool IsContractFile(string name, string[] contracts)
    {
        if (!name.EndsWith(ContractExtension, StringComparison.Ordinal) || name.Contains('/')) return false;
        string stem = name[..^ContractExtension.Length];
        int version = stem.LastIndexOf(".v", StringComparison.Ordinal);
        if (version > 0 && stem[(version + 2)..] is { Length: > 0 } major && major.All(char.IsAsciiDigit)) stem = stem[..version];
        return contracts.Contains(stem, StringComparer.Ordinal);
    }

    /// <summary>Checks that the program runs with the framework of Melody, which each image has, and besides only with ASP.NET Core when the image has it.</summary>
    private static void CheckFrameworks(byte[] json, string path, bool hasAspNetCore)
    {
        var names = new List<string?>();
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("runtimeOptions", out JsonElement options) || options.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"{path} has no object 'runtimeOptions'. {UsePackage}");
            if (options.TryGetProperty("includedFrameworks", out _)) throw new InvalidDataException($"{path} is the one of a self-contained program, which cannot run with the framework of Melody. {UsePackage}");
            if (options.TryGetProperty("framework", out JsonElement framework)) names.Add(GetName(framework));
            if (options.TryGetProperty("frameworks", out JsonElement frameworks) && frameworks.ValueKind == JsonValueKind.Array) names.AddRange(frameworks.EnumerateArray().Select(GetName));
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"{path} cannot be read: {PackageText.Show(exception.Message)}", exception);
        }

        if (!names.Contains(MelodyFramework)) throw new InvalidDataException($"{path} does not name the framework {MelodyFramework}, with which each program of the machine runs. {UsePackage}");
        foreach (string? name in names.Where(static name => name != MelodyFramework))
        {
            if (name != ModuleFiles.AspNetCoreFramework) throw new InvalidDataException($"{path} names the framework '{PackageText.Show(name)}'. A program for Melody uses {MelodyFramework}, and {ModuleFiles.AspNetCoreFramework} besides.");
            if (!hasAspNetCore) throw new InvalidDataException($"Its service needs {ModuleFiles.AspNetCoreFramework}, which this image does not have. Only an image with a service that needs it has it.");
        }

        static string? GetName(JsonElement framework) => framework.ValueKind == JsonValueKind.Object && framework.TryGetProperty("name", out JsonElement name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null;
    }
}
