// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Runtime;

/// <summary>
/// Boot operational mode parsed from <c>melody.mode</c> on the Linux kernel command line.
/// </summary>
public enum MelodyBootMode
{
    /// <summary>Standard production boot mode: launches prebuilt OS runtime generations directly without boot-time compilation.</summary>
    Standard = 0,

    /// <summary>Developer mode: launches prebuilt OS generations, and is what <c>melody-builder dev</c> asks for.</summary>
    Dev = 1,

    /// <summary>Optional opt-in self-hosting mode (<c>melody.mode=selfhost</c>): compiles managed OS sources when an SDK and source tree are present.</summary>
    SelfHost = 2,
}

/// <summary>What the kernel command line asks for in the place of the normal system.</summary>
public enum RecoveryRequest
{
    /// <summary>Nothing: the normal system starts.</summary>
    None,

    /// <summary>The rescue mode (<c>melody.recovery=1</c>).</summary>
    Rescue,

    /// <summary>The console of PID 1 (<c>melody.recovery=console</c>).</summary>
    Console,
}

/// <summary>
/// Parsed Melody OS boot configuration derived from Linux <c>/proc/cmdline</c>.
/// </summary>
public sealed class BootConfig
{
    /// <summary>Default time in seconds until Stage 2 has to be ready, with <see cref="DefaultConfirmSeconds"/>.</summary>
    public const int DefaultGraceSeconds = 90;

    /// <summary>Default time in seconds that everything has to work until Stage 2 is ready.</summary>
    public const int DefaultConfirmSeconds = 30;

    /// <summary>Default time in seconds that a PC has to connect before a machine that runs from a stick writes its report.</summary>
    public const int DefaultReportSeconds = 60;

    /// <summary>Default maximum consecutive launch attempts for a pending generation before rollback.</summary>
    public const int DefaultMaxAttempts = 3;

    /// <summary>Minimum allowed grace period in seconds.</summary>
    public const int MinGraceSeconds = 1;

    /// <summary>Maximum allowed grace period in seconds.</summary>
    public const int MaxGraceSeconds = 600;

    /// <summary>Default time in seconds that the hardware watchdog waits for a sign of PID 1.</summary>
    public const int DefaultWatchdogSeconds = 20;

    /// <summary>Minimum time in seconds that the hardware watchdog waits for a sign of PID 1, which can take more than one second.</summary>
    public const int MinWatchdogSeconds = 5;

    /// <summary>Maximum time in seconds that the hardware watchdog waits for a sign of PID 1.</summary>
    public const int MaxWatchdogSeconds = 600;

    /// <summary>The name of a machine that has no other one.</summary>
    public const string DefaultMachineName = "melody";

    private readonly Dictionary<string, string> _rawParameters;

    /// <summary>
    /// Initializes a new <see cref="BootConfig"/>.
    /// </summary>
    public BootConfig(
        MelodyBootMode mode = MelodyBootMode.Standard,
        bool? prebuilt = null,
        string? consoleDevice = null,
        int graceSeconds = DefaultGraceSeconds,
        int maxAttempts = DefaultMaxAttempts,
        string? rootDevice = null,
        IReadOnlyDictionary<string, string>? rawParameters = null,
        string? installTarget = null,
        bool installForce = false,
        string? osImageDevice = null,
        bool efiCrashLogEnabled = true,
        string? testCrash = null,
        string? testCrashGeneration = null,
        RecoveryRequest recovery = RecoveryRequest.None,
        BootCopy? copy = null,
        int watchdogSeconds = DefaultWatchdogSeconds,
        int confirmSeconds = DefaultConfirmSeconds,
        int reportSeconds = DefaultReportSeconds,
        string? machineName = null,
        IReadOnlyList<BootSetting>? settings = null,
        IReadOnlyList<string>? ignoredParameters = null,
        bool isStrict = false)
    {
        Mode = mode;
        Prebuilt = prebuilt ?? (mode != MelodyBootMode.SelfHost);
        ConsoleDevice = string.IsNullOrWhiteSpace(consoleDevice) ? null : consoleDevice;
        GraceSeconds = Math.Clamp(graceSeconds, MinGraceSeconds, MaxGraceSeconds);
        ConfirmPeriod = TimeSpan.FromSeconds(Math.Clamp(confirmSeconds, 0, GraceSeconds / 2));
        ReportDelay = TimeSpan.FromSeconds(Math.Max(reportSeconds, 0));
        MaxAttempts = Math.Clamp(maxAttempts, 1, 10);
        RootDevice = string.IsNullOrWhiteSpace(rootDevice) ? null : rootDevice;
        InstallTarget = string.IsNullOrWhiteSpace(installTarget) ? null : installTarget;
        InstallForce = installForce;
        OsImageDevice = string.IsNullOrWhiteSpace(osImageDevice) ? null : osImageDevice;
        EfiCrashLogEnabled = efiCrashLogEnabled;
        TestCrash = string.IsNullOrWhiteSpace(testCrash) ? null : testCrash;
        TestCrashGeneration = string.IsNullOrWhiteSpace(testCrashGeneration) ? null : testCrashGeneration;
        Recovery = recovery;
        Copy = copy;
        WatchdogTimeout = TimeSpan.FromSeconds(watchdogSeconds <= 0 ? 0 : Math.Clamp(watchdogSeconds, MinWatchdogSeconds, MaxWatchdogSeconds));
        MachineName = IsMachineName(machineName) ? machineName : null;
        Settings = settings ?? [];
        IgnoredParameters = ignoredParameters ?? [];
        IsStrict = isStrict;
        _rawParameters = rawParameters is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(rawParameters, StringComparer.Ordinal);
    }

    /// <summary>Gets the boot mode (<c>melody.mode=standard|dev|selfhost</c>, defaulting to <see cref="MelodyBootMode.Standard"/>).</summary>
    public MelodyBootMode Mode { get; private set; }

    /// <summary>
    /// Gets a value indicating whether prebuilt generation launch without boot-time source compilation is active
    /// (defaults to <see langword="true"/> in <see cref="MelodyBootMode.Standard"/> and <see cref="MelodyBootMode.Dev"/>,
    /// and <see langword="false"/> in opt-in <see cref="MelodyBootMode.SelfHost"/> unless <c>melody.prebuilt=1</c> is set).
    /// </summary>
    public bool Prebuilt { get; private set; }

    /// <summary>
    /// Gets a value indicating whether on-device OS self-hosting rebuilds are permitted in this boot mode
    /// (<see cref="MelodyBootMode.SelfHost"/> without <see cref="Prebuilt"/>).
    /// </summary>
    public bool CanSelfHostRebuild => Mode == MelodyBootMode.SelfHost && !Prebuilt;

    /// <summary>Gets the requested serial console device (from <c>melody.console=</c> or <c>console=</c>).</summary>
    public string? ConsoleDevice { get; }

    /// <summary>Gets the readiness grace timeout in seconds (<c>melody.grace_sec=</c>).</summary>
    public int GraceSeconds { get; }

    /// <summary>Gets the readiness grace timeout as a <see cref="TimeSpan"/>.</summary>
    public TimeSpan GracePeriod => TimeSpan.FromSeconds(GraceSeconds);

    /// <summary>
    /// Gets how long the required services and the display have to work until Stage 2 is ready and PID 1 confirms the generation
    /// (<c>melody.confirm_sec=</c>). It is part of <see cref="GracePeriod"/>, and at most half of it: Stage 2 also needs time to start.
    /// </summary>
    public TimeSpan ConfirmPeriod { get; }

    /// <summary>Gets how long a PC has time to connect, from the start of the services on, before a machine that runs from a stick writes its report there (<c>melody.report_sec=</c>).</summary>
    public TimeSpan ReportDelay { get; }

    /// <summary>Gets the maximum launch attempts for a pending generation before automatic rollback (<c>melody.max_attempts=</c>).</summary>
    public int MaxAttempts { get; }

    /// <summary>Gets the optional persistent storage block device path (<c>melody.root=</c>).</summary>
    public string? RootDevice { get; }

    /// <summary>
    /// Gets the optional Melody installer target disk (<c>melody.install=/dev/vda</c> or <c>melody.install=auto</c>).
    /// PID 1 mounts its data partition. When there is none yet, System prepares the disk.
    /// </summary>
    public string? InstallTarget { get; }

    /// <summary>
    /// Gets a value indicating whether <c>melody.install_force=1</c> was explicitly passed to allow wiping a named target disk that is not blank. An automatic target, the disk of the running image, and a disk that already has the data of Melody are never wiped.
    /// </summary>
    public bool InstallForce { get; }

    /// <summary>
    /// Gets the optional read-only EROFS OS image block device (<c>melody.os=/dev/vda</c> or <c>melody.os=auto</c>).
    /// When set, Stage 1 makes this image the read-only root, demand-paged from the device.
    /// </summary>
    public string? OsImageDevice { get; }

    /// <summary>
    /// Gets a value indicating whether the kernel saves its log in the EFI variables when it panics. The parameter of the kernel
    /// driver, <c>efi_pstore.pstore_disable=1</c>, turns it off on a machine with a faulty firmware.
    /// </summary>
    public bool EfiCrashLogEnabled { get; }

    /// <summary>
    /// Gets how long the hardware watchdog waits for a sign of PID 1 before it resets the machine (<c>melody.watchdog_sec=</c>).
    /// <see cref="TimeSpan.Zero"/> leaves it off.
    /// </summary>
    public TimeSpan WatchdogTimeout { get; }

    /// <summary>
    /// Gets which crash the boot must have, to check what follows it (<c>melody.test_crash=</c>). With <c>managed</c> or
    /// <c>native</c>, PID 1 crashes instead of starting Stage 2. With <c>hang</c>, it stops there. With <c>system-start</c>, Stage 2
    /// crashes before it is ready, each time, and with <c>system-start-normal</c> only without <c>setup</c> and <c>rescue</c>. With <c>system-hang</c>, it never gets ready. With <c>system-ready</c>, it crashes one
    /// second after it is ready, once per boot. With <c>system-freeze</c>, it then hangs instead, with <c>services</c> it kills the
    /// log, crash and devices services, and with <c>kernel</c> it brings the kernel down, with <c>kernel-start</c> before it is ready. With <c>service-signals</c>, a test says itself
    /// which service dies or hangs. With <c>update-1</c> to <c>update-6</c>, it stops for ever after this step of an update. With <c>package-extracted</c>, <c>package-stored</c>, <c>package-applied</c> or
    /// <c>package-named</c>, <c>melody.update</c> stops each change of the installed packages after this step, in a development image.
    /// </summary>
    public string? TestCrash { get; }

    /// <summary>
    /// Gets the only generation whose Stage 2 follows <see cref="TestCrash"/> (<c>melody.test_crash=system-start,&lt;generation&gt;</c>),
    /// or <see langword="null"/> when each one does.
    /// </summary>
    public string? TestCrashGeneration { get; }

    /// <summary>
    /// Gets whether a development image refuses packages and images from the paired PC, as a release image does (<c>melody.strict=1</c>). Nothing makes a release image accept them.
    /// </summary>
    public bool IsStrict { get; }

    /// <summary>
    /// Gets what starts first in the place of the normal system (<c>melody.recovery=</c>), after PID 1 has tried to mount <c>/melody</c>. Whoever leaves it gets the normal system.
    /// </summary>
    public RecoveryRequest Recovery { get; }

    /// <summary>
    /// Gets the copy of the system that the boot loader started, or <see langword="null"/> when something else started the kernel,
    /// such as QEMU.
    /// </summary>
    public BootCopy? Copy { get; }

    /// <summary>
    /// Gets the name of the machine in its network (<c>melody.name=</c>), or <see langword="null"/> without this parameter. It counts more than the name in the settings of the machine.
    /// </summary>
    public string? MachineName { get; }

    /// <summary>
    /// Gets the values for settings of services (<c>melody.set=&lt;group&gt;:&lt;path&gt;=&lt;value&gt;</c>, once for each), in their order.
    /// When a setting is there twice, the last value counts.
    /// </summary>
    public IReadOnlyList<BootSetting> Settings { get; }

    /// <summary>
    /// Gets each <c>melody.name</c> and <c>melody.set</c> that cannot be used. Somebody should hear about them, so a <c>melody.set</c> is here without what may be its value.
    /// </summary>
    public IReadOnlyList<string> IgnoredParameters { get; }

    /// <summary>Gets all raw parsed command-line key/value tokens.</summary>
    public IReadOnlyDictionary<string, string> RawParameters => _rawParameters;

    /// <summary>
    /// Checks the name of a machine: 1 to 63 letters from <c>a</c> to <c>z</c>, digits and hyphens. A hyphen is neither first nor last.
    /// <c>localhost</c> is every machine for itself, so it is not a name either.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <returns><see langword="true"/> if a network accepts the name.</returns>
    public static bool IsMachineName(string? name) => name is not null && TextFormats.IsMachineName(name);

    /// <summary>
    /// Reads and parses <c>/proc/cmdline</c>, returning default <see cref="BootConfig"/> if unavailable.
    /// </summary>
    /// <param name="procCmdlinePath">Path to kernel command-line file (defaults to <c>/proc/cmdline</c>).</param>
    /// <returns>The parsed <see cref="BootConfig"/>.</returns>
    public static BootConfig LoadFromProcCmdline(string procCmdlinePath = "/proc/cmdline")
    {
        try
        {
            if (File.Exists(procCmdlinePath))
            {
                return Parse(File.ReadAllText(procCmdlinePath));
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return new BootConfig();
    }

    /// <summary>
    /// Parses a Linux kernel command-line string into a <see cref="BootConfig"/>.
    /// Supports quoted values and standard <c>key=value</c> tokens.
    /// </summary>
    /// <param name="commandLine">Raw kernel command line text.</param>
    /// <returns>The parsed <see cref="BootConfig"/>.</returns>
    public static BootConfig Parse(string? commandLine)
    {
        var raw = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return new BootConfig();
        }

        List<string> tokens = Tokenize(commandLine);
        MelodyBootMode mode = MelodyBootMode.Standard;
        bool? prebuiltExplicit = null;
        string? melodyConsole = null;
        string? kernelConsole = null;
        int graceSec = DefaultGraceSeconds;
        int maxAttempts = DefaultMaxAttempts;
        string? rootDevice = null;
        string? installTarget = null;
        bool installForce = false;
        string? osImageDevice = null;
        bool efiCrashLog = true;
        string? testCrash = null;
        string? testCrashGeneration = null;
        RecoveryRequest recovery = RecoveryRequest.None;
        int watchdogSec = DefaultWatchdogSeconds;
        string? machineName = null;
        var settings = new List<BootSetting>();
        var ignored = new List<string>();
        int confirmSec = DefaultConfirmSeconds;
        int reportSec = DefaultReportSeconds;
        bool isStrict = false;

        foreach (string token in tokens)
        {
            int eq = token.IndexOf('=');
            string key;
            string value;
            if (eq < 0)
            {
                key = token;
                value = string.Empty;
            }
            else
            {
                key = token[..eq];
                value = Unquote(token[(eq + 1)..]);
            }

            if (key.Length == 0)
            {
                continue;
            }

            raw[key] = value;

            switch (key)
            {
                case "melody.mode":
                    if (string.Equals(value, "dev", StringComparison.OrdinalIgnoreCase))
                    {
                        mode = MelodyBootMode.Dev;
                    }
                    else if (string.Equals(value, "selfhost", StringComparison.OrdinalIgnoreCase))
                    {
                        mode = MelodyBootMode.SelfHost;
                    }
                    else if (string.Equals(value, "standard", StringComparison.OrdinalIgnoreCase))
                    {
                        mode = MelodyBootMode.Standard;
                    }

                    break;

                case "melody.prebuilt":
                    prebuiltExplicit = ParseBoolFlag(value);
                    break;

                case "melody.console":
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        melodyConsole = value;
                    }

                    break;

                case "console":
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        // Strip optional baud/parity suffix like ttyS0,115200n8
                        int comma = value.IndexOf(',');
                        kernelConsole = comma >= 0 ? value[..comma] : value;
                    }

                    break;

                case "melody.grace_sec":
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedGrace))
                    {
                        graceSec = parsedGrace;
                    }

                    break;

                case "melody.confirm_sec":
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedConfirm))
                    {
                        confirmSec = parsedConfirm;
                    }

                    break;

                case "melody.report_sec":
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedReport))
                    {
                        reportSec = parsedReport;
                    }

                    break;

                case "melody.max_attempts":
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedMax))
                    {
                        maxAttempts = parsedMax;
                    }

                    break;

                case "melody.root":
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        rootDevice = value;
                    }

                    break;

                case "melody.install":
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        installTarget = value;
                    }

                    break;

                case "melody.install_force":
                    installForce = ParseBoolFlag(value);
                    break;

                // The kernel takes both spellings, and a parameter without a value as true.
                case "efi_pstore.pstore_disable" or "efi-pstore.pstore_disable":
                    efiCrashLog = !(eq < 0 || value is "Y" or "y" || ParseBoolFlag(value));
                    break;

                case "melody.test_crash":
                    int separator = value.IndexOf(',');
                    string crash = separator < 0 ? value : value[..separator];
                    if (value is "managed" or "native" or "hang" || crash is "system-start" or "system-start-normal" or "system-hang" or "system-ready" or "system-ready-always" or "system-freeze" or "services" or "service-signals" or "kernel" or "kernel-start" ||
                        crash is "package-extracted" or "package-stored" or "package-applied" or "package-named" || crash is ['u', 'p', 'd', 'a', 't', 'e', '-', >= '1' and <= '6'])
                    {
                        testCrash = crash;
                        testCrashGeneration = separator < 0 ? null : value[(separator + 1)..];
                    }

                    break;

                case "melody.strict":
                    isStrict = ParseBoolFlag(value);
                    break;

                case "melody.watchdog_sec":
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedWatchdog))
                    {
                        watchdogSec = parsedWatchdog;
                    }

                    break;

                case "melody.name":
                    if (IsMachineName(value))
                    {
                        machineName = value;
                    }
                    else
                    {
                        ignored.Add(token);
                    }

                    break;

                case "melody.set":
                    if (BootSetting.Parse(value) is { } setting)
                    {
                        settings.Add(setting);
                    }
                    else
                    {
                        ignored.Add(BootSetting.DescribeInvalid(value));
                    }

                    break;

                case "melody.recovery":
                    recovery = value == "console" ? RecoveryRequest.Console : ParseBoolFlag(value) ? RecoveryRequest.Rescue : RecoveryRequest.None;
                    break;

                case "melody.os":
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        osImageDevice = value;
                    }

                    break;
            }
        }

        return new BootConfig(
            mode: mode,
            prebuilt: prebuiltExplicit,
            consoleDevice: melodyConsole ?? kernelConsole,
            graceSeconds: graceSec,
            maxAttempts: maxAttempts,
            rootDevice: rootDevice,
            rawParameters: raw,
            installTarget: installTarget,
            installForce: installForce,
            osImageDevice: osImageDevice,
            efiCrashLogEnabled: efiCrashLog,
            testCrash: testCrash,
            testCrashGeneration: testCrashGeneration,
            recovery: recovery,
            copy: BootCopy.Parse(raw.GetValueOrDefault("melody.copy"), raw.GetValueOrDefault("melody.esp")),
            watchdogSeconds: watchdogSec,
            confirmSeconds: confirmSec,
            reportSeconds: reportSec,
            machineName: machineName,
            settings: settings,
            ignoredParameters: ignored,
            isStrict: isStrict);
    }

    private static bool ParseBoolFlag(string value) =>
        value is "1" or "true" or "TRUE" or "True" or "yes" or "on";

    internal static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            return value[1..^1];
        }

        return value;
    }

    /// <summary>Splits a command line into its words. A space between quotes does not end a word, and the quotes stay.</summary>
    internal static List<string> Tokenize(string input)
    {
        var result = new List<string>();
        int i = 0;
        int len = input.Length;
        while (i < len)
        {
            while (i < len && char.IsWhiteSpace(input[i]))
            {
                i++;
            }

            if (i >= len)
            {
                break;
            }

            int start = i;
            bool inQuotes = false;
            while (i < len && (inQuotes || !char.IsWhiteSpace(input[i])))
            {
                if (input[i] == '"')
                {
                    inQuotes = !inQuotes;
                }

                i++;
            }

            result.Add(input[start..i]);
        }

        return result;
    }
}
