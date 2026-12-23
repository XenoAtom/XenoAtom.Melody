// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Xml.Linq;
using XenoAtom.Logging;
using XenoAtom.Melody.Builder.Disk;
using XenoAtom.Melody.Builder.Image;

namespace XenoAtom.Melody.Builder.Native;

/// <summary>The published programs of an image that run on the .NET of the machine.</summary>
/// <param name="SystemDirectory">The folder of <c>XenoAtom.Melody.System</c>.</param>
/// <param name="DemoAppDirectory">The folder of <c>XenoAtom.Melody.DemoApp</c>.</param>
/// <param name="ServiceDirectories">The folder of each service, in the order of the image.</param>
internal sealed record Stage2Output(string SystemDirectory, string DemoAppDirectory, string[] ServiceDirectories);

/// <summary>Builds the projects of an image, and publishes System, the demo app and the services.</summary>
/// <remarks>
/// Nearly all of them use the same libraries. Several <c>dotnet publish</c> at the same time would write the same files in <c>obj/</c>, so there is one MSBuild for all:
/// it builds each library once, and everything else in parallel. It also makes sure that a service has exactly the libraries of System, which the packer checks.
/// </remarks>
internal static class Stage2Publisher
{
    private const string ProjectFileName = "publish.proj";

    /// <summary>Builds and publishes everything. What is up to date is not compiled again.</summary>
    /// <param name="repoRoot">The folder of the repository.</param>
    /// <param name="outputDirectory">The folder for the result. What it contains is deleted.</param>
    /// <param name="images">The image and those that it extends. Their assemblies are built too.</param>
    /// <param name="architecture">The architecture of the machine.</param>
    /// <param name="artifactsDirectory">The folder for the intermediate files, or <see langword="null"/> to use <c>bin/</c> and <c>obj/</c> of the projects.</param>
    /// <param name="offline">Whether to use the packages of the last restore, without the network.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="cancellationToken">Ends the build.</param>
    internal static async Task<Stage2Output> PublishAsync(string repoRoot, string outputDirectory, ImageProject[] images, TargetArchitecture architecture, string? artifactsDirectory, bool offline, Logger logger, CancellationToken cancellationToken)
    {
        string root = Path.GetFullPath(outputDirectory);
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);

        string[] services = ImageProject.GetServices(images);
        var output = new Stage2Output(Path.Combine(root, "system"), Path.Combine(root, "demoapp"),
            [.. services.Select((service, i) => Path.Combine(root, "services", $"{i:D2}-{Path.GetFileNameWithoutExtension(service)}"))]);
        (string Project, string Directory)[] programs =
        [
            (Path.Combine(Path.GetFullPath(repoRoot), "src", "XenoAtom.Melody.System", "XenoAtom.Melody.System.csproj"), output.SystemDirectory),
            (Path.Combine(Path.GetFullPath(repoRoot), "src", "XenoAtom.Melody.DemoApp", "XenoAtom.Melody.DemoApp.csproj"), output.DemoAppDirectory),
            .. services.Zip(output.ServiceDirectories),
        ];
        foreach ((string project, string directory) in programs)
        {
            if (!File.Exists(project)) throw new FileNotFoundException($"Managed project not found: '{project}'.", project);
            Directory.CreateDirectory(directory);
        }

        string rid = NativeAotCrossBuilder.GetLinuxMuslRid(architecture);
        string publishProject = Path.Combine(root, ProjectFileName);
        CreateProject([.. images.Select(static image => image.Path)], programs, rid).Save(publishProject);

        logger.Info($"Publishing System, the demo app and {services.Length} service(s) ({rid})...");
        List<string> args = ["msbuild", publishProject, "-nologo", "-m", "-verbosity:quiet", .. NativeAotCrossBuilder.GetReleaseProperties(artifactsDirectory)];
        if (!offline) args.Add("-restore");
        await NativeAotCrossBuilder.RunDotNetAsync(args, root, cancellationToken).ConfigureAwait(false);
        return output;
    }

    /// <summary>Creates the project that builds the others.</summary>
    internal static XDocument CreateProject(string[] images, (string Project, string Directory)[] programs, string rid)
    {
        // Many processes start at the same time at the boot, on a few processors. Without precompiled code, each of them would compile the same libraries again.
        string runtime = $"RuntimeIdentifier={rid};PublishReadyToRun=true";
        string properties = $"{runtime};SelfContained=false;_IsPublishing=true";
        string[] all = [.. images, .. programs.Select(static program => program.Project)];
        return new XDocument(new XElement("Project", new XAttribute("DefaultTargets", "Publish"),
            new XElement("ItemGroup",
                images.Select(static image => new XElement("ImageProject", new XAttribute("Include", Escape(image)))),
                programs.Select(static program => new XElement("Program", new XAttribute("Include", Escape(program.Project)))),
                programs.Select(static program => new XElement("PublishedProgram", new XAttribute("Include", Escape(program.Project)),
                    new XAttribute("AdditionalProperties", $"PublishDir={Escape(program.Directory + Path.DirectorySeparatorChar)}")))),
            // One restore for all: several would write the files of the same libraries.
            new XElement("Target", new XAttribute("Name", "Restore"),
                CallMSBuild(Escape(all[0]), "Restore", $"{runtime};RestoreIgnoreFailedSources=true;RestoreGraphProjectInput={string.Join(';', all.Select(Escape))}")),
            new XElement("Target", new XAttribute("Name", "Publish"),
                CallMSBuild("@(Program)", "Build", properties),
                CallMSBuild("@(ImageProject)", "Build", null),
                // Without a build, because the folder is another property for each program: MSBuild would compile a library once for each of them, at the same time.
                CallMSBuild("@(PublishedProgram)", "Publish", $"{properties};NoBuild=true"))));

        static XElement CallMSBuild(string projects, string target, string? properties) =>
            new("MSBuild", new XAttribute("Projects", projects), new XAttribute("Targets", target), new XAttribute("BuildInParallel", "true"), properties is null ? null : new XAttribute("Properties", properties));

        // The characters with a meaning in MSBuild. % is the first one, because it is in the others.
        static string Escape(string text) => text.Replace("%", "%25").Replace(";", "%3B").Replace("$", "%24").Replace("@", "%40").Replace("'", "%27").Replace("(", "%28").Replace(")", "%29").Replace("*", "%2A").Replace("?", "%3F");
    }
}
