// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Storage;

/// <summary>
/// A version of the system that <see cref="SystemCopies.WriteOtherAsync"/> writes to the copy that does not run.
/// </summary>
/// <remarks>
/// Each stream starts with the first byte of its content. Only <see cref="Image"/> says how long the content is: a stream can be longer,
/// and one that is shorter makes the update fail.
/// </remarks>
public interface ISystemImageSource
{
    /// <summary>Gets the description of the three contents, with the kernel command line of this version.</summary>
    SystemImageInfo Image { get; }

    /// <summary>Opens the read-only image.</summary>
    Stream OpenOs();

    /// <summary>Opens the kernel.</summary>
    Stream OpenKernel();

    /// <summary>Opens the initramfs.</summary>
    Stream OpenInitramfs();
}
