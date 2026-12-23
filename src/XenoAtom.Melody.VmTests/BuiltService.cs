// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;

namespace XenoAtom.Melody.VmTests;

/// <summary>
/// The output of the build of a service, as a developer has it. A test changes a copy of it, which is a new version without the time of another build.
/// </summary>
internal static class BuiltService
{
    /// <summary>
    /// Copies the output of a project.
    /// </summary>
    /// <param name="project">The project. It is a <c>DeployedServiceProject</c> of the project of the boot tests.</param>
    /// <param name="name">The name of the new folder, in the folder of the test.</param>
    /// <returns>The new folder.</returns>
    public static string Copy(string project, string name)
    {
        var folder = Directory.CreateDirectory(Path.Combine(VmTestFolder.Current.Path, name)).FullName;
        foreach (var file in Directory.EnumerateFiles(GetOutput(project))) File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        return folder;
    }

    /// <summary>
    /// Gets the output of a project, which was built with the boot tests.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <returns>The folder.</returns>
    public static string GetOutput(string project)
    {
        var own = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)); // src/<project>/bin/<configuration>/<framework>
        return Path.Combine(own.Parent!.Parent!.Parent!.Parent!.FullName, project, "bin", own.Parent.Name, own.Name);
    }

    /// <summary>
    /// Gets the command <c>melody</c>, which <c>dotnet exec</c> runs.
    /// </summary>
    public static string GetTool() => Path.Combine(GetOutput("XenoAtom.Melody.Tool"), "melody.dll");

    /// <summary>
    /// Replaces a text in an assembly.
    /// </summary>
    /// <param name="path">The assembly.</param>
    /// <param name="text">The text. The assembly has it once.</param>
    /// <param name="replacement">Another one with the same length.</param>
    public static void ReplaceText(string path, string text, string replacement)
    {
        Assert.AreEqual(text.Length, replacement.Length);
        var content = File.ReadAllBytes(path);
        ReadOnlySpan<byte> old = Encoding.Unicode.GetBytes(text);
        var index = content.AsSpan().IndexOf(old);
        Assert.IsGreaterThanOrEqualTo(0, index, $"{path} does not contain '{text}'.");
        Assert.AreEqual(index, content.AsSpan().LastIndexOf(old));
        Encoding.Unicode.GetBytes(replacement).CopyTo(content, index);
        File.WriteAllBytes(path, content);
    }

    /// <summary>
    /// Gives an assembly another module version id, which a compiler does for each change.
    /// </summary>
    /// <param name="path">The assembly.</param>
    /// <returns>The new id.</returns>
    public static Guid ChangeModuleId(string path)
    {
        var content = File.ReadAllBytes(path);
        Guid old;
        using (var assembly = new PEReader(new MemoryStream(content)))
        {
            var metadata = assembly.GetMetadataReader();
            old = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
        }
        var id = Guid.NewGuid();
        id.ToByteArray().CopyTo(content, content.AsSpan().IndexOf(old.ToByteArray()));
        File.WriteAllBytes(path, content);
        return id;
    }
}
