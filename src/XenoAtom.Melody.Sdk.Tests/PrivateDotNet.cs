// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace XenoAtom.Melody.Sdk.Tests;

/// <summary>A copy of the .NET that runs these tests, which can have shared frameworks of its own, as a machine with Melody has. <see cref="Dispose"/> deletes it.</summary>
internal sealed class PrivateDotNet : IDisposable
{
    private const string AspNetCore = "Microsoft.AspNetCore.App";

    private readonly string _version;

    public PrivateDotNet()
    {
        Folder = Directory.CreateTempSubdirectory("melody-dotnet-").FullName;
        string runtime = Path.TrimEndingDirectorySeparator(RuntimeEnvironment.GetRuntimeDirectory()), installed = Path.GetFullPath("../../..", runtime);
        _version = Path.GetFileName(runtime);
        foreach (string folder in new[] { runtime, Path.Combine(installed, "shared", AspNetCore, _version), Path.Combine(installed, "host", "fxr", _version) })
        {
            string target = Directory.CreateDirectory(Path.Combine(Folder, Path.GetRelativePath(installed, folder))).FullName;
            foreach (string file in Directory.EnumerateFiles(folder)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
        }
        string program = OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet";
        Program = Path.Combine(Folder, program);
        File.Copy(Path.Combine(installed, program), Program);
    }

    /// <summary>Gets the folder, for <c>DOTNET_ROOT</c>.</summary>
    public string Folder { get; }

    /// <summary>Gets the program <c>dotnet</c>.</summary>
    public string Program { get; }

    /// <summary>Adds a shared framework on top of <c>Microsoft.NETCore.App</c>.</summary>
    /// <param name="name">The name.</param>
    /// <param name="version">The version. A framework can have several.</param>
    /// <param name="assemblies">The files.</param>
    /// <returns>The folder of the framework.</returns>
    public string AddFramework(string name, string version, params IEnumerable<string> assemblies)
    {
        string folder = Directory.CreateDirectory(Path.Combine(Folder, "shared", name, version)).FullName;
        var runtime = new JsonObject();
        foreach (string assembly in assemblies)
        {
            string file = Path.GetFileName(assembly), number = AssemblyName.GetAssemblyName(assembly).Version!.ToString();
            File.Copy(assembly, Path.Combine(folder, file));
            runtime[file] = new JsonObject { ["assemblyVersion"] = number, ["fileVersion"] = number };
        }
        const string target = ".NETCoreApp,Version=v11.0";
        var deps = new JsonObject
        {
            ["runtimeTarget"] = new JsonObject { ["name"] = target, ["signature"] = "" },
            ["targets"] = new JsonObject { [target] = new JsonObject { ["Shared/1.0.0"] = new JsonObject { ["runtime"] = runtime } } },
            ["libraries"] = new JsonObject { ["Shared/1.0.0"] = new JsonObject { ["type"] = "package", ["serviceable"] = true, ["sha512"] = "" } },
        };
        File.WriteAllText(Path.Combine(folder, $"{name}.deps.json"), deps.ToJsonString());
        File.WriteAllText(Path.Combine(folder, $"{name}.runtimeconfig.json"), $$$$"""{"runtimeOptions":{"tfm":"net11.0","rollForward":"LatestPatch","framework":{"name":"Microsoft.NETCore.App","version":"{{{{_version}}}}"}}}""");
        return folder;
    }

    public void Dispose() => Directory.Delete(Folder, recursive: true);
}
