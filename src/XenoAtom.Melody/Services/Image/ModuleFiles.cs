// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Security.Cryptography;
using System.Text;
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
    public const string AspNetCoreFramework = "Microsoft.AspNetCore.App";

    // Higher than each version of a real build. .NET takes the copy with the higher version, and with equal ones that of the framework, without a word.
    private const string ReplacingVersion = "65535.0.0.0";

    private static readonly JsonSerializerOptions s_indented = new() { WriteIndented = true };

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
            // Melody starts "dotnet <entry>", so it does not need the native program of the build. An .xml beside an assembly is its documentation.
            if (path == name || path.Equals($"{name}.exe", StringComparison.OrdinalIgnoreCase)) continue;
            if (HasExtension(path, ".xml") && known.Contains($"{path[..^4]}.dll")) continue;
            if (HasExtension(path, ".pdb") && !options.IncludesSymbols) continue;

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

        files.RemoveAll(file => HasExtension(file.Path, ".pdb") && provided.Contains($"{file.Path[..^4]}.dll"));
        Change(runtimeConfig, content => RewriteRuntimeConfig(content, framework, options.RollForward));
        Change(deps, content => RewriteDeps(content, provided, replaced));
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
                && GetFrameworks(options).Any(static framework => (string?)framework?["name"] == AspNetCoreFramework);
        }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static JsonNode?[] GetFrameworks(JsonObject options) => options["framework"] is { } single ? [single] : options["frameworks"] is JsonArray several ? [.. several] : [];

    private static bool HasExtension(string path, string extension) => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase);

    private static UnixFileMode GetMode(string path) =>
        !OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0 ? ModuleFile.Executable : ModuleFile.Readable;

    /// <summary>Lets the module run with the framework of Melody instead of <c>Microsoft.NETCore.App</c>, and besides with <see cref="AspNetCoreFramework"/> when it names this one.</summary>
    private static byte[] RewriteRuntimeConfig(byte[] content, ModuleFramework framework, string rollForward)
    {
        var root = JsonNode.Parse(content) as JsonObject;
        if (root?["runtimeOptions"] is not JsonObject options) throw new InvalidDataException("The .runtimeconfig.json has no object 'runtimeOptions'.");
        JsonNode?[] named = GetFrameworks(options);
        if (named.Length == 0) throw new InvalidDataException("The .runtimeconfig.json names no framework. A self-contained program cannot run with the framework of Melody.");

        var frameworks = new JsonArray(new JsonObject { ["name"] = framework.Name, ["version"] = framework.Version, ["rollForward"] = rollForward });
        foreach (JsonNode? node in named)
        {
            string? name = (string?)node?["name"];
            if (name == "Microsoft.NETCore.App" || name == framework.Name) continue;
            if (name != AspNetCoreFramework) throw new InvalidDataException($"The .runtimeconfig.json names the framework '{name}'. A program for Melody can only use Microsoft.NETCore.App and {AspNetCoreFramework}.");
            // Its patches come with the runtime of the machine, which is not the one of the build.
            frameworks.Add((JsonNode)new JsonObject { ["name"] = name, ["version"] = (string?)node?["version"], ["rollForward"] = "LatestPatch" });
        }

        // As the SDK writes them: one is an object, and only several are a list.
        options.Remove("framework");
        options.Remove("frameworks");
        options["tfm"] = "net11.0";
        options["rollForward"] = rollForward;
        if (frameworks.Count == 1) options["framework"] = frameworks[0]!.DeepClone();
        else options["frameworks"] = frameworks;
        return ToBytes(root);
    }

    /// <summary>Removes the assemblies that the framework provides, and lets .NET take those that replace one of the framework.</summary>
    private static byte[] RewriteDeps(byte[] content, HashSet<string> provided, HashSet<string> replaced)
    {
        if (JsonNode.Parse(content) is not JsonObject root) throw new InvalidDataException("The .deps.json is not an object.");
        var removed = new HashSet<string>(StringComparer.Ordinal);
        var kept = new HashSet<string>(StringComparer.Ordinal);
        var notNamed = new HashSet<string>(replaced, StringComparer.OrdinalIgnoreCase);
        foreach (JsonObject libraries in (root["targets"] as JsonObject ?? []).Select(static target => target.Value).OfType<JsonObject>())
        {
            string[] gone = [.. libraries.Where(library => library.Value is JsonObject assets && RemoveProvided(assets)).Select(static library => library.Key)];
            foreach (string library in gone) libraries.Remove(library);
            removed.UnionWith(gone);
            kept.UnionWith(libraries.Select(static library => library.Key));

            // Nobody can depend on a library that is gone.
            string[] names = [.. gone.Select(GetName).Except(libraries.Select(static library => GetName(library.Key)), StringComparer.OrdinalIgnoreCase)];
            foreach (JsonObject assets in libraries.Select(static library => library.Value).OfType<JsonObject>())
            {
                if (assets["dependencies"] is not JsonObject dependencies) continue;
                foreach (string dependency in dependencies.Select(static dependency => dependency.Key).Where(name => names.Contains(name, StringComparer.OrdinalIgnoreCase)).ToArray()) dependencies.Remove(dependency);
                if (dependencies.Count == 0) assets.Remove("dependencies");
            }
        }
        if (root["libraries"] is JsonObject descriptions)
        {
            foreach (string library in removed.Except(kept)) descriptions.Remove(library);
        }
        if (notNamed.Count > 0) throw new InvalidDataException($"The .deps.json does not name {string.Join(", ", notNamed.Order(StringComparer.Ordinal))}, so .NET would use the copy of the shared framework instead.");
        return ToBytes(root);

        // Tells whether nothing is left of the library.
        bool RemoveProvided(JsonObject assets)
        {
            if (assets["runtime"] is not JsonObject { Count: > 0 } runtime) return false;
            foreach ((string path, JsonNode? asset) in runtime.ToArray())
            {
                string file = Path.GetFileName((string?)(asset as JsonObject)?["localPath"] is { Length: > 0 } local ? local : path);
                if (provided.Contains(file))
                {
                    runtime.Remove(path);
                }
                else if (replaced.Contains(file))
                {
                    if (asset is not JsonObject versions) runtime[path] = versions = [];
                    versions["assemblyVersion"] = ReplacingVersion;
                    versions["fileVersion"] = ReplacingVersion;
                    notNamed.Remove(file);
                }
            }
            if (runtime.Count == 0) assets.Remove("runtime");
            return assets.All(static group => group.Key == "dependencies" || group.Value is null or JsonObject { Count: 0 });
        }

        static string GetName(string library) => library.Split('/')[0];
    }

    private static byte[] ToBytes(JsonObject root) => Encoding.UTF8.GetBytes(root.ToJsonString(s_indented));
}
