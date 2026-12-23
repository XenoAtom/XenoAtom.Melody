// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;

namespace XenoAtom.Melody.SystemHost;

/// <summary>What Stage 2 does beside the services, until something ends it.</summary>
internal abstract class SystemHostBase : IDisposable
{
    private static readonly Logger Log = LogManager.GetLogger("system");

    private readonly CancellationTokenSource _shutdown = new();
    private readonly Lock _lock = new();
    private SystemEnd? _end;
    private string? _nextGeneration;

    private protected SystemHostBase() => ShutdownToken = _shutdown.Token;

    /// <summary>Gets why it ends. Before it was asked to, this is <see cref="SystemEnd.Stop"/>.</summary>
    internal SystemEnd End
    {
        get
        {
            lock (_lock) return _end ?? SystemEnd.Stop;
        }
    }

    /// <summary>Gets the generation that starts after <see cref="SystemEnd.Restart"/>, or <see langword="null"/> when the request did not name one.</summary>
    internal string? NextGeneration
    {
        get
        {
            lock (_lock) return _nextGeneration;
        }
    }

    /// <summary>Gets a token that is canceled when it was asked to end.</summary>
    internal CancellationToken ShutdownToken { get; }

    /// <summary>Gets what it does, for the log: "the preparation of the disk".</summary>
    internal abstract string Work { get; }

    /// <summary>Asks it to end. Only the first request counts. From any thread.</summary>
    /// <param name="end">Why it ends.</param>
    /// <param name="nextGeneration">The generation that starts after <see cref="SystemEnd.Restart"/>.</param>
    internal void RequestShutdown(SystemEnd end = SystemEnd.Stop, string? nextGeneration = null)
    {
        lock (_lock)
        {
            if (_end is not null) return;
            (_end, _nextGeneration) = (end, nextGeneration);
        }

        Log.Info($"Stage 2 ends: {end}.");
        _shutdown.Cancel();
    }

    /// <summary>Works until it was asked to end.</summary>
    /// <returns>Why it has ended.</returns>
    internal async Task<SystemEnd> RunAsync()
    {
        try
        {
            await WorkAsync(ShutdownToken).ConfigureAwait(false);
            await Task.Delay(Timeout.Infinite, ShutdownToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        catch (OperationCanceledException) when (ShutdownToken.IsCancellationRequested)
        {
        }
        catch
        {
            RequestShutdown(SystemEnd.Failure);
            throw;
        }
        return End;
    }

    /// <summary>Does the work. It can end long before the host.</summary>
    /// <param name="cancellationToken"><see cref="ShutdownToken"/>.</param>
    private protected abstract Task WorkAsync(CancellationToken cancellationToken);

    /// <summary>Disposes the token. The host must have ended.</summary>
    public void Dispose() => _shutdown.Dispose();
}
