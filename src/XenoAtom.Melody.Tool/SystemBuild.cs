// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.Tool;

/// <summary>Builds System or a whole image from the sources of Melody.</summary>
internal static class SystemBuild
{
    /// <summary>Builds System and the services of the image with the builder command <c>generation</c>.</summary>
    /// <param name="folder">A folder in the sources.</param>
    /// <param name="device">The machine that gets it. It can have another architecture than this PC.</param>
    /// <param name="tell">Gets each line that the build writes, except its errors, which are in the exception.</param>
    /// <param name="cancellationToken">Ends the build.</param>
    /// <returns>The folder to deploy.</returns>
    /// <exception cref="MelodyDeviceException">There are no sources, or the build has failed.</exception>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    public static async Task<string> RunAsync(string folder, MelodyDevice device, Action<string> tell, CancellationToken cancellationToken)
    {
        string root = FindRoot(folder, "generation");
        string output = Path.Combine(root, "out", "deploy");
        await RunBuilderAsync(root, ["generation", "--out", output, .. await GetArchitectureAsync(device, cancellationToken)], tell, "System was not built. The machine runs as before.", "Correct the errors, and deploy it again.", cancellationToken);
        return output;
    }

    /// <summary>Builds a whole image with the builder command <c>dev</c>, for the machine that gets it.</summary>
    /// <param name="folder">A folder in the sources.</param>
    /// <param name="device">The machine. It tells its architecture, and its image whether it needs the drivers of real machines.</param>
    /// <param name="tell">Gets each line that the build writes, except its errors, which are in the exception.</param>
    /// <param name="cancellationToken">Ends the build.</param>
    /// <returns>The folder with the image.</returns>
    /// <exception cref="MelodyDeviceException">There are no sources, the build has failed, or the machine has no copies of the system.</exception>
    /// <exception cref="JsonRpcException">The machine does not answer.</exception>
    public static async Task<string> BuildImageAsync(string folder, MelodyDevice device, Action<string> tell, CancellationToken cancellationToken)
    {
        string root = FindRoot(folder, "dev --no-run");
        SystemVersions system = await device.GetSystemAsync(cancellationToken);
        bool hasHardware = Array.Exists(system.Copies, copy => copy.Copy == system.Running && copy.HasHardware);
        string output = Path.Combine(root, "out", hasHardware ? "update-hardware" : "update");
        await RunBuilderAsync(root, ["dev", "--no-run", "--out", output, .. await GetArchitectureAsync(device, cancellationToken), .. (string[])(hasHardware ? ["--hardware"] : [])], tell, "The image was not built. The machine runs as before.", "Correct the errors, and update it again.", cancellationToken);
        return output;
    }

    /// <summary>Builds the image of a stick with the builder command <c>usb</c>, with the pairing in it.</summary>
    /// <param name="folder">A folder in the sources.</param>
    /// <param name="pairing">The pairing of the machine with this PC.</param>
    /// <param name="replaces">Whether an image for the same name can be there. It stays until the new one is complete.</param>
    /// <param name="tell">Gets each line that the build writes, except its errors, which are in the exception.</param>
    /// <param name="cancellationToken">Ends the build.</param>
    /// <returns>The file to write to the stick.</returns>
    /// <exception cref="MelodyDeviceException">There are no sources, the file is there already, or the build has failed.</exception>
    public static async Task<string> BuildStickAsync(string folder, PairingFile pairing, bool replaces, Action<string> tell, CancellationToken cancellationToken)
    {
        string root = FindRoot(folder, "usb");
        string output = Path.Combine(root, "out", "usb-x64"), file = Path.Combine(output, $"melody-{pairing.Name}.img");
        if (!replaces && File.Exists(file)) throw new MelodyDeviceException($"The file '{file}' exists already.", "Delete it, or add '--replace'.");
        string pairingFile = Path.Combine(MelodyHome.Folder, $"usb-{Guid.NewGuid():N}.json"), newFile = $"{file}.new";
        Directory.CreateDirectory(output);
        MelodyHome.WritePrivateFile(pairingFile, pairing.ToJson());
        try
        {
            File.Delete(newFile); // Of a build that somebody has ended.
            await RunBuilderAsync(root, ["usb", "--pairing", pairingFile, "--out", output, "--disk", newFile], tell, "The image was not built, and this PC does not know the machine.", "Correct the errors, and try it again.", cancellationToken);
            File.Move(newFile, file, replaces);
            return file;
        }
        finally
        {
            File.Delete(pairingFile);
            File.Delete(newFile);
        }
    }

    // An older version of Melody does not tell it. The builder then takes the architecture of this PC, which a VM has.
    private static async Task<string[]> GetArchitectureAsync(MelodyDevice device, CancellationToken cancellationToken) =>
        (await device.Open<IDevlink>().GetDeviceAsync(cancellationToken)).Architecture is { } architecture ? ["--arch", architecture] : [];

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
