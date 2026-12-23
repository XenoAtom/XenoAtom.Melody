// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Melody.Runtime;

/// <summary>
/// What PID 1 asks Stage 2 to do: to run the normal system, to prepare the disk, or to help somebody who has to repair the machine. The last two use the Stage 2 of the image, with a target of
/// the image that has only a few services.
/// </summary>
public sealed record BootTarget
{
    /// <summary>The name of the target that prepares the disk.</summary>
    public const string SetupName = "setup";

    /// <summary>The name of the target that runs when the normal system does not.</summary>
    public const string RescueName = "rescue";

    internal const string TargetVariable = "MELODY_TARGET", DiskVariable = "MELODY_SETUP_DISK", ReasonVariable = "MELODY_RESCUE_REASON";

    // A reason can come from an exception.
    private const int MaxReasonLength = 1000;

    private BootTarget(string? name, string? disk = null, string? reason = null)
    {
        Name = name;
        Disk = disk;
        Reason = reason;
    }

    /// <summary>Gets the normal system. Its target is in the plan of the image, or on the kernel command line.</summary>
    public static BootTarget Normal { get; } = new(name: null);

    /// <summary>Gets <see cref="SetupName"/>, <see cref="RescueName"/>, or <see langword="null"/> for the normal system.</summary>
    public string? Name { get; }

    /// <summary>Gets whether this is the normal system.</summary>
    public bool IsNormal => Name is null;

    /// <summary>Gets the disk to prepare, such as <c>/dev/vda</c>, or <see langword="null"/> without <see cref="SetupName"/>.</summary>
    public string? Disk { get; }

    /// <summary>Gets why the normal system does not run, or <see langword="null"/> without <see cref="RescueName"/>.</summary>
    public string? Reason { get; }

    /// <summary>Prepares a disk.</summary>
    /// <param name="disk">The path of the disk.</param>
    /// <returns>The target.</returns>
    public static BootTarget Setup(string disk)
    {
        ArgumentException.ThrowIfNullOrEmpty(disk);
        return new BootTarget(SetupName, disk: disk);
    }

    /// <summary>Helps to repair the machine.</summary>
    /// <param name="reason">Why the normal system does not run. Only one line of it is kept.</param>
    /// <returns>The target.</returns>
    public static BootTarget Rescue(string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);
        string line = string.Concat(reason.Select(static character => char.IsControl(character) ? ' ' : character)).Trim();
        return new BootTarget(RescueName, reason: line.Length <= MaxReasonLength ? line : line[..MaxReasonLength]);
    }

    /// <summary>Tells a new Stage 2 what to do.</summary>
    /// <param name="environment">Gets the variables.</param>
    internal void AddTo(IDictionary<string, string> environment)
    {
        if (Name is null) return;
        environment[TargetVariable] = Name;
        if (Disk is not null) environment[DiskVariable] = Disk;
        if (Reason is not null) environment[ReasonVariable] = Reason;
    }

    /// <summary>Reads what PID 1 has told this process.</summary>
    /// <param name="getVariable">Gets a variable of the environment.</param>
    internal static BootTarget Read(Func<string, string?> getVariable) => getVariable(TargetVariable) switch
    {
        SetupName when getVariable(DiskVariable) is { Length: > 0 } disk => Setup(disk),
        SetupName or RescueName => Rescue(getVariable(ReasonVariable) ?? "PID 1 has given no reason."),
        _ => Normal,
    };
}
