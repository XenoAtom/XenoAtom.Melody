// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services;

// Without a display.
[assembly: Target("headless", "melody.log", "melody.crash", "melody.devices", "melody.storage", "melody.network", "melody.time", "melody.input", "melody.update")]
[assembly: Target("desktop", "melody.display", "melody.dashboard", Includes = ["headless"], IsDefault = true, Required = ["melody.display", "melody.input"])]

// PID 1 starts these two itself: when the disk of the machine has no file system of Melody, and when the normal system does not work.
[assembly: Target("setup", Includes = ["rescue"])]
// melody.update can still write the other copy of the system there, or go back to it. No package runs.
[assembly: Target("rescue", "melody.log", "melody.crash", "melody.devices", "melody.storage", "melody.network", "melody.input", "melody.update")]

[assembly: Grant("melody.log", Uid = 901, KernelRights = [KernelRight.ReadKernelLog], MemoryMiB = 96)]
[assembly: Grant("melody.crash", Uid = 902, KernelRights = [KernelRight.ReceiveCrashDumps, KernelRight.ReadKernelCrashes], MemoryMiB = 96)]

// It decompresses drivers itself. The one of a graphics card needs 30 MiB.
[assembly: Grant("melody.devices", Uid = 903, Contracts = ["melody.log/read"], KernelRights = [KernelRight.LoadModules, KernelRight.ManageDevices], MemoryMiB = 192)]

[assembly: Grant("melody.storage", Uid = 904, Contracts = ["melody.devices"], Devices = ["disks:write"], Programs = ["mkfs.fat", "mke2fs"], MemoryMiB = 128)]

[assembly: Grant("melody.network", Uid = 905, KernelRights = [KernelRight.ManageNetwork], ListenPorts = [68])]
[assembly: Grant("melody.time", Uid = 906, Contracts = ["melody.network"], KernelRights = [KernelRight.SetTime], Network = true)]

// It reads what strangers have made, so it gets nothing else: System decides what each package may do. It hashes and extracts up to 1 GiB.
[assembly: Grant("melody.update", Uid = 908, Contracts = ["melody.packages/apply", "melody.devlink/files"], MemoryMiB = 256)]

// One app can hold 700 descriptors of the display with its connections, surfaces, images and fences, and a flood of messages brings up to 3,000 for a moment on a slow machine. The other apps must not notice it.
[assembly: Grant("melody.display", Uid = 909, Contracts = ["melody.devices", "melody.input/read"], Devices = ["display:write"], MemoryMiB = 512, OpenFiles = 8192)]

[assembly: Grant("melody.input", Uid = 910, Contracts = ["melody.devices", "melody.services/power"], Devices = ["input:write"], MemoryMiB = 64)]
[assembly: Grant("melody.dashboard", Uid = 911, Contracts = ["melody.display", "melody.services/control", "melody.log/read", "melody.network", "melody.time", "melody.machine", "melody.devlink"], MemoryMiB = 128)]

// Without a GPU, Vulkan draws with one thread for each processor.
[assembly: Grant("melody.demo", Uid = 912, Contracts = ["melody.display"], Devices = ["gpu:write"], MemoryMiB = 512, Processes = 128)]

// The person at the machine changes the settings with it, and answers the questions of others. So it is a part of the security of the machine.
[assembly: Grant("melody.settings-page", Uid = 913, Contracts = ["melody.display", "melody.settings/read", "melody.settings/change"], MemoryMiB = 128)]
