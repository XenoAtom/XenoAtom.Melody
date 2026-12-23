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
    /// Makes the end of PID 1 known and not final: the machine restarts 10 seconds after a kernel panic instead of freezing. The
    /// watchdog also covers this restart, which the drivers for Intel and AMD would switch off. The kernel log takes all messages of
    /// PID 1 and System instead of the first ten, and has room for them until the log service reads them. The kernel loads only
    /// modules that its own package has signed, because a service may load them.
    /// </summary>
    public const string Shared = "panic=10 watchdog.stop_on_reboot=0 printk.devkmsg=on log_buf_len=2M module.sig_enforce=1";
}
