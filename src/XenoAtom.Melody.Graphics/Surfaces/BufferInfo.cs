// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Linux.IO;

namespace XenoAtom.Melody.Graphics.Surfaces;

/// <summary>What the kernel says about the memory of an image. Nothing of it comes from the app.</summary>
/// <param name="Size">Its size in bytes.</param>
/// <param name="Seals">What nobody can do with it anymore. Only a memory file has some.</param>
/// <param name="Identity">What tells it from all others: two descriptors of the same memory have the same one.</param>
public readonly record struct BufferInfo(long Size, FileSeals Seals, (uint Major, uint Minor, ulong Inode) Identity);
