// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.IO;
using System.Linq;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace XenoAtom.Melody.Services.Build;

/// <summary>The MSBuild task of <c>Pack.targets</c>: writes the files that a machine needs of a service, for its package.</summary>
public sealed class PrepareServicePackage : Task
{
    /// <summary>Gets or sets the files of the program, as <c>dotnet publish</c> would write them. <c>RelativePath</c> is the path below its folder.</summary>
    [Required]
    public ITaskItem[] Files { get; set; } = [];

    /// <summary>Gets or sets the <c>service.json</c> of the build.</summary>
    [Required]
    public string Manifest { get; set; } = "";

    /// <summary>Gets or sets the file with the names of the assemblies and native libraries that each machine has, one on each line.</summary>
    [Required]
    public string FrameworkList { get; set; } = "";

    /// <summary>Gets or sets the id of the package. An empty one is replaced by the id of the service.</summary>
    [Output]
    public string? PackageId { get; set; }

    /// <summary>Gets or sets the name of the assembly.</summary>
    [Required]
    public string AssemblyName { get; set; } = "";

    /// <summary>Gets or sets the version of the package.</summary>
    [Required]
    public string PackageVersion { get; set; } = "";

    /// <summary>Gets or sets the project, for the errors.</summary>
    public string? Project { get; set; }

    /// <summary>Gets or sets the folder for the files. What it contains is deleted.</summary>
    [Required]
    public string OutputFolder { get; set; } = "";

    /// <summary>Gets the files with their <c>PackagePath</c>.</summary>
    [Output]
    public ITaskItem[] PackageFiles { get; private set; } = [];

    /// <inheritdoc />
    public override bool Execute()
    {
        try
        {
            if (!File.Exists(Manifest)) throw new ManifestException("MEL203", $"The service was not built: '{Manifest}' does not exist. Build it first with the same configuration, or pack it without --no-build.");
            ServiceManifest manifest = ServiceManifest.Parse(File.ReadAllBytes(Manifest));
            PackageId = ServicePackage.GetId(manifest.Id, PackageId, AssemblyName);
            ServicePackage.CheckVersion(manifest.Version, PackageVersion);
            PackageFiles =
            [
                .. ServicePackage.Write(Manifest, Files.Select(static file => (file.GetMetadata("RelativePath"), file.ItemSpec)), File.ReadAllLines(FrameworkList), OutputFolder).Select(path =>
                {
                    // NuGet takes a path with / at the end as a folder, whatever the file is called.
                    var item = new TaskItem(Escape(Path.Combine(OutputFolder, path)));
                    item.SetMetadata("PackagePath", Escape($"melody/{path.Substring(0, path.LastIndexOf('/') + 1)}"));
                    return item;
                }),
            ];
        }
        catch (ManifestException exception)
        {
            LogError(exception.Code, exception.Message);
        }
        catch (InvalidDataException exception)
        {
            LogError("MEL102", exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            Log.LogErrorFromException(exception);
        }
        return !Log.HasLoggedErrors;
    }

    // MSBuild reads %41 as A.
    private static string Escape(string path) => path.Replace("%", "%25");

    private void LogError(string code, string message) => Log.LogError(null, code, null, Project, 0, 0, 0, 0, "{0}", message);
}
