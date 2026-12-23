// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.InteropServices;
using XenoAtom.Melody.CrashService.Tests;

// The tests in CrashSandboxTests start this assembly as a process that crashes. The test runner does not use this method.
switch (args)
{
    case ["exception"]:
        throw new InvalidOperationException("the test");
    case ["native"]:
        unsafe { NativeMemory.Free((void*)0x1234567); }
        return 3;
    case ["system", string rootFile, string boot]:
        // Without await: an exception that leaves an asynchronous Main is thrown again in another method.
        CrashSandboxTests.RunSystemAsync(rootFile, boot).GetAwaiter().GetResult();
        return 3;
    default:
        return 2;
}
