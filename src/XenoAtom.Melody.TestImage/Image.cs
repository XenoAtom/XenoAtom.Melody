// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services;

[assembly: Target("headless", "sample.clock", "sample.network", "test.granted", "test.probe")]

// A bad version of the system, for melody.target=broken.
[assembly: Target("broken", "test.failing", Includes = ["headless"], Required = ["test.failing"])]

// A version of the system that works, but without network, for melody.target=offline.
[assembly: Target("offline", "melody.log", "melody.crash", "melody.devices", "melody.storage")]

[assembly: Grant("sample.clock", Uid = 990, Contracts = ["sample.network"], MemoryMiB = 64)]
[assembly: Grant("sample.network", Uid = 991, MemoryMiB = 64)]

// Two probes that try the same: the first one has nothing, and the second one everything that a test asks for.
[assembly: Grant("test.probe", Uid = 992)]
[assembly: Grant("test.granted", Uid = 993, Contracts = ["melody.services"], Devices = ["input"], KernelRights = [KernelRight.SetTime], ListenPorts = [53, 8080])]

[assembly: Grant("test.failing", Uid = 994)]
