// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services;

// Without a display.
[assembly: Target("headless", "melody.log", "melody.crash", "melody.devices")]
[assembly: Target("desktop", Includes = ["headless"], IsDefault = true)]

[assembly: Grant("melody.log", Uid = 901, KernelRights = [KernelRight.ReadKernelLog], MemoryMiB = 96)]
[assembly: Grant("melody.crash", Uid = 902, KernelRights = [KernelRight.ReceiveCrashDumps, KernelRight.ReadKernelCrashes], MemoryMiB = 96)]

// It decompresses drivers itself. The one of a graphics card needs 30 MiB.
[assembly: Grant("melody.devices", Uid = 903, KernelRights = [KernelRight.LoadModules, KernelRight.ManageDevices], MemoryMiB = 192)]
