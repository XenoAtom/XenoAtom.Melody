// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.IO;
using System.Linq;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace XenoAtom.Melody.Services.Build;

/// <summary>The MSBuild task of <c>Sdk.targets</c>: writes the <c>service.json</c> of a service or of an app.</summary>
public sealed class WriteServiceManifest : Task
{
    /// <summary>Gets or sets the compiled assembly of the service.</summary>
    [Required]
    public string Assembly { get; set; } = "";

    /// <summary>Gets or sets the assemblies that the compiler got.</summary>
    [Required]
    public ITaskItem[] References { get; set; } = [];

    /// <summary>Gets or sets the assemblies that the service brings along.</summary>
    public ITaskItem[] Libraries { get; set; } = [];

    /// <summary>Gets or sets the version of the project.</summary>
    [Required]
    public string Version { get; set; } = "";

    /// <summary>Gets or sets the project, for the errors.</summary>
    public string? Project { get; set; }

    /// <summary>Gets or sets the file to write.</summary>
    [Required]
    public string OutputFile { get; set; } = "";

    /// <inheritdoc />
    public override bool Execute()
    {
        try
        {
            using var reader = new ManifestReader(Assembly, References.Select(static item => item.ItemSpec), Libraries.Select(static item => item.ItemSpec));
            File.WriteAllText(OutputFile, reader.Read(Version, Path.GetFileName(Assembly)).ToJson());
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

    private void LogError(string code, string message) => Log.LogError(null, code, null, Project, 0, 0, 0, 0, "{0}", message);
}
