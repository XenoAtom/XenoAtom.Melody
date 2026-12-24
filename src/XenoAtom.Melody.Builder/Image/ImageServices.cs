// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Builder.Image;

/// <summary>The services and the apps of an image: the two files that System reads, and the published programs.</summary>
/// <param name="Plan">The content of <c>boot-plan.json</c>.</param>
/// <param name="Policy">The content of <c>policy.json</c>.</param>
/// <param name="Directories">The folder with the published files of each service, by its id.</param>
internal sealed record ImageServices(BootPlan Plan, ServicePolicy Policy, IReadOnlyDictionary<string, string> Directories)
{
    /// <summary>Gets what the image should do in another way although it works, see <see cref="BootPlanResult.Warnings"/>.</summary>
    internal string[] Warnings { get; init; } = [];

    /// <summary>The folder of the services beside System.</summary>
    internal const string FolderName = "services";

    /// <summary>Reads what was built, and checks it.</summary>
    /// <param name="images">The images, each one after those that it extends.</param>
    /// <param name="serviceDirectories">The folder with the published files of each service.</param>
    /// <param name="logger">Hears what the image does without, and what it should do in another way.</param>
    /// <param name="cancellationToken">Ends the process that asks for the last commit.</param>
    /// <exception cref="InvalidDataException">The image has mistakes. The message has all of them.</exception>
    internal static async Task<ImageServices> ReadAsync(IReadOnlyList<ImageProject> images, IEnumerable<string> serviceDirectories, Logger logger, CancellationToken cancellationToken)
    {
        ImageServices services = Create(images.Aggregate(new ImageDeclaration(), static (image, extension) => image.Add(ImageDeclarationReader.Read(extension.AssemblyPath))), serviceDirectories);
        foreach (string warning in services.Warnings) logger.Warn(warning);
        DateTimeOffset time = await SourceTime.ReadAsync(images[^1].Path, Environment.GetEnvironmentVariable(SourceTime.Variable), logger, cancellationToken).ConfigureAwait(false);
        return services with { Plan = services.Plan with { ImageTime = time } };
    }

    /// <summary>Makes the plan of an image, and checks it.</summary>
    /// <param name="image">The targets and the grants.</param>
    /// <param name="serviceDirectories">The folder with the published files of each service.</param>
    /// <exception cref="InvalidDataException">The image has mistakes. The message has all of them.</exception>
    internal static ImageServices Create(ImageDeclaration image, IEnumerable<string> serviceDirectories)
    {
        (ServiceEntry Entry, string Directory)[] services = [.. serviceDirectories.Select(static directory => (ReadEntry(directory), directory))];
        BootPlanResult result = BootPlanBuilder.Build(image, services.Select(static service => service.Entry));
        if (result.Errors.Length > 0) throw new InvalidDataException($"The image cannot be built:{Environment.NewLine}{string.Join(Environment.NewLine, result.Errors.Select(static error => error.ToString()))}");
        return new ImageServices(result.Plan!, result.Policy!, services.ToDictionary(static service => service.Entry.Id, static service => service.Directory, StringComparer.Ordinal)) { Warnings = result.Warnings };
    }

    private static ServiceEntry ReadEntry(string directory)
    {
        string path = Path.Combine(directory, ServiceManifest.FileName);
        if (!File.Exists(path)) throw new InvalidDataException($"'{directory}' has no {ServiceManifest.FileName}. Its project needs the SDK XenoAtom.Melody.Sdk and <OutputType>MelodyService</OutputType>, or MelodyApp for an app.");
        try
        {
            ServiceManifest manifest = ServiceManifest.Parse(File.ReadAllBytes(path));
            return new ServiceEntry { Path = $"{FolderName}/{manifest.Id}", Manifest = manifest };
        }
        catch (InvalidDataException exception)
        {
            throw new InvalidDataException($"'{path}': {exception.Message}", exception);
        }
    }
}
