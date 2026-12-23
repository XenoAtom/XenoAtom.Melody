// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Logging;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.IO;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>Writes what Landlock refuses to the services to the log.</summary>
/// <remarks>All members can only be used on the loop.</remarks>
internal sealed class LandlockDenialWatch : IDisposable
{
    // A service that is refused something all the time must not keep the loop busy.
    private static readonly TimeSpan s_pause = TimeSpan.FromMilliseconds(100);

    private static readonly Logger Log = LogManager.GetLogger("landlock");

    private readonly ServiceLoop _loop;
    private LandlockDenialLog? _denials;
    private LoopWatch? _watch;
    private bool _isDisposed;

    private LandlockDenialWatch(ServiceLoop loop) => _loop = loop;

    /// <summary>Begins to write. The confinement does not depend on it, so a failure is only a warning.</summary>
    internal static LandlockDenialWatch Start(ServiceLoop loop)
    {
        var watch = new LandlockDenialWatch(loop);
        _ = watch.RunAsync();
        return watch;
    }

    /// <summary>Writes what is left, and stops.</summary>
    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _denials?.Poll();

        // The kernel removes the trace only when nobody reads it any more.
        _watch?.Dispose();
        _denials?.Dispose();
    }

    private async Task RunAsync()
    {
        // The kernel takes some milliseconds for it.
        LinuxResult<LandlockDenialLog> started = await Task.Run(LandlockDenialLog.TryStart);
        if (!started.TryGetValue(out LandlockDenialLog? denials))
        {
            Log.Warn($"The Landlock denials are not logged: {started.Error}.");
            return;
        }

        _denials = denials;
        if (_isDisposed)
        {
            denials.Dispose();
            return;
        }

        try
        {
            using LoopWatch watch = _watch = _loop.Watch(denials.Pipe!);
            while (denials.Pipe is not null)
            {
                await watch.WaitAsync(EpollEvents.In);
                while (denials.Poll()) await Task.Delay(s_pause);
                await Task.Delay(s_pause);
            }
        }
        catch (ObjectDisposedException) when (_isDisposed)
        {
        }
        catch (LinuxException exception)
        {
            Log.Warn($"The Landlock denials are not logged any more: {exception.Message}");
        }
    }
}
