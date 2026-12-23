// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using XenoAtom.Melody.Remote;
using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.Tool;

/// <summary>The image of a stick that starts a real machine.</summary>
/// <param name="Device">The name of the machine.</param>
/// <param name="File">The file to write to the stick. It has the private key of the machine.</param>
/// <param name="Size">Its size in bytes.</param>
internal sealed record StickImage(string Device, string File, long Size);

/// <summary>The command <c>melody usb</c>.</summary>
internal static class UsbCommand
{
    /// <summary>Builds the image of a stick, for a machine that is then paired with this PC. It never writes to a stick: a person does it, with a tool made for it.</summary>
    /// <param name="run">The run of the command.</param>
    /// <param name="folder">A folder in the sources of Melody.</param>
    /// <param name="name">The name of the machine.</param>
    /// <param name="replaces">Whether another machine and another file with this name can be lost.</param>
    public static async Task<int> RunAsync(ToolRun run, string folder, string? name, bool replaces)
    {
        if (name is null) throw new MelodyDeviceException("The machine of the stick needs a name.", "Give it one, for example with '--name lab-pc'.");
        using PcKey key = PcKey.LoadOrCreate();
        PairingFile pairing = PairingFile.Create(name, key.Hash);
        var store = new DeviceStore();
        if (!replaces && store.Find(name) is not null)
        {
            throw new MelodyDeviceException($"This PC knows a machine '{name}' already. Each stick has a new key, so this PC would not reach that machine any more.",
                "Choose another name. Or add '--replace', when the machine gets this stick in place of the one that it has.");
        }

        string file = await SystemBuild.BuildStickAsync(folder, pairing, replaces, run.Tell, run.CancellationToken);
        string machineKey = pairing.GetMachineKeyHash();
        store.Save(new KnownDevice { Name = name, Address = PairingFile.GetHostName(machineKey), MachineKey = machineKey });
        run.Write(new StickImage(name, file, new FileInfo(file).Length), ToolJson.Indented.StickImage, static stick => string.Create(CultureInfo.InvariantCulture, $"""
            {stick.File}    {stick.Size / 1e9:0.0} GB
              It has the key of {stick.Device}. Delete the file when the stick is written.
              Windows: Rufus, and "DD image" when it asks.   Linux: dd if=<file> of=/dev/sdX bs=4M conv=fsync   macOS: dd if=<file> of=/dev/rdiskN bs=4m
              Start the machine from the stick, with UEFI and without Secure Boot. 'melody devices' shows it when it runs.
            """));
        return 0;
    }
}
