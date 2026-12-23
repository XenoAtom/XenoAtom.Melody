// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;
using XenoAtom.Melody.SystemHost;

namespace XenoAtom.Melody.System.Tests;

[TestClass]
public sealed class SystemServicesTests
{
    [TestMethod]
    [DataRow(true, true, "bin/gen-built")]
    [DataRow(true, false, "bin/gen-built")]
    [DataRow(false, true, "image/gen-os")]
    [DataRow(false, false, null)]
    [DataRow(false, null, null)]
    public void Services_ComeFromTheGenerationOrFromTheImage(bool ofGeneration, bool? ofImage, string? expected)
    {
        string root = Directory.CreateTempSubdirectory("melody-services-").FullName;
        try
        {
            string generation = CreateGeneration("bin/gen-built", ofGeneration);
            if (ofImage is { } hasServices) CreateGeneration("image/gen-os", hasServices);
            var generations = new GenerationStore(Path.Combine(root, "bin"));
            generations.UseImage(Path.Combine(root, "image"));

            string? found = SystemServices.FindServices(generation, generations);
            Assert.AreEqual(expected, found is null ? null : Path.GetRelativePath(root, found).Replace('\\', '/'));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        string CreateGeneration(string name, bool hasServices)
        {
            string folder = Directory.CreateDirectory(Path.Combine(root, name)).FullName;
            if (hasServices) File.WriteAllText(Path.Combine(folder, BootPlan.FileName), "{}");
            return folder;
        }
    }
}
