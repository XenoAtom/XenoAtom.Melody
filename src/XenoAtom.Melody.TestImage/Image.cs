// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Services;

[assembly: Target("headless", "sample.clock", "sample.network", "test.granted", "test.probe", "test.vault")]

// A bad version of the system, for melody.target=broken.
[assembly: Target("broken", "test.failing", Includes = ["headless"], Required = ["test.failing"])]

[assembly: Grant("sample.clock", Uid = 990, Contracts = ["sample.network"], MemoryMiB = 64)]
[assembly: Grant("sample.network", Uid = 991, MemoryMiB = 64)]

// Two probes that try the same: the first one can only show something, as every app, and ask a person for other settings. The second one has everything else that a test asks for.
[assembly: Grant("test.probe", Uid = 992, Contracts = ["melody.display", "melody.settings/read", "melody.settings/propose"])]
[assembly: Grant("test.granted", Uid = 993, Contracts = ["melody.services", "melody.display/capture", "sample.clock"], Devices = ["input"], KernelRights = [KernelRight.SetTime], ListenPorts = [53, 8080])]

[assembly: Grant("test.failing", Uid = 994)]

// The only service that has a password. Without this grant, System would not give it one.
[assembly: Grant("test.vault", Uid = 995, Secrets = true)]

// Packages that the boot tests sign with a certificate of their own (XenoAtom.Melody.VmTests/TestRepository.pem), in place of the one of nuget.org. Its owner may not replace a service of the image.
[assembly: PackageCertificate("effa0b2b9527b0be8cd6f629164a6b34f4898e53390a6a640fdbc967bbacd645")]
[assembly: TrustedOwner("melody-tests", PermissionLevel.Sensitive)]
