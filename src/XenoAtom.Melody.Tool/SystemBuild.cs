// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.Tool;

/// <summary>Builds System from the sources of Melody.</summary>
internal static class SystemBuild
{
    /// <summary>Builds System and the services of the image with the builder command <c>generation</c>.</summary>
    /// <param name="folder">A folder in the sources.</param>
    /// <param name="tell">Gets each line that the build writes, except its errors, which are in the exception.</param>
    /// <param name="cancellationToken">Ends the build.</param>
    /// <returns>The folder to deploy.</returns>
    /// <exception cref="MelodyDeviceException">There are no sources, or the build has failed.</exception>
    public static async Task<string> RunAsync(string folder, Action<string> tell, CancellationToken cancellationToken)
    {
        string root = FindRoot(folder) ?? throw new MelodyDeviceException($"The folder '{folder}' is not in the sources of Melody.", "Go there, or give the output of the builder command 'generation'.");
        string output = Path.Combine(root, "out", "deploy");
        // The builder has a folder of its own here: the one that runs the machine locks its files on Windows.
        string[] arguments = ["run", "--project", Path.Combine(root, "src", "XenoAtom.Melody.Builder"), "-c", "Release", "--no-launch-profile", "--artifacts-path", Path.Combine(root, "out", "deploy-builder"), "--", "generation", "--out", output];
        await DotnetCommand.RunAsync(root, arguments, tell, "System was not built. The machine runs as before.", "Correct the errors, and deploy it again.", cancellationToken);
        return output;
    }

    private static string? FindRoot(string folder)
    {
        for (string? current = Path.GetFullPath(folder); current is not null; current = Path.GetDirectoryName(current))
        {
            if (File.Exists(Path.Combine(current, "substrate.lock.json")) && Directory.Exists(Path.Combine(current, "src", "XenoAtom.Melody.Builder"))) return current;
        }
        return null;
    }
}
