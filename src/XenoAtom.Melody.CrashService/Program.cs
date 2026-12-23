// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.CrashService;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.Process;

// Before everything else: nobody could receive the dump of this process, so it would wait for itself instead of ending.
if (LinuxRuntimeInfo.IsSupportedLinuxTarget) LinuxProcess.SetDumpable(false).ThrowIfError("prctl(PR_SET_DUMPABLE)");
return await MelodyHost.RunAsync<CrashService>(args);
