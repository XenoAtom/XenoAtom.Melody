// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace XenoAtom.Melody.Services;

/// <summary>
/// Changes the two files that tell .NET how to start a module, so that it runs with the shared framework of Melody. <see cref="T:XenoAtom.Melody.Services.ModuleFiles"/> does it for a machine, and
/// <c>dotnet pack</c> for a package. So this file is also compiled for .NET Standard 2.0.
/// </summary>
internal static class ModuleConfiguration
{
    /// <summary>The framework that a service can use besides, with Kestrel.</summary>
    internal const string AspNetCoreFramework = "Microsoft.AspNetCore.App";

    // Higher than each version of a real build. .NET takes the copy with the higher version, and with equal ones that of the framework, without a word.
    private const string ReplacingVersion = "65535.0.0.0";

    private static readonly JsonSerializerOptions s_indented = new() { WriteIndented = true };

    /// <summary>Gets whether the machine has no use for a file of a build. Melody starts <c>dotnet &lt;entry&gt;</c>, so this is the native program. An <c>.xml</c> beside an assembly is its documentation.</summary>
    /// <param name="path">The path below the folder of the module, with <c>/</c>.</param>
    /// <param name="name">The name of the entry assembly without <c>.dll</c>.</param>
    /// <param name="paths">All paths, without a difference between upper and lower case.</param>
    internal static bool IsOnlyForTheBuild(string path, string name, HashSet<string> paths) =>
        path == name || path.Equals($"{name}.exe", StringComparison.OrdinalIgnoreCase) || (HasExtension(path, ".xml") && paths.Contains($"{path.Substring(0, path.Length - 4)}.dll"));

    /// <summary>Gets whether a path ends with an extension, in upper or lower case.</summary>
    internal static bool HasExtension(string path, string extension) => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>Gets the frameworks that a <c>.runtimeconfig.json</c> names.</summary>
    /// <param name="options">Its object <c>runtimeOptions</c>.</param>
    internal static JsonNode?[] GetFrameworks(JsonObject options) => options["framework"] is { } single ? [single] : options["frameworks"] is JsonArray several ? [.. several] : [];

    /// <summary>Lets the module run with the framework of Melody instead of <c>Microsoft.NETCore.App</c>, and besides with <see cref="AspNetCoreFramework"/> when it names this one.</summary>
    /// <param name="content">The <c>.runtimeconfig.json</c> of the build.</param>
    /// <param name="framework">The name of the framework of Melody.</param>
    /// <param name="version">Its version.</param>
    /// <param name="rollForward">Which other versions of it can take its place.</param>
    /// <param name="rollForwardAspNetCore">Which other versions of ASP.NET Core can. Its patches come with the runtime of the machine, which is not the one of the build.</param>
    /// <exception cref="InvalidDataException">The module cannot run with the framework of Melody. The message tells why.</exception>
    /// <exception cref="JsonException">The file is not JSON.</exception>
    /// <exception cref="InvalidOperationException">A value has another type.</exception>
    internal static byte[] RewriteRuntimeConfig(byte[] content, string framework, string version, string rollForward, string rollForwardAspNetCore)
    {
        var root = JsonNode.Parse(content) as JsonObject;
        if (root?["runtimeOptions"] is not JsonObject options) throw new InvalidDataException("The .runtimeconfig.json has no object 'runtimeOptions'.");
        JsonNode?[] named = GetFrameworks(options);
        if (named.Length == 0) throw new InvalidDataException("The .runtimeconfig.json names no framework. A self-contained program cannot run with the framework of Melody.");

        var frameworks = new JsonArray(new JsonObject { ["name"] = framework, ["version"] = version, ["rollForward"] = rollForward });
        foreach (JsonNode? node in named)
        {
            string? name = (string?)node?["name"];
            if (name == "Microsoft.NETCore.App" || name == framework) continue;
            if (name != AspNetCoreFramework) throw new InvalidDataException($"The .runtimeconfig.json names the framework '{name}'. A program for Melody can only use Microsoft.NETCore.App and {AspNetCoreFramework}.");
            frameworks.Add((JsonNode)new JsonObject { ["name"] = name, ["version"] = (string?)node?["version"], ["rollForward"] = rollForwardAspNetCore });
        }

        // As the SDK writes them: one is an object, and only several are a list.
        options.Remove("framework");
        options.Remove("frameworks");
        options["tfm"] ??= "net11.0";
        options["rollForward"] = rollForward;
        if (frameworks.Count == 1) options["framework"] = frameworks[0]!.DeepClone();
        else options["frameworks"] = frameworks;
        return ToBytes(root);
    }

    /// <summary>Removes the assemblies that the framework provides, and lets .NET take those that replace one of the framework.</summary>
    /// <param name="content">The <c>.deps.json</c> of the build.</param>
    /// <param name="provided">The paths of the files that were left out, because the machine provides them.</param>
    /// <param name="replaced">The names of the files that the module has instead of those of the framework.</param>
    /// <exception cref="InvalidDataException">The file is not an object, or does not name a file that replaces one of the framework.</exception>
    /// <exception cref="JsonException">The file is not JSON.</exception>
    /// <exception cref="InvalidOperationException">A value has another type.</exception>
    internal static byte[] RewriteDeps(byte[] content, HashSet<string> provided, HashSet<string> replaced)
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
        if (notNamed.Count > 0) throw new InvalidDataException($"The .deps.json does not name {string.Join(", ", notNamed.OrderBy(static name => name, StringComparer.Ordinal))}, so .NET would use the copy of the shared framework instead.");
        return ToBytes(root);

        // Tells whether nothing is left of the library.
        bool RemoveProvided(JsonObject assets)
        {
            // The files for one platform, by their path, such as runtimes/linux-x64/native/libshared.so.
            string[] targets = [.. (assets["runtimeTargets"] as JsonObject ?? []).Select(static target => target.Key).Where(provided.Contains)];
            foreach (string target in targets) ((JsonObject)assets["runtimeTargets"]!).Remove(target);

            if (assets["runtime"] is not JsonObject { Count: > 0 } runtime) return targets.Length > 0 && IsEmpty(assets);
            foreach (KeyValuePair<string, JsonNode?> asset in runtime.ToArray())
            {
                string file = Path.GetFileName((string?)(asset.Value as JsonObject)?["localPath"] is { Length: > 0 } local ? local : asset.Key);
                if (provided.Contains(file))
                {
                    runtime.Remove(asset.Key);
                }
                else if (replaced.Contains(file))
                {
                    if (asset.Value is not JsonObject versions) runtime[asset.Key] = versions = [];
                    versions["assemblyVersion"] = ReplacingVersion;
                    versions["fileVersion"] = ReplacingVersion;
                    notNamed.Remove(file);
                }
            }
            if (runtime.Count == 0) assets.Remove("runtime");
            return IsEmpty(assets);
        }

        static bool IsEmpty(JsonObject assets) => assets.All(static group => group.Key == "dependencies" || group.Value is null or JsonObject { Count: 0 });

        static string GetName(string library) => library.Split('/')[0];
    }

    private static byte[] ToBytes(JsonObject root) => Encoding.UTF8.GetBytes(root.ToJsonString(s_indented));
}
