// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Runtime.InteropServices;

namespace XenoAtom.Melody.Sdk.Tests;

[TestClass]
public sealed partial class MelodyPackagesTests
{
    [TestMethod]
    public async Task CommandOfAThreadWithBlockedSignals_GetsThem()
    {
        if (!OperatingSystem.IsMacOS()) Assert.Inconclusive("Only macOS calls .NET on threads with blocked signals.");
        int exitCode = await Task.Factory.StartNew(static () =>
        {
            const int SetMask = 3;
            Assert.AreEqual(0, SetSignalMask(SetMask, uint.MaxValue, 0));
            using Process process = MelodyPackages.CreateDotnet(Path.GetTempPath(), ["-c", "kill -TERM $$; exit 3"]);
            process.StartInfo.FileName = "/bin/sh"; // It sends the signal to itself, and only goes on when it does not get it.
            process.Start();
            process.WaitForExit();
            return process.ExitCode;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.AreEqual(128 + 15, exitCode); // Not Ctrl+C: a command in the background of a shell ignores it, and so would this one.
    }

    [LibraryImport("libSystem.dylib", EntryPoint = "pthread_sigmask")]
    private static partial int SetSignalMask(int how, in uint signals, nint previous);
}
