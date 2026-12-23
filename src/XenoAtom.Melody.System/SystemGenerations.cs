// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.SystemHost;

/// <summary>The generations of System on this machine.</summary>
internal static class SystemGenerations
{
    private const string Folder = "/melody/bin";

    /// <summary>Gets the generations of the machine, with the one of the image.</summary>
    /// <exception cref="InvalidDataException">The image has several generations, or one with an invalid id.</exception>
    internal static GenerationStore Open()
    {
        var generations = new GenerationStore(Folder);
        generations.UseImage(RootFileSystem.ImagePath + Folder);
        return generations;
    }
}
