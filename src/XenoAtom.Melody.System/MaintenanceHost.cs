// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// What Stage 2 does in the setup and in the rescue mode, in the place of the display and the apps. It prepares the disk and goes on with the normal system. When that is not possible, and in the
/// rescue mode, it tells somebody at the machine why, and what can be done, and then waits.
/// </summary>
internal sealed class MaintenanceHost : ISystemHost, IDisposable
{
    private const string Line = "================================================================================";

    private static readonly Logger Log = LogManager.GetLogger("system");

    private readonly BootTarget _target;
    private readonly TextWriter _console;
    private readonly Func<string, CancellationToken, Task<string?>> _prepareDisk;
    private readonly Func<CancellationToken, Task<bool>> _waitForPowerButton;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _lock = new();
    private SystemEnd? _end;

    /// <summary>Creates the host.</summary>
    /// <param name="target">What PID 1 asks for.</param>
    /// <param name="console">The console of the machine.</param>
    /// <param name="prepareDisk">Prepares a disk. It returns <see langword="null"/>, or why the disk is not ready.</param>
    /// <param name="waitForPowerButton">Waits until somebody presses the power button. It returns <see langword="false"/> after a cancellation.</param>
    internal MaintenanceHost(BootTarget target, TextWriter console, Func<string, CancellationToken, Task<string?>> prepareDisk, Func<CancellationToken, Task<bool>> waitForPowerButton)
    {
        _target = target;
        _console = console;
        _prepareDisk = prepareDisk;
        _waitForPowerButton = waitForPowerButton;
        ShutdownToken = _shutdown.Token;
    }

    /// <inheritdoc />
    public SystemEnd End
    {
        get
        {
            lock (_lock) return _end ?? SystemEnd.Stop;
        }
    }

    /// <inheritdoc />
    public CancellationToken ShutdownToken { get; }

    /// <inheritdoc />
    public void RequestShutdown(SystemEnd end = SystemEnd.Stop)
    {
        lock (_lock)
        {
            if (_end is not null) return;
            _end = end;
        }

        Log.Info($"Stage 2 ends: {end}.");
        _shutdown.Cancel();
    }

    /// <inheritdoc />
    public async Task<SystemEnd> RunAsync(CancellationToken cancellationToken = default)
    {
        using CancellationTokenRegistration registration = cancellationToken.Register(() => RequestShutdown());
        Task button = WatchPowerButtonAsync();
        try
        {
            string? problem = _target.Disk is { } disk ? await _prepareDisk(disk, ShutdownToken).ConfigureAwait(false) : _target.Reason;
            if (problem is null)
            {
                RequestShutdown(SystemEnd.Restart);
            }
            else if (!ShutdownToken.IsCancellationRequested)
            {
                Log.Error($"The {_target.Name} mode waits for somebody: {problem}");
                await ShowAsync(problem).ConfigureAwait(false);
                await Task.Delay(Timeout.Infinite, ShutdownToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        catch (OperationCanceledException) when (ShutdownToken.IsCancellationRequested)
        {
        }
        catch
        {
            RequestShutdown(SystemEnd.Failure);
            throw;
        }
        finally
        {
            await button.ConfigureAwait(false);
        }
        return End;
    }

    /// <summary>Disposes the token. The host must have ended.</summary>
    public void Dispose() => _shutdown.Dispose();

    private async Task WatchPowerButtonAsync()
    {
        try
        {
            if (!await _waitForPowerButton(ShutdownToken).ConfigureAwait(false)) return;
            Log.Info("The power button was pressed.");
            RequestShutdown(SystemEnd.PowerOff);
        }
        catch (Exception exception)
        {
            // Everything else still works.
            Log.Error(exception, "The power button has no effect.");
        }
    }

    private async Task ShowAsync(string problem)
    {
        // The console of the kernel is the last thing that works on a machine without a network.
        await _console.WriteLineAsync($"""
            {Line}
            MELODY OS - {(_target.Disk is null ? "RESCUE" : "SETUP")} MODE
            {(_target.Disk is null ? "The normal system does not run" : $"The disk '{_target.Disk}' is not ready")}: {problem}

            Ctrl+Alt+Del      Restarts the machine and tries the normal system again
            Power button      Switches the machine off
            The services run, so a PC that is connected can read the log and the crashes.
            If this mode comes back at each start, add melody.recovery=console to the kernel command line. It opens the console of PID 1:
            'retry' starts the normal system, and 'rollback' goes back to an earlier one.
            {Line}
            """).ConfigureAwait(false);
        await _console.FlushAsync().ConfigureAwait(false);
    }
}
