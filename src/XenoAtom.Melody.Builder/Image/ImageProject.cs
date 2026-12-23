// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json;
using XenoAtom.Melody.Builder.Native;

namespace XenoAtom.Melody.Builder.Image;

/// <summary>A project that says what an image contains, such as <c>XenoAtom.Melody.Image</c>.</summary>
/// <param name="Path">The path of the project.</param>
/// <param name="AssemblyPath">The assembly with its targets and grants. It exists after the build.</param>
/// <param name="Services">The paths of the projects in its items <c>MelodyService</c> and <c>MelodyApp</c>. Their <c>service.json</c> tells what they are.</param>
internal sealed record ImageProject(string Path, string AssemblyPath, string[] Services)
{
    /// <summary>The property that an image project sets to <c>true</c>.</summary>
    internal const string MarkerProperty = "IsMelodyImage";

    private const string ServiceItem = "MelodyService";
    private const string AppItem = "MelodyApp";

    // Two references can spell the same path in a different way on Windows.
    private static readonly StringComparer s_pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Gets the image that a build uses when nobody chooses another one.</summary>
    /// <param name="repoRoot">The folder of the repository.</param>
    /// <param name="isDevelopment">Whether the paired PC can reach the machine. Nothing that leaves this PC has this door.</param>
    internal static string GetDefaultPath(string repoRoot, bool isDevelopment)
    {
        string name = isDevelopment ? "XenoAtom.Melody.Image.Development" : "XenoAtom.Melody.Image";
        return System.IO.Path.Combine(repoRoot, "src", name, $"{name}.csproj");
    }

    /// <summary>Gets the services and the apps of several images, each one once.</summary>
    internal static string[] GetServices(IEnumerable<ImageProject> images) => [.. images.SelectMany(static image => image.Services).Distinct(s_pathComparer)];

    /// <summary>Reads an image project and those that it extends. Nothing is built.</summary>
    /// <param name="path">The path of the project.</param>
    /// <param name="artifactsDirectory">The folder for the intermediate files of the build, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Ends the processes.</param>
    /// <returns>
    /// The projects, each one after those that it extends. The order comes from the references of the projects: the compiler writes no reference into an assembly
    /// that has only attributes.
    /// </returns>
    /// <exception cref="FileNotFoundException">A project does not exist.</exception>
    /// <exception cref="InvalidDataException">The project is not one of an image.</exception>
    internal static async Task<ImageProject[]> ReadAsync(string path, string? artifactsDirectory, CancellationToken cancellationToken)
    {
        string root = System.IO.Path.GetFullPath(path);
        if (!File.Exists(root)) throw new FileNotFoundException($"The image project '{root}' does not exist.", root);

        var projects = new Dictionary<string, Evaluation>(s_pathComparer);
        for (string[] next = [root]; next.Length > 0;)
        {
            Evaluation[] evaluations = await Task.WhenAll(next.Select(project => EvaluateAsync(project, artifactsDirectory, cancellationToken))).ConfigureAwait(false);
            foreach (Evaluation evaluation in evaluations) projects.Add(evaluation.Image.Path, evaluation);
            next = [.. evaluations.Where(static evaluation => evaluation.IsImage).SelectMany(static evaluation => evaluation.References).Distinct(s_pathComparer).Where(reference => !projects.ContainsKey(reference))];
        }
        if (!projects[root].IsImage) throw NotAnImage(root);

        var order = new List<ImageProject>();
        var visited = new HashSet<string>(s_pathComparer);
        Visit(root);
        return [.. order];

        void Visit(string project)
        {
            if (!visited.Add(project)) return;
            Evaluation evaluation = projects[project];
            if (!evaluation.IsImage)
            {
                // The library with the attributes, for example. Services would be lost without a word.
                if (evaluation.Image.Services.Length > 0) throw NotAnImage(project);
                return;
            }
            foreach (string reference in evaluation.References) Visit(reference);
            if (Array.Find(evaluation.Image.Services, static service => !File.Exists(service)) is { } missing) throw new FileNotFoundException($"The service '{missing}' of the image '{project}' does not exist.", missing);
            order.Add(evaluation.Image);
        }

        static InvalidDataException NotAnImage(string project) => new($"'{project}' is not the project of an image: it needs the property <{MarkerProperty}>true</{MarkerProperty}>.");
    }

    private static async Task<Evaluation> EvaluateAsync(string project, string? artifactsDirectory, CancellationToken cancellationToken)
    {
        string json = await NativeAotCrossBuilder.RunDotNetAsync(
            ["msbuild", project, "-nologo", $"-getItem:{ServiceItem}", $"-getItem:{AppItem}", "-getItem:ProjectReference", $"-getProperty:{MarkerProperty}", "-getProperty:TargetPath", .. NativeAotCrossBuilder.GetReleaseProperties(artifactsDirectory)],
            System.IO.Path.GetDirectoryName(project)!,
            cancellationToken).ConfigureAwait(false);
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement properties = document.RootElement.GetProperty("Properties"), items = document.RootElement.GetProperty("Items");
            bool isImage = string.Equals(properties.GetProperty(MarkerProperty).GetString(), "true", StringComparison.OrdinalIgnoreCase);
            string[] services = [.. GetPaths(items.GetProperty(ServiceItem)), .. GetPaths(items.GetProperty(AppItem))];
            return new Evaluation(new ImageProject(project, properties.GetProperty("TargetPath").GetString()!, services), GetPaths(items.GetProperty("ProjectReference")), isImage);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException)
        {
            throw new InvalidDataException($"MSBuild did not answer what the project '{project}' contains: {json}", exception);
        }

        static string[] GetPaths(JsonElement items) => [.. items.EnumerateArray().Select(static item => System.IO.Path.GetFullPath(item.GetProperty("FullPath").GetString()!))];
    }

    private sealed record Evaluation(ImageProject Image, string[] References, bool IsImage);
}
