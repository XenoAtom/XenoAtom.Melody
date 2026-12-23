// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

// A person with a debugger beside a service. The process can stand still for as long as the person thinks, and its end is no failure when the debugger has ended it.
internal sealed partial class ServiceManager
{
    /// <summary>How long after its debugger a process can end, so that the debugger was the reason. Nobody knows which of the two ends is seen first.</summary>
    private static readonly TimeSpan s_debuggerRest = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Tells whether a debugger is connected to a process. As long as it is, the process has no time limit: neither until it is ready, nor for the answer to a ping. Afterwards the limit begins again.
    /// Who stops the service does not wait for the person. On the loop.
    /// </summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="process">The process. Nothing happens when the service has another one now.</param>
    /// <param name="isConnected">Whether a debugger is connected.</param>
    internal void SetDebugger(string service, IServiceProcess process, bool isConnected)
    {
        using Scope scope = Enter();
        if (_byId.GetValueOrDefault(service)?.Instance is not { } instance || instance.Process != process || instance.HasDebugger == isConnected) return;
        instance.HasDebugger = isConnected;
        if (!isConnected) instance.DebuggerLeft = _time.GetTimestamp();
        _hasChanged = true;
        if (instance.Service.State is ServiceState.Starting or ServiceState.Ready) BeginLimit(instance);
    }

    /// <summary>Begins the time limit of a process that starts, or the pause before the next ping of one that is ready.</summary>
    private void BeginLimit(Instance instance)
    {
        Service service = instance.Service;
        service.Timer?.Cancel();
        service.Timer = null;
        instance.Pings++;
        if (instance.HasDebugger) return;
        if (service.State == ServiceState.Ready)
        {
            service.Timer = new LoopTimer(this, s_pingInterval, () => SendPing(instance));
            return;
        }
        TimeSpan limit = instance.Process.StartInfo.WaitForDebugger && instance.DebuggerLeft is null ? DebuggerWait.MaxTime + s_startTimeout : s_startTimeout;
        service.Timer = new LoopTimer(this, limit, () => OnHang(instance, $"It was not ready after {limit.TotalSeconds:0} seconds."));
    }

    /// <summary>Gets whether the debugger has killed the process, which an editor calls the end of the debugging. A signal such as SIGABRT is a crash as always, because the developer wants its report.</summary>
    private bool IsEndedByDebugger(Instance instance, ServiceExit exit) =>
        exit is { Signal: 9, HasUsedAllMemory: false } && (instance.HasDebugger || (instance.DebuggerLeft is { } left && _time.GetElapsedTime(left) <= s_debuggerRest));

    /// <summary>Lets a service start again at once whose process a debugger has ended.</summary>
    private void StartAfterDebugger(Instance instance)
    {
        Service service = instance.Service;
        Log.Info($"A debugger has ended {service.Id} (pid {instance.ProcessId}). It starts again.");
        service.Pending ??= (service.Reason!, service.RequestedBy!);

        // As after a restart by hand: who waits for the service goes on waiting.
        if (service.State != ServiceState.Ready || instance.IsDownRaised) return;
        instance.IsDownRaised = true;
        _notices.Enqueue(new Notice(service, null, "A debugger has ended it."));
    }
}
