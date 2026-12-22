// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Builder.Kernel;

/// <summary>
/// Parameters of the kernel that every way to start Melody shares.
/// </summary>
public static class KernelCommandLine
{
    /// <summary>
    /// Makes the end of PID 1 known and not final: the machine restarts 10 seconds after a kernel panic instead of freezing, and
    /// the kernel log takes all messages of PID 1 instead of the first ten.
    /// </summary>
    public const string CrashDiagnostics = "panic=10 printk.devkmsg=on";
}
