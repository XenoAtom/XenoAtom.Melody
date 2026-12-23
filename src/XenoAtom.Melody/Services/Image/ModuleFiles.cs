// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XenoAtom.Melody.Services;

/// <summary>The shared framework of Melody, with which each program of the machine runs.</summary>
/// <param name="Name">Its name, such as <c>XenoAtom.Melody.App</c>.</param>
/// <param name="Version">Its version.</param>
/// <param name="Assemblies">The SHA-256 of each assembly by the name of its file, in lower case.</param>
public sealed record ModuleFramework(string Name, string Version, IReadOnlyDictionary<string, string> Assemblies);

/// <summary>A file of a module, as the machine gets it.</summary>
/// <param name="Path">The path below the folder of the module, with <c>/</c>.</param>
/// <param name="Content">The content.</param>
/// <param name="Mode">The permissions.</param>
public sealed record ModuleFile(string Path, byte[] Content, UnixFileMode Mode)
{
    /// <summary>The permissions of a file that is only read.</summary>
    public const UnixFileMode Readable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    /// <summary>The permissions of a program.</summary>
    public const UnixFileMode Executable = Readable | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    /// <summary>Computes the SHA-256 of the content.</summary>
    /// <returns>64 hexadecimal digits in lower case.</returns>
    public string ComputeSha256() => Convert.ToHexStringLower(SHA256.HashData(Content));
}

/// <summary>What <see cref="ModuleFiles.Read"/> does with the files of a module.</summary>
public sealed record ModuleReadOptions
{
    /// <summary>Gets the <c>rollForward</c> for the framework of Melody: <c>Disable</c> for what belongs to a generation, <c>LatestPatch</c> for an application.</summary>
    public string RollForward { get; init; } = "LatestPatch";

    /// <summary>
    /// Gets whether the module can have another build of an assembly of the framework, which it then uses instead. Otherwise that is a mistake, because each module of an image is built together
    /// with the framework.
    /// </summary>
    public bool ReplacesFramework { get; init; }

    /// <summary>Gets whether the symbols are included, for the line numbers in a stack trace.</summary>
    public bool IncludesSymbols { get; init; }
}

/// <summary>
/// Prepares the output of a build, of a service or of another program that depends on a framework, for the machine. What the shared framework of Melody has is left out, and the module runs with
/// this framework instead of <c>Microsoft.NETCore.App</c>.
/// </summary>
public static class ModuleFiles
{
    /// <summary>The framework that a service can use besides, with Kestrel.</summary>
    public const string AspNetCoreFramework = ModuleConfiguration.AspNetCoreFramework;

    /// <summary>Reads the files of a module and changes them.</summary>
    /// <param name="folder">The output of the build or of <c>dotnet publish</c>.</param>
    /// <param name="entry">The assembly that starts, in this folder.</param>
    /// <param name="framework">The framework of the machine.</param>
    /// <param name="options">What else to do.</param>
    /// <returns>The files, sorted by their path.</returns>
    /// <exception cref="ArgumentException">An argument is empty, or <paramref name="entry"/> is not the name of an assembly.</exception>
    /// <exception cref="DirectoryNotFoundException">The folder does not exist.</exception>
    /// <exception cref="InvalidDataException">The folder has no complete module, or one that cannot run with this framework. The message tells why.</exception>
    public static List<ModuleFile> Read(string folder, string entry, ModuleFramework framework, ModuleReadOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry);
        ArgumentNullException.ThrowIfNull(framework);
        ArgumentNullException.ThrowIfNull(options);
        if (!entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || entry.AsSpan().ContainsAny('/', '\\')) throw new ArgumentException($"'{entry}' has to be the name of a '.dll' without a path.", nameof(entry));
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException($"The folder of the module does not exist: '{folder}'.");
        if (framework.Assemblies.ContainsKey(entry)) throw new InvalidDataException($"'{entry}' cannot start, because the shared framework {framework.Name} {framework.Version} has an assembly with the same name.");

        string name = entry[..^4], runtimeConfig = $"{name}.runtimeconfig.json", deps = $"{name}.deps.json";
        foreach (string required in new[] { entry, runtimeConfig, deps })
        {
            var file = new FileInfo(Path.Combine(folder, required));
            if (!file.Exists || file.Length == 0) throw new InvalidDataException($"'{folder}' is not complete: '{required}' {(file.Exists ? "is empty" : "is missing")}. It has to be the output of a build of a program that depends on a framework.");
        }

        string[] paths = [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(path => Path.GetRelativePath(folder, path).Replace('\\', '/')).Order(StringComparer.Ordinal)];
        var known = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        var provided = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var replaced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<ModuleFile>();
        foreach (string path in paths)
        {
            if (ModuleConfiguration.IsOnlyForTheBuild(path, name, known)) continue;
            if (ModuleConfiguration.HasExtension(path, ".pdb") && !options.IncludesSymbols) continue;

            var file = new ModuleFile(path, File.ReadAllBytes(Path.Combine(folder, path)), GetMode(Path.Combine(folder, path)));
            if (framework.Assemblies.TryGetValue(path, out string? expected))
            {
                string actual = file.ComputeSha256();
                if (actual == expected)
                {
                    provided.Add(path);
                    continue;
                }
                if (!options.ReplacesFramework)
                {
                    throw new InvalidDataException($"'{path}' in '{folder}' is not the one of the shared framework {framework.Name} {framework.Version}: its SHA-256 is {actual}, and the framework has {expected}. " +
                        "Build the module again together with the system.");
                }
                replaced.Add(path);
            }
            files.Add(file);
        }

        files.RemoveAll(file => ModuleConfiguration.HasExtension(file.Path, ".pdb") && provided.Contains($"{file.Path[..^4]}.dll"));
        Change(runtimeConfig, content => ModuleConfiguration.RewriteRuntimeConfig(content, framework.Name, framework.Version, options.RollForward, "LatestPatch"));
        Change(deps, content => ModuleConfiguration.RewriteDeps(content, provided, replaced));
        return files;

        void Change(string path, Func<byte[], byte[]> change)
        {
            int index = files.FindIndex(file => file.Path == path);
            if (index < 0) throw new InvalidDataException($"'{folder}' is not complete: '{path}' is missing.");
            try
            {
                files[index] = files[index] with { Content = change(files[index].Content) };
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException)
            {
                throw new InvalidDataException($"'{path}' in '{folder}' cannot be read: {exception.Message}", exception);
            }
        }
    }

    /// <summary>Finds out whether a program needs <see cref="AspNetCoreFramework"/> on the machine.</summary>
    /// <param name="folder">The output of the build or of <c>dotnet publish</c>.</param>
    /// <param name="entry">The assembly that starts, in this folder.</param>
    /// <returns>Whether its <c>.runtimeconfig.json</c> names the framework. <see cref="Read"/> tells what is wrong with a program that has none.</returns>
    /// <exception cref="ArgumentException">An argument is empty.</exception>
    public static bool UsesAspNetCore(string folder, string entry)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        ArgumentException.ThrowIfNullOrWhiteSpace(entry);
        try
        {
            return JsonNode.Parse(File.ReadAllBytes(Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(entry)}.runtimeconfig.json")))?["runtimeOptions"] is JsonObject options
                && ModuleConfiguration.GetFrameworks(options).Any(static framework => (string?)framework?["name"] == AspNetCoreFramework);
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static UnixFileMode GetMode(string path) =>
        !OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0 ? ModuleFile.Executable : ModuleFile.Readable;
}
