// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;

namespace XenoAtom.Melody.Tool;

/// <summary>Builds System or a whole image from the sources of Melody.</summary>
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
        string root = FindRoot(folder, "generation");
        string output = Path.Combine(root, "out", "deploy");
        await RunBuilderAsync(root, ["generation", "--out", output], tell, "System was not built. The machine runs as before.", "Correct the errors, and deploy it again.", cancellationToken);
        return output;
    }

    /// <summary>Builds a whole image with the builder command <c>dev</c>, for the machine that gets it.</summary>
    /// <param name="folder">A folder in the sources.</param>
    /// <param name="device">The machine. Its image tells whether it needs the drivers of real machines.</param>
    /// <param name="tell">Gets each line that the build writes, except its errors, which are in the exception.</param>
    /// <param name="cancellationToken">Ends the build.</param>
    /// <returns>The folder with the image.</returns>
    /// <exception cref="MelodyDeviceException">There are no sources, the build has failed, or the machine has no copies of the system.</exception>
    public static async Task<string> BuildImageAsync(string folder, MelodyDevice device, Action<string> tell, CancellationToken cancellationToken)
    {
        string root = FindRoot(folder, "dev --no-run");
        SystemVersions system = await device.GetSystemAsync(cancellationToken);
        bool hasHardware = Array.Exists(system.Copies, copy => copy.Copy == system.Running && copy.HasHardware);
        string output = Path.Combine(root, "out", hasHardware ? "update-hardware" : "update");
        await RunBuilderAsync(root, ["dev", "--no-run", "--out", output, .. (string[])(hasHardware ? ["--hardware"] : [])], tell, "The image was not built. The machine runs as before.", "Correct the errors, and update it again.", cancellationToken);
        return output;
    }

    // The builder has a folder of its own here: the one that runs the machine locks its files on Windows.
    private static Task RunBuilderAsync(string root, string[] arguments, Action<string> tell, string failure, string nextStep, CancellationToken cancellationToken) =>
        DotnetCommand.RunAsync(root, ["run", "--project", Path.Combine(root, "src", "XenoAtom.Melody.Builder"), "-c", "Release", "--no-launch-profile", "--artifacts-path", Path.Combine(root, "out", "deploy-builder"), "--", .. arguments], tell, failure, nextStep, cancellationToken);

    private static string FindRoot(string folder, string command)
    {
        for (string? current = Path.GetFullPath(folder); current is not null; current = Path.GetDirectoryName(current))
        {
            if (File.Exists(Path.Combine(current, "substrate.lock.json")) && Directory.Exists(Path.Combine(current, "src", "XenoAtom.Melody.Builder"))) return current;
        }
        throw new MelodyDeviceException($"The folder '{folder}' is not in the sources of Melody.", $"Go there, or give the output of the builder command '{command}'.");
    }
}
