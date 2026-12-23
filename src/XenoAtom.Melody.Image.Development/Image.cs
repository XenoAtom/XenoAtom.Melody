// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services;

[assembly: DevelopmentImage]

// Required means that it listens, not that a PC is there.
[assembly: Target("headless", "melody.devlink", Required = ["melody.devlink"])]

// The setup mode includes it.
[assembly: Target("rescue", "melody.devlink")]

// 5353 is the port of mDNS, over which the PC finds the machine.
[assembly: Grant("melody.devlink", Uid = 907, ListenPorts = [7700, 5353], KernelRights = [KernelRight.ReadPairing], Contracts = ["*"], MemoryMiB = 256)]
