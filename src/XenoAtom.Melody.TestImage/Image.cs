// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services;

[assembly: Target("headless", "sample.clock", "sample.network", "test.granted", "test.probe")]

// A bad version of the system, for melody.target=broken.
[assembly: Target("broken", "test.failing", Includes = ["headless"], Required = ["test.failing"])]

[assembly: Grant("sample.clock", Uid = 990, Contracts = ["sample.network"], MemoryMiB = 64)]
[assembly: Grant("sample.network", Uid = 991, MemoryMiB = 64)]

// Two probes that try the same: the first one can only show something, as every app, and the second one has everything that a test asks for.
[assembly: Grant("test.probe", Uid = 992, Contracts = ["melody.display"])]
[assembly: Grant("test.granted", Uid = 993, Contracts = ["melody.services", "melody.display/capture"], Devices = ["input"], KernelRights = [KernelRight.SetTime], ListenPorts = [53, 8080])]

[assembly: Grant("test.failing", Uid = 994)]
