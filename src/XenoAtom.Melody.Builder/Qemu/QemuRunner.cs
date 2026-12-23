// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using XenoAtom.Melody.Builder.Alpine;

namespace XenoAtom.Melody.Builder.Qemu;

/// <summary>
/// Manages launching, monitoring, and cleanly tearing down a QEMU virtual machine instance
/// from a <see cref="QemuLaunchPlan"/>.
/// </summary>
public sealed class QemuRunner : IAsyncDisposable, IDisposable
{
    private const string LockFileName = ".runner.lock";
    private const string ProcessIdFileName = "qemu.pid";

    private readonly QemuLaunchPlan _plan;
    private Process? _process;
    private bool _disposed;
    private FileStream? _stateLock;

    // dev owns a fresh template copy. The lower-level run command supplies its own writable store.
    internal QemuUefiFirmware? FirmwareTemplate { get; init; }

    /// <summary>
    /// Initializes a new <see cref="QemuRunner"/> for the specified launch plan.
    /// </summary>
    /// <param name="plan">The QEMU launch plan.</param>
    public QemuRunner(QemuLaunchPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        _plan = plan;
    }

    /// <summary>
    /// Gets the underlying <see cref="QemuLaunchPlan"/>.
    /// </summary>
    public QemuLaunchPlan Plan => _plan;

    /// <summary>
    /// Gets a value indicating whether the QEMU process is currently running.
    /// </summary>
    public bool IsRunning => _process is { HasExited: false };

    /// <summary>
    /// Gets the OS process ID of the launched QEMU process, or <see langword="null"/> if not started.
    /// </summary>
    public int? ProcessId => _process?.Id;

    /// <summary>
    /// Starts the QEMU process with private state directory setup and non-shell argument invocation.
    /// </summary>
    /// <param name="onStandardOutput">Optional callback receiving lines from QEMU stdout.</param>
    /// <param name="onStandardError">Optional callback receiving lines from QEMU stderr.</param>
    /// <exception cref="InvalidOperationException">Thrown if QEMU is already running or fails to start.</exception>
    /// <exception cref="FileNotFoundException">Thrown if the configured QEMU executable cannot be found.</exception>
    public void Start(Action<string>? onStandardOutput = null, Action<string>? onStandardError = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_process is { HasExited: false })
        {
            throw new InvalidOperationException("QEMU process is already running.");
        }

        if (!File.Exists(_plan.ExecutablePath))
        {
            throw new FileNotFoundException($"QEMU executable not found: '{_plan.ExecutablePath}'.", _plan.ExecutablePath);
        }

        _process?.Dispose();
        _process = null;
        HostPathSafety.RejectLinks(_plan.VmStateDirectory);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(_plan.VmStateDirectory);
        else Directory.CreateDirectory(_plan.VmStateDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var lockPath = Path.Combine(_plan.VmStateDirectory, LockFileName);
        HostPathSafety.RejectLinks(lockPath);
        _stateLock ??= new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (FirmwareTemplate is not null)
        {
            // Only refresh NVRAM after acquiring the private VM lock. A second launcher
            // must not truncate the store being used by the first QEMU process.
            QemuFirmwareLocator.PreparePerVmVars(FirmwareTemplate, _plan.VmStateDirectory);
        }
        CleanupStaleSockets();

        var psi = new ProcessStartInfo
        {
            FileName = Path.GetFullPath(_plan.ExecutablePath),
            WorkingDirectory = _plan.VmStateDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
        };

        foreach (var arg in _plan.Arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        var process = new Process
        {
            StartInfo = psi,
            EnableRaisingEvents = true,
        };

        if (onStandardOutput is not null)
        {
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    onStandardOutput(e.Data);
                }
            };
        }

        if (onStandardError is not null)
        {
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    onStandardError(e.Data);
                }
            };
        }

        var started = false;
        try
        {
            started = process.Start();
            if (!started)
                throw new InvalidOperationException($"Failed to start QEMU process '{_plan.ExecutablePath}'.");
            WriteProcessId(process);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _process = process;
        }
        catch
        {
            if (started) Kill(process, TimeSpan.FromSeconds(3));
            process.Dispose();
            _stateLock.Dispose();
            _stateLock = null;
            throw;
        }
    }

    /// <summary>
    /// Waits for the QEMU process to exit, terminating the process tree cleanly if <paramref name="cancellationToken"/> is triggered.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The QEMU process exit code.</returns>
    public async Task<int> WaitForExitAsync(CancellationToken cancellationToken = default)
    {
        var process = _process ?? throw new InvalidOperationException("QEMU process has not been started.");
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            await StopAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Terminates the QEMU process tree and waits up to <paramref name="gracePeriod"/> for it to exit,
    /// and cleans up per-VM Unix sockets.
    /// </summary>
    /// <param name="gracePeriod">Grace period to wait before force-killing.</param>
    public async Task StopAsync(TimeSpan? gracePeriod = null)
    {
        var process = _process;
        if (process is null)
        {
            CleanupStaleSockets();
            _stateLock?.Dispose();
            _stateLock = null;
            return;
        }

        var timeout = gracePeriod ?? TimeSpan.FromSeconds(3);
        try
        {
            if (!process.HasExited)
            {
                using var cts = new CancellationTokenSource(timeout);
                try
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort teardown.
                }
            }
        }
        finally
        {
            DeleteProcessIdIfEnded(process);
            process.Dispose();
            _process = null;
            CleanupStaleSockets();
            _stateLock?.Dispose();
            _stateLock = null;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var process = _process;
        _process = null;
        if (process is not null)
        {
            Kill(process, TimeSpan.FromSeconds(3));
            DeleteProcessIdIfEnded(process);
            process.Dispose();
        }

        CleanupStaleSockets();
        _stateLock?.Dispose();
        _stateLock = null;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await StopAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Ends the QEMU process that an interrupted program left running in a VM directory.
    /// </summary>
    /// <remarks>
    /// The number of a process can belong to another program later. So a process is ended only when its name and its start time are
    /// those of the QEMU process that was started here, and when no runner uses the directory.
    /// </remarks>
    /// <param name="vmStateDirectory">The directory of the VM, as in <see cref="QemuLaunchPlan.VmStateDirectory"/>.</param>
    /// <returns><see langword="false"/> when a runner still uses the directory, or its QEMU process did not end.</returns>
    internal static bool StopLeftover(string vmStateDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vmStateDirectory);
        if (!Directory.Exists(vmStateDirectory)) return true;

        FileStream stateLock;
        try
        {
            stateLock = new FileStream(Path.Combine(vmStateDirectory, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return false; // The runner of this VM is still there.
        }

        using (stateLock)
        {
            var processIdPath = Path.Combine(vmStateDirectory, ProcessIdFileName);
            if (!File.Exists(processIdPath)) return true;

            var parts = File.ReadAllText(processIdPath).Split(' ', StringSplitOptions.TrimEntries);
            if (parts.Length != 2 || !int.TryParse(parts[0], CultureInfo.InvariantCulture, out var processId) ||
                !long.TryParse(parts[1], CultureInfo.InvariantCulture, out var startTicks))
            {
                return true;
            }

            Process process;
            try
            {
                process = Process.GetProcessById(processId);
            }
            catch (ArgumentException)
            {
                File.Delete(processIdPath);
                return true;
            }

            using (process)
            {
                if (!IsQemuStartedAt(process, new DateTime(startTicks, DateTimeKind.Utc))) return true;
                Kill(process, TimeSpan.FromSeconds(5));
                DeleteProcessIdIfEnded(processIdPath, process);
                return process.HasExited;
            }
        }
    }

    private static bool IsQemuStartedAt(Process process, DateTime startTimeUtc)
    {
        try
        {
            // Linux computes the start time from the time of the boot, which is not exact.
            return process.ProcessName.StartsWith("qemu-system", StringComparison.OrdinalIgnoreCase) &&
                   (process.StartTime.ToUniversalTime() - startTimeUtc).Duration() < TimeSpan.FromSeconds(1);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false; // It ended meanwhile, or belongs to another user.
        }
    }

    private void WriteProcessId(Process process)
    {
        DateTime startTime;
        try
        {
            startTime = process.StartTime;
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
            return; // Nothing is left to end. The caller reads why it ended.
        }

        File.WriteAllText(
            Path.Combine(_plan.VmStateDirectory, ProcessIdFileName),
            string.Create(CultureInfo.InvariantCulture, $"{process.Id} {startTime.ToUniversalTime().Ticks}"));
    }

    private void DeleteProcessIdIfEnded(Process process)
        => DeleteProcessIdIfEnded(Path.Combine(_plan.VmStateDirectory, ProcessIdFileName), process);

    private static void DeleteProcessIdIfEnded(string processIdPath, Process process)
    {
        try
        {
            if (process.HasExited) File.Delete(processIdPath);
        }
        catch
        {
            // A file that stays is harmless: the start time in it matches no other process.
        }
    }

    private static void Kill(Process process, TimeSpan timeout)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(timeout);
            }
        }
        catch
        {
            // Best-effort teardown.
        }
    }

    private void CleanupStaleSockets()
    {
        if (_stateLock is null) return;
        TryDeleteSocketFile(_plan.QmpEndpoint);
        TryDeleteSocketFile(_plan.SerialEndpoint);
        if (_plan.DevChannelEndpoint is not null)
        {
            TryDeleteSocketFile(_plan.DevChannelEndpoint);
        }
        if (_plan.RpcEndpoint is not null) TryDeleteSocketFile(_plan.RpcEndpoint);
    }

    private void TryDeleteSocketFile(string endpoint)
    {
        if (!Path.IsPathFullyQualified(endpoint)) return;
        var parent = Path.GetDirectoryName(Path.GetFullPath(endpoint));
        if (string.Equals(parent, Path.GetFullPath(_plan.VmStateDirectory),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
            endpoint.EndsWith(".sock", StringComparison.OrdinalIgnoreCase) && File.Exists(endpoint))
        {
            try
            {
                File.Delete(endpoint);
            }
            catch
            {
                // Best-effort socket cleanup.
            }
        }
    }
}
