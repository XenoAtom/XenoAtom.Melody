// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services;

// Without a display.
[assembly: Target("headless", "melody.log", "melody.crash", "melody.devices", "melody.storage", "melody.network", "melody.time", "melody.input")]
[assembly: Target("desktop", "melody.display", "melody.dashboard", Includes = ["headless"], IsDefault = true, Required = ["melody.display", "melody.input"])]

// PID 1 starts these two itself: when the disk of the machine has no file system of Melody, and when the normal system does not work.
[assembly: Target("setup", Includes = ["rescue"])]
[assembly: Target("rescue", "melody.log", "melody.crash", "melody.devices", "melody.storage", "melody.network", "melody.input")]

[assembly: Grant("melody.log", Uid = 901, KernelRights = [KernelRight.ReadKernelLog], MemoryMiB = 96)]
[assembly: Grant("melody.crash", Uid = 902, KernelRights = [KernelRight.ReceiveCrashDumps, KernelRight.ReadKernelCrashes], MemoryMiB = 96)]

// It decompresses drivers itself. The one of a graphics card needs 30 MiB.
[assembly: Grant("melody.devices", Uid = 903, KernelRights = [KernelRight.LoadModules, KernelRight.ManageDevices], MemoryMiB = 192)]

[assembly: Grant("melody.storage", Uid = 904, Contracts = ["melody.devices"], Devices = ["disks:write"], Programs = ["mkfs.fat", "mke2fs"], MemoryMiB = 128)]

[assembly: Grant("melody.network", Uid = 905, KernelRights = [KernelRight.ManageNetwork], ListenPorts = [68])]
[assembly: Grant("melody.time", Uid = 906, Contracts = ["melody.network"], KernelRights = [KernelRight.SetTime], Network = true)]


// One app can hold 700 descriptors of the display with its connections, surfaces, images and fences, and a flood of messages brings up to 3,000 for a moment on a slow machine. The other apps must not notice it.
[assembly: Grant("melody.display", Uid = 909, Contracts = ["melody.devices", "melody.input/read"], Devices = ["display:write"], MemoryMiB = 512, OpenFiles = 8192)]

[assembly: Grant("melody.input", Uid = 910, Contracts = ["melody.devices", "melody.services/power"], Devices = ["input:write"], MemoryMiB = 64)]
[assembly: Grant("melody.dashboard", Uid = 911, Contracts = ["melody.display", "melody.services/control", "melody.log/read", "melody.network", "melody.time"], MemoryMiB = 128)]

// Without a GPU, Vulkan draws with one thread for each processor.
[assembly: Grant("melody.demo", Uid = 912, Contracts = ["melody.display"], Devices = ["gpu:write"], MemoryMiB = 512, Processes = 128)]
