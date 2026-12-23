// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services;

// Without a display.
[assembly: Target("headless", "melody.log")]
[assembly: Target("desktop", Includes = ["headless"], IsDefault = true)]

[assembly: Grant("melody.log", Uid = 901, KernelRights = [KernelRight.ReadKernelLog], MemoryMiB = 96)]
