// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services.Devlink;

namespace XenoAtom.Melody.Remote;

/// <summary>Pairs a virtual machine with this PC.</summary>
public static class VmPairing
{
    /// <summary>Writes the pairing file that a virtual machine gets from QEMU. It is written again only when the machine has another name or was paired with another PC, so the machine keeps its key.</summary>
    /// <param name="path">The file, in the folder of the virtual machine.</param>
    /// <param name="name">The name of the machine.</param>
    /// <param name="key">The key of this PC.</param>
    /// <returns>The content of the file.</returns>
    /// <exception cref="ArgumentException">The name is not possible.</exception>
    /// <exception cref="MelodyDeviceException">Another program does not finish with this folder.</exception>
    public static PairingFile Prepare(string path, string name, PcKey key)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(key);
        using IDisposable @lock = MelodyHome.Lock(Path.GetDirectoryName(Path.GetFullPath(path))!);
        try
        {
            if (File.Exists(path) && PairingFile.Parse(MelodyHome.ReadPrivateFile(path)) is { } existing && existing.Name == name && existing.PcKey == key.Hash) return existing;
        }
        catch (InvalidDataException)
        {
            // Of another version, or damaged.
        }
        PairingFile pairing = PairingFile.Create(name, key.Hash);
        MelodyHome.WritePrivateFile(path, pairing.ToJson());
        return pairing;
    }
}
