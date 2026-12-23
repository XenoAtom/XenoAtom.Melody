// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>The way into the sandbox of a real process.</summary>
/// <remarks>The port for Hot Reload closes when the agent has its connection, or when it cannot come any more. So nothing of it stays in the network of the service, or in the one of the machine.</remarks>
internal sealed class LinuxDevelopmentAccess : IDevelopmentAccess, IDisposable
{
    /// <summary>Somebody on the network of the machine can connect to the port again and again. This leaves the loop free for everything else.</summary>
    private static readonly TimeSpan s_pause = TimeSpan.FromMilliseconds(50);

    private readonly ServiceLoop _loop;
    private readonly SandboxAccess _access;
    private readonly int _processId;
    private readonly CancellationTokenSource _ended = new();
    private Task _accepting = Task.CompletedTask;

    /// <summary>Creates the object. On the loop.</summary>
    /// <param name="loop">The loop of the manager.</param>
    /// <param name="access">The descriptors. They belong to the process.</param>
    /// <param name="processId">The process.</param>
    /// <param name="startTimeout">How long the process has until it is ready. The agent connects before the first code of the service runs.</param>
    internal LinuxDevelopmentAccess(ServiceLoop loop, SandboxAccess access, int processId, TimeSpan startTimeout)
    {
        _loop = loop;
        _access = access;
        _processId = processId;
        if (HasHotReload) _ = EndHotReloadAsync(startTimeout);
    }

    public bool HasHotReload => _access.HotReload is not null;

    public Task<OwnedFd?> AcceptHotReloadAsync(CancellationToken cancellationToken)
    {
        Task<OwnedFd?> accepting = AcceptHotReloadAsync(_accepting, cancellationToken);
        _accepting = accepting;
        return accepting;
    }

    public OwnedFd ConnectDiagnostics() => _access.ConnectDiagnostics(_processId);

    /// <summary>Ends what waits. On the loop, before the end of the descriptors.</summary>
    public void Dispose() => EndHotReload();

    private void EndHotReload()
    {
        _ended.Cancel();
        _access.EndHotReload();
    }

    private async Task EndHotReloadAsync(TimeSpan startTimeout)
    {
        await Task.Delay(startTimeout, _loop.Time, _ended.Token).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        EndHotReload();
    }

    private async Task<OwnedFd?> AcceptHotReloadAsync(Task previous, CancellationToken cancellationToken)
    {
        // The loop can watch the socket only once, and a call that was cancelled needs another turn to end.
        await previous.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        if (_ended.IsCancellationRequested) return null;
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _ended.Token);
        using LoopWatch watch = _loop.Watch(_access.HotReload!);
        try
        {
            while (true)
            {
                await watch.WaitAsync(EpollEvents.In, ending.Token);

                // It can have come in the same turn as the end of the process or of this call. It is then for the next call, or for nobody.
                ending.Token.ThrowIfCancellationRequested();
                LinuxResult<OwnedFd> accepted = _access.AcceptHotReload();
                if (accepted.IsSuccess)
                {
                    EndHotReload();
                    return accepted.Value;
                }
                if (accepted.Error != LinuxError.TryAgain) accepted.ThrowIfError("accept the connection for Hot Reload");
                await Task.Delay(s_pause, _loop.Time, ending.Token);
            }
        }
        catch (OperationCanceledException) when (_ended.IsCancellationRequested)
        {
            return null;
        }
    }
}
