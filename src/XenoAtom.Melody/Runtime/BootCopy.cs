// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.Runtime;

/// <summary>
/// Why the boot loader started a copy of the system.
/// </summary>
public enum BootCopyReason
{
    /// <summary>It is the default copy of the disk.</summary>
    Default = 0,

    /// <summary>It was ordered for one start, and has not proved yet that it works. After any reset, the default copy starts.</summary>
    Trial = 1,

    /// <summary>It is the default copy, because the one that was ordered could not be started: its files are missing or damaged.</summary>
    Fallback = 2,

    /// <summary>The default copy cannot be started: its files are missing or damaged. The boot loader makes the same choice after each reset.</summary>
    Only = 3,
}

/// <summary>
/// Which copy of the system the boot loader started, from <c>melody.copy=</c> and <c>melody.esp=</c> on the kernel command line.
/// </summary>
/// <param name="Letter"><c>A</c> or <c>B</c>.</param>
/// <param name="Reason">Why the boot loader chose it.</param>
/// <param name="EspPartition">The partition GUID of the EFI system partition that the boot loader was started from. It identifies the disk.</param>
public sealed record BootCopy(char Letter, BootCopyReason Reason, Guid EspPartition)
{
    /// <summary>
    /// Reads the parameters of the boot loader.
    /// </summary>
    /// <param name="copy">The value of <c>melody.copy</c>, such as <c>B,trial</c>.</param>
    /// <param name="esp">The value of <c>melody.esp</c>.</param>
    /// <returns>The copy, or <see langword="null"/> when a value is missing or wrong, as without the boot loader.</returns>
    internal static BootCopy? Parse(string? copy, string? esp)
    {
        if (string.IsNullOrEmpty(copy) || !SystemDiskLayout.IsCopy(copy[0]) || (copy.Length > 1 && copy[1] != ',') || !Guid.TryParseExact(esp, "D", out Guid partition)) return null;

        // An update never replaces the boot loader, so another one than that of this image can have written the reason.
        BootCopyReason reason = copy.AsSpan(1) switch
        {
            ",trial" => BootCopyReason.Trial,
            ",fallback" => BootCopyReason.Fallback,
            ",only" => BootCopyReason.Only,
            _ => BootCopyReason.Default,
        };
        return new BootCopy(copy[0], reason, partition);
    }
}
