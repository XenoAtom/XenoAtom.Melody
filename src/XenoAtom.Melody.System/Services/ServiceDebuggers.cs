// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// The debuggers that the PC has sent, one for a service. Each one runs beside the process of its service, and ends with this process and with the connection of the PC. Nothing of it stays: no
/// process, no group, no file.
/// </summary>
/// <remarks>Everything runs on the loop of the manager.</remarks>
internal sealed class ServiceDebuggers
{
    /// <summary>How many debuggers can run at the same time. Each one can use 512 MiB.</summary>
    internal const int MaxDebuggers = 4;

    /// <summary>How long a debugger has to let go of the service and to end by itself, after the editor or the service has gone.</summary>
    internal static readonly TimeSpan EndTimeout = TimeSpan.FromSeconds(5);

    /// <summary>How long a service has to tell that no debugger is attached any more.</summary>
    internal static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan s_killTimeout = TimeSpan.FromSeconds(15);

    private static readonly Logger Log = LogManager.GetLogger("deploy");

    private readonly ServiceManager _manager;
    private readonly ServiceDevelopment _development;
    private readonly DebuggerFiles _files;
    private readonly TimeProvider _time;

    /// <summary>The services that have a debugger or get one, with a task that ends when they can have the next one.</summary>
    private readonly Dictionary<string, TaskCompletionSource> _debuggers = new(StringComparer.Ordinal);

    /// <summary>Those of <see cref="_debuggers"/> whose debugger ends.</summary>
    private readonly HashSet<string> _ending = new(StringComparer.Ordinal);

    /// <summary>Creates the object.</summary>
    /// <param name="manager">The services.</param>
    /// <param name="development">Finds the process of a service, or starts a new one that waits.</param>
    /// <param name="files">The files of the debuggers.</param>
    /// <param name="time">The clock.</param>
    internal ServiceDebuggers(ServiceManager manager, ServiceDevelopment development, DebuggerFiles files, TimeProvider time)
    {
        _manager = manager;
        _development = development;
        _files = files;
        _time = time;
    }

    /// <summary>Starts a debugger beside a service.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="start">The debugger. Everything in it can have any value.</param>
    /// <param name="by">Who asks for it.</param>
    /// <param name="cancellationToken">Stops the start. A service that was started again for the debugger then starts once more without it.</param>
    /// <returns>The standard input and output of the debugger. The caller disposes it, which ends the debugger.</returns>
    /// <exception cref="JsonRpcException">The request is wrong (<see cref="JsonRpcErrorCodes.InvalidParams"/>), the service or a file is not there (<see cref="JsonRpcErrorCodes.NotFound"/>), the service has
    /// no diagnostics (<see cref="DeployErrorCodes.NoDiagnostics"/>) or does not start (<see cref="DeployErrorCodes.StartFailed"/>), or it is not possible now (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
    internal async Task<OwnedFd> OpenAsync(string service, DebuggerStart start, string by, CancellationToken cancellationToken)
    {
        if (DeploymentCheck.FindDebuggerProblem(start) is { } mistake) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, mistake);
        if (!start.FromStart) _development.GetProcess(service);
        else _manager.Explain(service, 0); // It fails when there is no such service.

        // An editor starts the next debugger at once after the one before.
        while (_debuggers.TryGetValue(service, out TaskCompletionSource? before))
        {
            if (!_ending.Contains(service)) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{service} has a debugger already. End that one first.");
            await before.Task.WaitAsync(cancellationToken);
        }
        if (_debuggers.Count >= MaxDebuggers) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The machine has {MaxDebuggers} debuggers already, for {string.Join(", ", _debuggers.Keys.Order(StringComparer.Ordinal))}. End one of them first.");

        _debuggers.Add(service, new TaskCompletionSource());
        IServiceProcess? process = null;
        string? folder = null;
        try
        {
            // First the files. When one is not there, nothing has happened to the service.
            folder = await _files.AddAsync(start, cancellationToken);
            process = start.FromStart ? await _development.RestartForDebuggerAsync(service, by, cancellationToken) : _development.GetProcess(service);
            cancellationToken.ThrowIfCancellationRequested();
            IDebuggerProcess debugger = StartProcess(service, process, new DebuggerLaunch(folder, start.Program, start.Arguments));
            Log.Info($"The debugger {start.Program} by {by} looks into {service} (pid {process.ProcessId}).");
            _manager.SetDebugger(service, process, isConnected: true);
            _ = WatchAsync(service, process, debugger, folder);
            return debugger.TakeConnection();
        }
        catch
        {
            _ending.Add(service);
            _ = EndAsync(service, process, null, folder);
            throw;
        }
    }

    private static IDebuggerProcess StartProcess(string service, IServiceProcess process, DebuggerLaunch launch)
    {
        try
        {
            return process.Development!.StartDebugger(launch);
        }
        catch (Exception exception) when (exception is LinuxException or IOException or UnauthorizedAccessException or TimeoutException)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"The debugger of {service} does not start. It has to be a program for the processor of this machine and for Linux with musl. {exception.Message}", exception);
        }
        catch (ObjectDisposedException exception)
        {
            throw new JsonRpcException(JsonRpcErrorCodes.WrongState, $"{service} has just ended. Try again.", exception);
        }
    }

    /// <summary>Waits for the end of the debugger, of its connection or of the service, whatever comes first.</summary>
    private async Task WatchAsync(string service, IServiceProcess process, IDebuggerProcess debugger, string folder)
    {
        await Task.WhenAny(debugger.Disconnected, debugger.Ended, process.Ended);
        _ending.Add(service);
        await EndAsync(service, process, debugger, folder);
    }

    /// <summary>Ends what is left of a debugger, and lets the service go on.</summary>
    private async Task EndAsync(string service, IServiceProcess? process, IDebuggerProcess? debugger, string? folder)
    {
        try
        {
            if (debugger is not null) await EndProcessAsync(service, debugger);
            if (process is not null) await ReleaseAsync(service, process, hadDebugger: debugger is not null);
        }
        catch (Exception exception)
        {
            Log.Error(exception, $"The end of the debugger of {service} has failed.");
        }
        finally
        {
            if (process is not null) _manager.SetDebugger(service, process, isConnected: false);
            debugger?.Dispose();
            if (folder is not null) await _files.RemoveAsync(folder);
            _ending.Remove(service);
            _debuggers.Remove(service, out TaskCompletionSource? ended);
            ended!.SetResult();
        }
    }

    private async Task EndProcessAsync(string service, IDebuggerProcess debugger)
    {
        if (!await EndsAsync(debugger.Ended, EndTimeout))
        {
            debugger.Kill();
            if (!await EndsAsync(debugger.Ended, s_killTimeout))
            {
                Log.Error($"The debugger of {service} (pid {debugger.ProcessId}) does not die.");
                return;
            }
        }
        string errors = await debugger.Ended;
        if (errors.Length > 0) Log.Warn($"The debugger of {service} has written: {ServiceManager.Clean(errors)}");
        Log.Info($"The debugger of {service} has gone.");
    }

    /// <summary>
    /// Makes sure that the service works without its debugger. .NET does not notice the end of a debugger that has not let go of it: at its next event, such as a new thread, the whole process
    /// stands still for ever. Such a process is ended, and so is one that still waits for a debugger. The service starts again at once.
    /// </summary>
    private async Task ReleaseAsync(string service, IServiceProcess process, bool hadDebugger)
    {
        if (process.Ended.IsCompleted) return;
        bool isWaiting = process.StartInfo.WaitForDebugger && _manager.Explain(service, 0).Status.State == ServiceState.Starting;
        if (!isWaiting && (!hadDebugger || await IsReleasedAsync(process))) return;
        if (process.Ended.IsCompleted) return;
        Log.Warn(isWaiting
            ? $"{service} waits for a debugger, and has none any more. It starts again without one."
            : $"The debugger of {service} has ended without letting go of it, and .NET does not go on after that. The service starts again.");
        _manager.SetDebugger(service, process, isConnected: true);
        process.Kill();
        await EndsAsync(process.Ended, s_killTimeout);
    }

    private async Task<bool> IsReleasedAsync(IServiceProcess process)
    {
        try
        {
            return !await process.Control.IsDebuggerAttachedAsync(CancellationToken.None).WaitAsync(AnswerTimeout, _time);
        }
        catch (Exception exception) when (exception is JsonRpcException or TimeoutException)
        {
            return false;
        }
    }

    private async Task<bool> EndsAsync(Task task, TimeSpan time)
    {
        try
        {
            await task.WaitAsync(time, _time);
        }
        catch (TimeoutException)
        {
        }
        return task.IsCompleted;
    }
}
