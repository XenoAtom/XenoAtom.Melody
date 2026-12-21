// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System;
using System.Diagnostics;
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
        var lockPath = Path.Combine(_plan.VmStateDirectory, ".runner.lock");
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

        try
        {
            if (!process.Start())
                throw new InvalidOperationException($"Failed to start QEMU process '{_plan.ExecutablePath}'.");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _process = process;
        }
        catch
        {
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
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(3000);
                }
            }
            catch
            {
                // Ignore teardown errors during Dispose.
            }
            finally
            {
                process.Dispose();
            }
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

    private void CleanupStaleSockets()
    {
        if (_stateLock is null) return;
        TryDeleteSocketFile(_plan.QmpEndpoint);
        TryDeleteSocketFile(_plan.SerialEndpoint);
        if (_plan.DevChannelEndpoint is not null)
        {
            TryDeleteSocketFile(_plan.DevChannelEndpoint);
        }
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
