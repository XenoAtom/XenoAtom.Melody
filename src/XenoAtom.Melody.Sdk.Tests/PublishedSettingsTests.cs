// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Reflection;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Sdk.Tests;

/// <summary>
/// The settings of Melody are published: those of its services, and those of the machine itself, which are among the contracts. The build compares a record only with a file that exists, and accepts another
/// text of a description. So this finds a file that nobody has committed, and one that is not up to date.
/// </summary>
[TestClass]
public sealed class PublishedSettingsTests
{
    private const string Extension = ".schema.json";

    private static readonly string s_output = Path.Combine(GetMetadata("Configuration"), "net11.0");

    [TestMethod]
    public void EachGroupOfAService_HasTheCommittedSchema()
    {
        var problems = new List<string>();
        int count = 0;
        foreach (string project in GetMetadata("ServiceProjects").Split(';'))
        {
            string[] groups = [.. ServiceManifest.Parse(File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(project)!, "bin", s_output, "service.json"))).Settings.Keys];
            problems.AddRange(FindProblems(project, groups, ""));
            count += groups.Length;
        }

        Assert.AreEqual("", string.Join('\n', problems));
        Assert.IsGreaterThan(0, count);
    }

    /// <summary>A project with contracts has no service that lists its groups.</summary>
    [TestMethod]
    public void EachGroupOfTheContracts_HasTheCommittedSchema()
    {
        string project = GetMetadata("ContractsProject");
        string[] groups = [.. Directory.EnumerateFiles(GetGenerated(project), $"*{Extension}").Select(static path => Path.GetFileName(path)[..^Extension.Length])];
        Assert.AreEqual("", string.Join('\n', FindProblems(project, groups, $" Keep only the files that end with {Extension}: the build writes the contracts too, which are not published here.")));
        Assert.AreSequenceEqual(["melody.machine"], groups);
    }

    private static IEnumerable<string> FindProblems(string project, string[] groups, string hint)
    {
        string folder = Path.Combine(Path.GetDirectoryName(project)!, "contracts");
        // The settings page reads every published schema, including one left behind after a group was removed.
        foreach (string file in Directory.Exists(folder) ? Directory.EnumerateFiles(folder, $"*{Extension}") : [])
        {
            if (!groups.Contains(Path.GetFileName(file)[..^Extension.Length], StringComparer.Ordinal))
                yield return $"'{file}' is published, but '{project}' declares no such group. Check whether the schema should be removed.";
        }
        foreach (string group in groups)
        {
            string file = $"{group}{Extension}", published = Path.Combine(folder, file);
            string? problem = !File.Exists(published) ? "is missing" : Read(published) != Read(Path.Combine(GetGenerated(project), file)) ? "is not the schema of the record" : null;
            if (problem is not null) yield return $"'{published}' {problem}. Look at the change, and publish it: dotnet build {project} -p:UpdateContracts=true{hint}";
        }

        static string Read(string path) => File.ReadAllText(path).ReplaceLineEndings("\n");
    }

    private static string GetGenerated(string project) => Path.Combine(Path.GetDirectoryName(project)!, "obj", s_output, "jsonrpc");

    private static string GetMetadata(string key) => typeof(PublishedSettingsTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(attribute => attribute.Key == key).Value!;
}
