// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Logging;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>A real debugger beside a service.</summary>
internal sealed class LinuxDebuggerProcess : IDebuggerProcess
{
    private static readonly TimeSpan s_groupTimeout = TimeSpan.FromSeconds(10);

    private static readonly Logger Log = LogManager.GetLogger("deploy");

    private readonly ServiceLoop _loop;
    private readonly DebuggerProcess _process;
    private readonly CancellationTokenSource _disposed = new();

    /// <summary>Begins to watch a process.</summary>
    /// <param name="loop">The loop of the manager.</param>
    /// <param name="process">The process, which belongs to this object from now on.</param>
    internal LinuxDebuggerProcess(ServiceLoop loop, DebuggerProcess process)
    {
        _loop = loop;
        _process = process;
        Disconnected = WaitForDisconnectAsync();
        Ended = WaitForEndAsync();
    }

    public int ProcessId => _process.Process.Pid;

    public Task Disconnected { get; }

    public Task<string> Ended { get; }

    public OwnedFd TakeConnection() => _process.TakeConnection();

    public void Kill() => _process.Process.KillGroup();

    public void Dispose()
    {
        _disposed.Cancel();
        _process.Dispose();
    }

    private async Task WaitForDisconnectAsync()
    {
        try
        {
            using LoopWatch watch = _loop.Watch(_process.Input);
            await watch.WaitAsync(EpollEvents.RdHup, _disposed.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (LinuxException exception)
        {
            // Without it, the debugger could stay when the PC has gone.
            Log.Error(exception, "The connection of a debugger cannot be watched, so the debugger ends.");
        }
    }

    private async Task<string> WaitForEndAsync()
    {
        await LinuxServiceLauncher.WaitForEndAsync(_loop, _process.Process);
        return await Task.Run(() =>
        {
            try
            {
                _process.KillAndRemoveGroup(s_groupTimeout);
                return _process.ReadErrors();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or TimeoutException or LinuxException)
            {
                Log.Error(exception, "Something of a debugger stays.");
                return string.Empty;
            }
        });
    }
}
