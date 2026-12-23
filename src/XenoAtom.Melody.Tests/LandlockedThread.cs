// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.ExceptionServices;
using System.Text;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Linux.Process;
using XenoAtom.Melody.Linux.Security;

namespace XenoAtom.Melody.Tests;

/// <summary>A thread to which the kernel refuses files, and what a test needs to see it. Landlock restricts only the thread that asks for it.</summary>
internal static class LandlockedThread
{
    /// <summary>Checks that the kernel refuses to open a file.</summary>
    internal static void AssertRefused(string path, OpenFlags flags) => Assert.AreEqual(LinuxError.PermissionDenied,
        LinuxFs.OpenAt2(BorrowedFd.AtFdCwd, Encoding.ASCII.GetBytes(path), OpenHow.Create(flags | OpenFlags.CloExec)).Error, path);

    /// <summary>Does something on a thread that Landlock lets neither read nor write a file.</summary>
    internal static void Run(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var attr = new LandlockRulesetAttr { HandledAccessFs = LandlockAccessFs.ReadFile | LandlockAccessFs.WriteFile };
                using OwnedFd ruleset = Landlock.CreateRuleset(in attr).ThrowIfError();
                using FdLease lease = ruleset.Borrow();
                LinuxProcess.SetNoNewPrivs().ThrowIfError();
                Landlock.RestrictSelf(lease.Fd).ThrowIfError();
                action();
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        });
        thread.Start();
        thread.Join();
        failure?.Throw();
    }

    /// <summary>Gets the traces of the kernel. Without them, the test is inconclusive.</summary>
    internal static OwnedFd RequireTracefs()
    {
        if (!LinuxRuntimeInfo.IsSupportedLinuxTarget || !Landlock.ProbeAbiVersion().TryGetValue(out int abi) || abi < 11)
            Assert.Inconclusive("Requires Linux 7.3 tracepoints.");

        var mount = LandlockDenialLog.MountTracefs();
        if (mount.Error == LinuxError.OperationNotPermitted) Assert.Inconclusive("Requires CAP_SYS_ADMIN.");
        return mount.ThrowIfError();
    }
}
