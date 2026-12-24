// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Reflection;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Sdk.Tests;

/// <summary>
/// The settings of the services of Melody are published. The build compares a record only with a file that exists, and accepts another text of a description. So this finds a file that nobody has committed, and one
/// that is not up to date.
/// </summary>
[TestClass]
public sealed class PublishedSettingsTests
{
    [TestMethod]
    public void EachGroup_HasTheCommittedSchema()
    {
        var groups = new List<string>();
        var problems = new List<string>();
        foreach (string project in GetMetadata("ServiceProjects").Split(';'))
        {
            string folder = Path.GetDirectoryName(project)!, output = Path.Combine(GetMetadata("Configuration"), "net11.0");
            foreach (string group in ServiceManifest.Parse(File.ReadAllBytes(Path.Combine(folder, "bin", output, "service.json"))).Settings.Keys)
            {
                string file = $"{group}.schema.json", published = Path.Combine(folder, "contracts", file);
                string? problem = !File.Exists(published) ? "is missing" : Read(published) != Read(Path.Combine(folder, "obj", output, "jsonrpc", file)) ? "is not the schema of the record" : null;
                if (problem is not null) problems.Add($"'{published}' {problem}. Look at the change, and publish it: dotnet build {project} -p:UpdateContracts=true");
                groups.Add(group);
            }
        }

        Assert.AreEqual("", string.Join('\n', problems));
        Assert.IsNotEmpty(groups);

        static string Read(string path) => File.ReadAllText(path).ReplaceLineEndings("\n");
        static string GetMetadata(string key) => typeof(PublishedSettingsTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(attribute => attribute.Key == key).Value!;
    }
}
