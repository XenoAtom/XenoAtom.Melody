// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;
using XenoAtom.Logging;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Bootstrap;

/// <summary>
/// Exit action requested by the operator from the immutable serial <see cref="RecoveryConsole"/>.
/// </summary>
public enum RecoveryAction
{
    /// <summary>Retry launching the active/newly-built generation.</summary>
    RetryLaunch = 0,

    /// <summary>Sync filesystems and reboot the machine, also after a rollback to the other copy of the system.</summary>
    Reboot = 1,

    /// <summary>Sync filesystems and power off the machine.</summary>
    PowerOff = 2,

    /// <summary>Input stream closed (EOF) or canceled.</summary>
    Exit = 3,

    /// <summary>The installer has already mounted the installed disk on <c>/melody</c>.</summary>
    Installed = 4,

    /// <summary>The operator chose a generation by rebuilding or rolling back.</summary>
    GenerationSelected = 5,
}

/// <summary>
/// Immutable PID 1 serial recovery console entered when no healthy OS generation can be launched.
/// Supports <c>help</c>, <c>status</c>, <c>logs</c>, <c>crashes</c>, <c>disks</c>, <c>retry</c>, <c>install</c>, <c>rebuild</c>, <c>rollback</c>, <c>reboot</c>, and <c>poweroff</c>.
/// </summary>
public sealed class RecoveryConsole
{
    private readonly TextReader _input;
    private readonly TextWriter _output;
    private static readonly Logger Log = LogManager.GetLogger("recovery");
    private readonly Func<string> _statusProvider;
    private readonly Func<CancellationToken, Task<(bool Succeeded, string Message)>> _rebuildHandler;
    private readonly Func<(RecoveryAction? Next, string Message)> _rollbackHandler;
    private readonly Func<string>? _disksProvider;
    private readonly Func<string, bool, CancellationToken, Task<(bool Succeeded, string Message)>>? _installHandler;
    private readonly Func<string>? _crashesProvider;
    private readonly Func<bool, string?>? _logProvider;

    /// <summary>Gets or sets what to do each time before the console waits for a command.</summary>
    internal Action? BeforeInput { get; init; }

    internal Func<Task<string?>, Task<string?>> WaitForInput { get; init; } = static read => read;

    private Task<string?> ReadLineAsync(CancellationToken cancellationToken) =>
        WaitForInput(Task.Run(_input.ReadLine, CancellationToken.None).WaitAsync(cancellationToken));

    /// <summary>
    /// Initializes a new <see cref="RecoveryConsole"/>.
    /// </summary>
    public RecoveryConsole(
        TextReader input,
        TextWriter output,
        Func<string> statusProvider,
        Func<CancellationToken, Task<(bool Succeeded, string Message)>> rebuildHandler,
        Func<(RecoveryAction? Next, string Message)> rollbackHandler,
        Func<string>? disksProvider = null,
        Func<string, bool, CancellationToken, Task<(bool Succeeded, string Message)>>? installHandler = null,
        Func<string>? crashesProvider = null,
        Func<bool, string?>? logProvider = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(statusProvider);
        ArgumentNullException.ThrowIfNull(rebuildHandler);
        ArgumentNullException.ThrowIfNull(rollbackHandler);

        _input = input;
        _output = output;
        _statusProvider = statusProvider;
        _rebuildHandler = rebuildHandler;
        _rollbackHandler = rollbackHandler;
        _disksProvider = disksProvider;
        _installHandler = installHandler;
        _crashesProvider = crashesProvider;
        _logProvider = logProvider;
    }

    /// <summary>
    /// Runs the interactive serial recovery prompt until the operator requests a relaunch,
    /// reboot, poweroff, or the input stream closes.
    /// </summary>
    public async Task<RecoveryAction> RunAsync(string reason, CancellationToken cancellationToken = default)
    {
        await _output.WriteLineAsync("============================================================").ConfigureAwait(false);
        await _output.WriteLineAsync("MELODY OS STAGE 1 RECOVERY CONSOLE").ConfigureAwait(false);
        await _output.WriteLineAsync($"Reason: {reason}").ConfigureAwait(false);
        await _output.WriteLineAsync("Commands: status | logs | crashes | disks | retry | install <dev> | rebuild | rollback | reboot | poweroff | help").ConfigureAwait(false);
        await _output.WriteLineAsync("============================================================").ConfigureAwait(false);
        await _output.FlushAsync(cancellationToken).ConfigureAwait(false);

        while (!cancellationToken.IsCancellationRequested)
        {
            BeforeInput?.Invoke();
            await _output.WriteAsync("melody-recovery> ").ConfigureAwait(false);
            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);

            // Console.In is a synchronous TextReader; isolate the blocking read so
            // shutdown can interrupt recovery even without another console keystroke.
            string? line = await ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                return RecoveryAction.Exit;
            }

            string trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            string[] parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string command = parts[0].ToLowerInvariant();

            try
            {
                switch (command)
                {
                    case "help":
                        await _output.WriteLineAsync("Available commands:").ConfigureAwait(false);
                        await _output.WriteLineAsync("  status        - Show boot record, active generation, and kernel features").ConfigureAwait(false);
                        await _output.WriteLineAsync("  logs [warnings] - Show the latest messages of this boot: PID 1, Stage 2 and the kernel").ConfigureAwait(false);
                        await _output.WriteLineAsync("  crashes       - List crash reports and show the newest one").ConfigureAwait(false);
                        await _output.WriteLineAsync("  disks         - List detected block storage devices and partition status").ConfigureAwait(false);
                        await _output.WriteLineAsync("  retry         - Retry the failed boot step without rebuilding or rolling back").ConfigureAwait(false);
                        await _output.WriteLineAsync("  install <dev> - Erase a writable whole disk and install Melody (standalone MelodyOS disks are protected)").ConfigureAwait(false);
                        await _output.WriteLineAsync("  rebuild       - Run isolated offline build and attempt boot").ConfigureAwait(false);
                        await _output.WriteLineAsync("  rollback      - Go back to the previous generation of this image, or restart with the other copy of the system").ConfigureAwait(false);
                        await _output.WriteLineAsync("  reboot        - Sync filesystems and restart system").ConfigureAwait(false);
                        await _output.WriteLineAsync("  poweroff      - Sync filesystems and power off system").ConfigureAwait(false);
                        break;

                    case "retry":
                        return RecoveryAction.RetryLaunch;

                    case "disks":
                        await _output.WriteLineAsync(_disksProvider?.Invoke() ?? "Disk enumeration is unavailable.").ConfigureAwait(false);
                        break;

                    case "install":
                        if (_installHandler is null)
                        {
                            await _output.WriteLineAsync("Installer is unavailable in this environment.").ConfigureAwait(false);
                            break;
                        }

                        if (parts.Length < 2)
                        {
                            await _output.WriteLineAsync("Usage: install <device>   (example: install /dev/vda)").ConfigureAwait(false);
                            break;
                        }

                        string targetDev = parts[1];
                        await _output.WriteLineAsync($"WARNING: This will ERASE and partition '{targetDev}' (GPT: FAT32 ESP + ext4 MelodyData).").ConfigureAwait(false);
                        await _output.WriteAsync($"Type YES to confirm installing Melody onto '{targetDev}': ").ConfigureAwait(false);
                        await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
                        string? confirm = await ReadLineAsync(cancellationToken).ConfigureAwait(false);
                        if (!string.Equals(confirm?.Trim(), "YES", StringComparison.Ordinal))
                        {
                            await _output.WriteLineAsync("Installation cancelled.").ConfigureAwait(false);
                            break;
                        }

                        await _output.WriteLineAsync($"Installing Melody onto '{targetDev}'...").ConfigureAwait(false);
                        await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
                        (bool installed, string installMsg) = await _installHandler(targetDev, true, cancellationToken).ConfigureAwait(false);
                        await _output.WriteLineAsync(installMsg).ConfigureAwait(false);
                        if (installed)
                        {
                            await _output.WriteLineAsync("Installation succeeded; launching installed Melody OS.").ConfigureAwait(false);
                            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
                            return RecoveryAction.Installed;
                        }

                        break;

                    case "status":
                        await _output.WriteLineAsync(_statusProvider()).ConfigureAwait(false);
                        break;

                    case "logs":
                        await _output.WriteLineAsync(FormatLogs(parts)).ConfigureAwait(false);
                        break;

                    case "crashes":
                        await _output.WriteLineAsync(_crashesProvider?.Invoke() ?? "Crash reports are unavailable.").ConfigureAwait(false);
                        break;

                    case "rebuild":
                        await _output.WriteLineAsync("Starting isolated offline rebuild...").ConfigureAwait(false);
                        await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
                        (bool rebuilt, string buildMsg) = await _rebuildHandler(cancellationToken).ConfigureAwait(false);
                        await _output.WriteLineAsync(buildMsg).ConfigureAwait(false);
                        if (rebuilt)
                        {
                            await _output.WriteLineAsync("Rebuild succeeded; returning to supervision loop.").ConfigureAwait(false);
                            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
                            return RecoveryAction.GenerationSelected;
                        }

                        break;

                    case "rollback":
                        (RecoveryAction? next, string rollMsg) = _rollbackHandler();
                        await _output.WriteLineAsync(rollMsg).ConfigureAwait(false);
                        if (next is { } action)
                        {
                            await _output.WriteLineAsync(action == RecoveryAction.Reboot ? "Syncing filesystems and rebooting..." : "Rollback selected; returning to supervision loop.").ConfigureAwait(false);
                            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
                            return action;
                        }

                        break;

                    case "reboot":
                        await _output.WriteLineAsync("Syncing filesystems and rebooting...").ConfigureAwait(false);
                        await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
                        return RecoveryAction.Reboot;

                    case "poweroff":
                        await _output.WriteLineAsync("Syncing filesystems and powering off...").ConfigureAwait(false);
                        await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
                        return RecoveryAction.PowerOff;

                    default:
                        await _output.WriteLineAsync($"Unknown command '{command}'. Type 'help' for available commands.").ConfigureAwait(false);
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error(ex, $"Command '{command}' failed.");
                await _output.WriteLineAsync($"Command failed: {ex.Message}").ConfigureAwait(false);
            }

            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        return RecoveryAction.Exit;
    }

    // The kernel log shows what Stage 2 said before it failed. Without it, the memory of PID 1 always works.
    private string FormatLogs(string[] command)
    {
        ReadOnlySpan<string> arguments = command.AsSpan(1);
        bool warningsOnly = arguments is [.., var last] && last.Equals("warnings", StringComparison.OrdinalIgnoreCase);
        if (warningsOnly) arguments = arguments[..^1];
        int boot = 0;
        if (arguments.Length > 1 || (arguments.Length == 1 && !int.TryParse(arguments[0], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out boot)) || boot > 0)
            return "Usage: logs [warnings]";
        if (boot < 0) return "This console only shows the log of this boot. Stage 2 has those of the boots before.";
        return _logProvider?.Invoke(warningsOnly) ?? SystemLog.FormatRecent(100);
    }
}
