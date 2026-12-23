// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Services.Tests;

/// <summary>What the tests with sockets need.</summary>
internal static class LinuxOnly
{
    internal static void Require()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget) Assert.Inconclusive("Needs Linux.");
    }

    /// <summary>Gets what the descriptors of this process point to.</summary>
    internal static string[] GetDescriptors()
    {
        var targets = new List<string>();
        foreach (string path in Directory.GetFiles("/proc/self/fd"))
        {
            try
            {
                // The runtime opens assemblies and their symbols when it needs them.
                if (File.ResolveLinkTarget(path, returnFinalTarget: false) is { } target && target.Extension is not (".dll" or ".pdb")) targets.Add($"{Path.GetFileName(path)} {target.Name}");
            }
            catch (FileNotFoundException)
            {
                // Another thread has closed it since the enumeration, so it is not open.
            }
        }
        return [.. targets];
    }
}
