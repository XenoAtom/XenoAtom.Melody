// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux;
using XenoAtom.Linux.IO;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>The way into the sandbox of a real process.</summary>
/// <param name="supervisor">Starts the debuggers.</param>
/// <param name="loop">The loop of the manager.</param>
/// <param name="access">The descriptors. They belong to the process.</param>
/// <param name="processId">The process.</param>
internal sealed class LinuxDevelopmentAccess(ComponentSupervisor supervisor, ServiceLoop loop, SandboxAccess access, int processId) : IDevelopmentAccess, IDisposable
{
    private readonly CancellationTokenSource _ended = new();
    private Task _accepting = Task.CompletedTask;

    public bool HasHotReload => access.HotReload is not null;

    public Task<OwnedFd?> AcceptHotReloadAsync(CancellationToken cancellationToken)
    {
        Task<OwnedFd?> accepting = AcceptHotReloadAsync(_accepting, cancellationToken);
        _accepting = accepting;
        return accepting;
    }

    public OwnedFd ConnectDiagnostics() => access.ConnectDiagnostics(processId);

    public IDebuggerProcess StartDebugger(DebuggerLaunch launch) => new LinuxDebuggerProcess(loop, supervisor.StartDebugger(access, launch));

    /// <summary>Ends what waits. On the loop, before the end of the descriptors.</summary>
    public void Dispose() => _ended.Cancel();

    private async Task<OwnedFd?> AcceptHotReloadAsync(Task previous, CancellationToken cancellationToken)
    {
        // The loop can watch the socket only once, and a call that was cancelled needs another turn to end.
        await previous.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        if (_ended.IsCancellationRequested) return null;
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ended.Token);
        using LoopWatch watch = loop.Watch(access.HotReload!);
        while (true)
        {
            LinuxResult<OwnedFd> accepted = access.AcceptHotReload();
            if (accepted.IsSuccess) return accepted.Value;
            if (accepted.Error != LinuxError.TryAgain) accepted.ThrowIfError("accept the connection for Hot Reload");
            try
            {
                await watch.WaitAsync(EpollEvents.In, ending.Token);
            }
            catch (OperationCanceledException) when (_ended.IsCancellationRequested)
            {
                return null;
            }
        }
    }
}
