// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text;

namespace XenoAtom.Melody.Storage;

/// <summary>
/// The names on a disk that Melody starts from: its partitions, and the files of the two copies of the system on the EFI
/// system partition (ESP). The image builder, PID 1 and System use them. The boot loader, <c>melody_boot.c</c>, has the same names.
/// </summary>
public static class SystemDiskLayout
{
    /// <summary>The name of the first partition, the ESP.</summary>
    public const string EspPartitionName = "MelodyEFI";

    /// <summary>The name of the last partition, <c>/melody</c>. Both copies use it.</summary>
    public const string DataPartitionName = "MelodyData";

    /// <summary>The file on the ESP whose first letter names the copy that starts.</summary>
    public const string DefaultFile = "melody/default";

    /// <summary>The optional file on the ESP with the kernel parameters that belong to this machine, not to an image.</summary>
    public const string MachineConfigFile = "melody/machine.cfg";

    /// <summary>
    /// The pairing of the machine with a PC, for its first start: <c>melody usb</c> writes it to a stick, and <c>melody setup</c> to a disk. System moves it to <c>/melody</c>, because
    /// everybody who has the disk can read this partition.
    /// </summary>
    public const string PairingFile = "melody/pairing.json";

    /// <summary>
    /// What a machine has set for its image and for itself, for the first start of a disk that <c>melody setup</c> has written. System moves it to <c>/melody</c>, as <see cref="PairingFile"/>, and no
    /// other start uses it. It is as private as the pairing.
    /// </summary>
    public const string SettingsFile = "melody/settings.json";

    /// <summary>The passwords that <see cref="SettingsFile"/> names, with their texts, for the same first start. Only System reads and writes this file.</summary>
    public const string SecretsFile = "melody/secrets.json";

    /// <summary>What System writes for a person when no PC reaches the machine. Windows can read it.</summary>
    public const string ReportFile = "melody/report.txt";

    /// <summary>The settings of a copy for the boot loader. A copy without this file does not exist.</summary>
    public const string BootConfigFileName = "boot.cfg";

    /// <summary>The name of <see cref="BootConfigFileName"/> while an update writes it. The boot loader does not know it.</summary>
    public const string NewBootConfigFileName = "boot.cfg.new";

    /// <summary>The description of a copy, see <see cref="SystemImageInfo"/>.</summary>
    public const string ImageInfoFileName = "image.json";

    /// <summary>The kernel of a copy.</summary>
    public const string KernelFileName = "vmlinuz";

    /// <summary>The initramfs of a copy. The kernel detects the compression, whatever the name says.</summary>
    public const string InitramfsFileName = "initramfs.cpio.zst";

    /// <summary>The size of a sector of the ESP, which a power cut leaves old or new, but never half written.</summary>
    internal const int SectorSize = 512;

    /// <summary>The size of <see cref="DefaultFile"/>: one sector.</summary>
    public const int DefaultFileSize = SectorSize;

    /// <summary>The name of the firmware variable that orders one start of a copy, see <see cref="CreateBootOnce"/>. The boot loader deletes it before that start.</summary>
    public const string BootOnceVariable = "MelodyBootOnce";

    /// <summary>The vendor GUID of <see cref="BootOnceVariable"/>.</summary>
    public static readonly Guid BootOnceVendor = new("6d656c6f-6479-4f53-9b1e-5a2c7e8f9a01");

    /// <summary>
    /// The number of characters that the boot loader accepts in the kernel command line of a copy. The kernel reads 2,047, and the boot
    /// loader needs the rest for what it adds.
    /// </summary>
    public const int MaxCommandLineLength = 1976;

    /// <summary>
    /// Returns whether <paramref name="copy"/> is <c>A</c> or <c>B</c>.
    /// </summary>
    public static bool IsCopy(char copy) => copy is 'A' or 'B';

    /// <summary>
    /// Returns the other copy.
    /// </summary>
    /// <param name="copy">The letter of a copy.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="copy"/> is neither <c>A</c> nor <c>B</c>.</exception>
    public static char GetOtherCopy(char copy) => Validate(copy) == 'A' ? 'B' : 'A';

    /// <summary>
    /// Returns the name of the partition with the read-only image of a copy.
    /// </summary>
    /// <param name="copy">The letter of a copy.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="copy"/> is neither <c>A</c> nor <c>B</c>.</exception>
    public static string GetOsPartitionName(char copy) => $"MelodyOS-{Validate(copy)}";

    /// <summary>
    /// Returns the folder of a copy on the ESP.
    /// </summary>
    /// <param name="copy">The letter of a copy.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="copy"/> is neither <c>A</c> nor <c>B</c>.</exception>
    public static string GetCopyFolder(char copy) => Validate(copy) == 'A' ? "melody/a" : "melody/b";

    /// <summary>
    /// Creates the content of <see cref="DefaultFile"/>.
    /// </summary>
    /// <param name="copy">The letter of the copy that starts.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="copy"/> is neither <c>A</c> nor <c>B</c>.</exception>
    public static byte[] CreateDefaultFile(char copy)
    {
        var content = new byte[DefaultFileSize];
        content[0] = (byte)Validate(copy);
        content[1] = (byte)'\n';
        return content;
    }

    /// <summary>
    /// Creates the value of <see cref="BootOnceVariable"/>.
    /// </summary>
    /// <param name="copy">The letter of the copy to start once.</param>
    /// <param name="espPartition">The partition GUID of the ESP with this copy. The boot loader of another disk ignores the order.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="copy"/> is neither <c>A</c> nor <c>B</c>.</exception>
    public static byte[] CreateBootOnce(char copy, Guid espPartition) => [(byte)Validate(copy), .. espPartition.ToByteArray()];

    /// <summary>
    /// Creates the content of the file <see cref="BootConfigFileName"/> of a copy.
    /// </summary>
    /// <param name="copy">The letter of the copy.</param>
    /// <param name="commandLine">The kernel command line. The boot loader adds what belongs to the machine, the disk and the copy.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="copy"/> is neither <c>A</c> nor <c>B</c>.</exception>
    /// <exception cref="ArgumentException"><paramref name="commandLine"/> is empty, too long, not one line of printable ASCII characters, or has a quote without its end.</exception>
    public static byte[] CreateBootConfig(char copy, string commandLine)
    {
        if (FindCommandLineProblem(commandLine) is { } problem) throw new ArgumentException(problem, nameof(commandLine));
        var folder = GetCopyFolder(copy);
        return Encoding.ASCII.GetBytes($"kernel=/{folder}/{KernelFileName}\ninitrd=/{folder}/{InitramfsFileName}\ncmdline={commandLine}\n");
    }

    /// <summary>
    /// Finds out why the boot loader does not accept a kernel command line.
    /// </summary>
    /// <param name="commandLine">The kernel command line of a copy.</param>
    /// <returns>The reason, or <see langword="null"/> when the boot loader accepts it.</returns>
    public static string? FindCommandLineProblem(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return "The kernel command line is missing.";
        if (commandLine.Length > MaxCommandLineLength || commandLine.AsSpan().ContainsAnyExceptInRange(' ', '~'))
            return $"The kernel command line must be one line of at most {MaxCommandLineLength} printable ASCII characters.";

        // It would hide what the boot loader adds.
        return commandLine.AsSpan().Count('"') % 2 != 0 ? "The kernel command line has a quote without its end." : null;
    }

    private static char Validate(char copy)
        => IsCopy(copy) ? copy : throw new ArgumentOutOfRangeException(nameof(copy), copy, "A copy of the system is A or B.");
}
