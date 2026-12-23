// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Storage;

/// <summary>
/// A version of the system that <see cref="SystemCopies.WriteOtherAsync"/> writes to the copy that does not run.
/// </summary>
public interface ISystemImageSource
{
    /// <summary>Gets the description of the three contents.</summary>
    SystemImageInfo Image { get; }

    /// <summary>Gets the kernel command line of this version. The boot loader adds what belongs to the machine.</summary>
    string CommandLine { get; }

    /// <summary>Opens the read-only image. The stream can be longer than the image.</summary>
    Stream OpenOs();

    /// <summary>Opens the kernel.</summary>
    Stream OpenKernel();

    /// <summary>Opens the initramfs.</summary>
    Stream OpenInitramfs();
}
