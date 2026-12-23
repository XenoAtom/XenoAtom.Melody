// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;
using XenoAtom.Melody.Services.Devlink;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Builder.Disk;

/// <summary>
/// What a stick for a real machine has besides an image: a first partition that Windows shows, and in it the files that belong to the machine. An update of the image does not change them.
/// </summary>
internal static class UsbStick
{
    /// <summary>
    /// Gets the kernel parameters of a real machine, which come after those of the image: the last console is the one of PID 1, so it is on the screen.
    /// </summary>
    /// <param name="name">The name of the machine, or <see langword="null"/> for the one of the image.</param>
    internal static string GetMachineArguments(string? name) => name is null ? "console=tty0" : $"console=tty0 melody.name={name}";

    /// <summary>Makes a stick of a disk.</summary>
    /// <param name="disk">The disk, before it is written.</param>
    /// <param name="pairing">The pairing with a PC, or <see langword="null"/>. It has the private key of the machine.</param>
    internal static void Configure(DiskImageBuildOptions disk, PairingFile? pairing)
    {
        disk.IsStick = true;
        disk.ExtraEspFiles["/" + SystemDiskLayout.MachineConfigFile] = Encoding.ASCII.GetBytes($"cmdline={GetMachineArguments(pairing?.Name)}\n");
        if (pairing is null) return;
        disk.ExtraEspFiles["/" + SystemDiskLayout.PairingFile] = pairing.ToJson();
        disk.IsPrivate = true;
    }
}
