// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace XenoAtom.Melody.Services.Build;

/// <summary>Writes the folder <c>melody/</c> of the package of a service. The machine that installs it runs no code of the package, so everything is prepared here.</summary>
internal static class ServicePackage
{
    private const string Framework = "XenoAtom.Melody.App";

    // The version of the framework is another one in each image, and always a prerelease such as 0.1.0-g1a2b3c4d. A package stays when the image changes, so it takes each version.
    private const string EachVersion = "0.0.0-0", RollForward = "LatestMajor";

    /// <summary>Gets the id of the package, which is the id of the service. NuGet and the machine make no difference between upper and lower case.</summary>
    /// <param name="service">The id of the service, such as <c>sample.clock</c>.</param>
    /// <param name="packageId">The one that the project sets, or an empty string.</param>
    /// <param name="assemblyName">The name of the assembly. Its spelling is used when it is the id of the service.</param>
    /// <returns>An id such as <c>Sample.Clock</c>.</returns>
    /// <exception cref="ManifestException">The project sets another id.</exception>
    internal static string GetId(string service, string? packageId, string assemblyName)
    {
        if (string.IsNullOrEmpty(packageId))
        {
            if (service.Equals(assemblyName, StringComparison.OrdinalIgnoreCase)) return assemblyName;
            char[] name = service.ToCharArray();
            for (int i = 0; i < name.Length; i++)
            {
                if (i == 0 || name[i - 1] is '.' or '-') name[i] = char.ToUpperInvariant(name[i]);
            }
            return new string(name);
        }
        if (service.Equals(packageId, StringComparison.OrdinalIgnoreCase)) return packageId!;
        throw new ManifestException("MEL201", $"The package has the id '{packageId}' and its service is '{service}'. The machine finds a package by the id of its service, so both have to be the same, except for upper and lower case. " +
            $"Remove <PackageId> from the project, which gives '{GetId(service, null, assemblyName)}', or change the id in [MelodyService].");
    }

    /// <summary>Checks that the package and the service have the same version, in the way in which NuGet writes it.</summary>
    /// <param name="version">The one in <c>service.json</c>.</param>
    /// <param name="packageVersion">The one of the package.</param>
    /// <exception cref="ManifestException">NuGet would write another one.</exception>
    internal static void CheckVersion(string version, string packageVersion)
    {
        if (version != packageVersion)
        {
            throw new ManifestException("MEL202", $"The package would have the version '{packageVersion}', and the service was built with '{version}'. " +
                "Set only <Version> in the project and not <PackageVersion>, and build the service again with the same version.");
        }
        if (Normalize(version) is not { } normal) throw new ManifestException("MEL202", $"'{version}' is not a version for a package. Write one such as <Version>1.2.0</Version> or <Version>1.2.0-beta.1</Version> in the project.");
        if (normal != version) throw new ManifestException("MEL202", $"NuGet writes the version '{version}' as '{normal}', and the package and the service need the same one. Write <Version>{normal}</Version> in the project.");
    }

    /// <summary>Writes a version as NuGet does: three numbers, a fourth one only when it is not 0, and no zeros before a number.</summary>
    /// <returns>The version, or <see langword="null"/> when the text is not one.</returns>
    private static string? Normalize(string version)
    {
        int end = version.IndexOfAny(['-', '+']);
        string[] parts = (end < 0 ? version : version.Substring(0, end)).Split('.');
        var numbers = new int[4];
        if (parts.Length > numbers.Length) return null;
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return null;
        }
        string text = string.Join(".", numbers.Take(numbers[3] == 0 ? 3 : 4).Select(static number => number.ToString(CultureInfo.InvariantCulture)));
        return end < 0 ? text : text + version.Substring(end);
    }

    /// <summary>Writes the files of the package.</summary>
    /// <param name="manifestPath">The <c>service.json</c> of the build.</param>
    /// <param name="files">The files of the program: the path below its folder, and where the file is now.</param>
    /// <param name="framework">The names of the assemblies and native libraries that each machine has.</param>
    /// <param name="folder">The folder for the result. What it contains is deleted.</param>
    /// <returns>The paths below the folder, with <c>/</c>.</returns>
    /// <exception cref="ManifestException">The program cannot run on a machine. The message tells why.</exception>
    /// <exception cref="InvalidDataException">The <c>service.json</c> is damaged.</exception>
    internal static List<string> Write(string manifestPath, IEnumerable<(string Path, string Source)> files, IEnumerable<string> framework, string folder)
    {
        byte[] manifestContent = File.ReadAllBytes(manifestPath);
        ServiceManifest manifest = ServiceManifest.Parse(manifestContent);
        string entry = manifest.Entry, name = entry.Substring(0, entry.Length - ".dll".Length), runtimeConfig = $"{name}.runtimeconfig.json", deps = $"{name}.deps.json";

        Dictionary<string, string> program = Collect(files);
        var shared = new HashSet<string>(framework, StringComparer.OrdinalIgnoreCase);
        if (shared.Contains(entry)) throw new ManifestException("MEL203", $"The program cannot be called '{entry}', because each machine has an assembly with this name. Set another <AssemblyName> in the project.");
        foreach (string required in new[] { entry, runtimeConfig, deps })
        {
            if (!program.TryGetValue(required, out string? source) || !File.Exists(source))
                throw new ManifestException("MEL203", $"The program has no '{required}'. Build the service first, as a normal .NET program that uses the .NET of the machine: without <PublishAot>, <PublishSingleFile> and <SelfContained>.");
        }

        var result = new SortedDictionary<string, byte[]>(StringComparer.Ordinal) { [ServiceManifest.FileName] = manifestContent };
        foreach ((string file, string description) in ReadDescriptions(manifest, program)) result.Add($"contracts/{file}", Encoding.UTF8.GetBytes(description));

        var paths = new HashSet<string>(program.Keys, StringComparer.OrdinalIgnoreCase);
        var provided = new HashSet<string>(paths.Where(path => IsShared(path, shared)), StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, string> file in program)
        {
            string path = file.Key;
            if (provided.Contains(path) || path == ServiceManifest.FileName || ModuleConfiguration.IsOnlyForTheBuild(path, name, paths) || ModuleConfiguration.HasExtension(path, ".pdb")) continue;
            byte[] content = File.ReadAllBytes(file.Value);
            try
            {
                if (path == runtimeConfig) content = ModuleConfiguration.RewriteRuntimeConfig(content, Framework, EachVersion, RollForward, RollForward);
                if (path == deps) content = ModuleConfiguration.RewriteDeps(content, provided, replaced: []);
            }
            catch (Exception exception) when (exception is InvalidDataException or JsonException or InvalidOperationException)
            {
                throw new ManifestException("MEL203", $"'{path}' does not fit a machine with Melody: {exception.Message}");
            }
            result.Add($"app/{path}", content);
        }

        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        foreach (KeyValuePair<string, byte[]> file in result)
        {
            string path = Path.Combine(folder, file.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, file.Value);
        }
        return [.. result.Keys];
    }

    /// <summary>Gets whether the machine has a file. .NET would prefer a native library of the package, which then could be older than the assembly of the machine that calls it.</summary>
    private static bool IsShared(string path, HashSet<string> shared) => shared.Contains(path) || (path.StartsWith("runtimes/", StringComparison.OrdinalIgnoreCase) && shared.Contains(Path.GetFileName(path)));

    /// <summary>Finds the source of each file, and refuses what a package cannot have.</summary>
    private static Dictionary<string, string> Collect(IEnumerable<(string Path, string Source)> files)
    {
        var program = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach ((string original, string source) in files)
        {
            string path = original.Replace('\\', '/');
            if (path.Split('/').Any(static part => part is "" or "." or "..") || path.Contains(':'))
                throw new ManifestException("MEL203", $"'{source}' would be '{original}', outside of the folder of the program. Give the file a <Link> inside of this folder.");
            if (program.TryGetValue(path, out string? other) && Path.GetFullPath(other) != Path.GetFullPath(source))
                throw new ManifestException("MEL203", $"'{other}' and '{source}' would both be '{path}'. Remove one of them, or give it another <Link>.");
            program[path] = source;
        }
        return program;
    }

    /// <summary>Reads the description of each contract that the service offers, from the assembly with the contract.</summary>
    private static IEnumerable<(string File, string Content)> ReadDescriptions(ServiceManifest manifest, Dictionary<string, string> program)
    {
        if (manifest.Provides.Length == 0) return [];
        string[] assemblies = [.. program.Where(static file => file.Key.IndexOf('/') < 0 && ModuleConfiguration.HasExtension(file.Key, ".dll")).Select(static file => file.Value)];
        using var reader = new ManifestReader(program[manifest.Entry], assemblies, []);
        Dictionary<string, (string File, string Content)> found = reader.ReadDescriptions().ToDictionary(static description => description.Hash, static description => (description.File, description.Content), StringComparer.Ordinal);
        return
        [
            .. manifest.Provides.Select(contract => found.TryGetValue(contract.Hash, out (string File, string Content) description) ? description
                : throw new ManifestException("MEL203", $"The contract {contract.Contract} {contract.Version} has changed after the build of the service. Build the service again.")),
        ];
    }
}
