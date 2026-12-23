// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Melody.Diagnostics;

namespace XenoAtom.Melody.CrashService;

/// <summary>Keeps reports of what the kernel has written about its own crashes. PID 1 counts those records as boots that failed, so they stay until <see cref="Confirm"/>.</summary>
/// <remarks>Any thread can use it. The methods wait for the disk.</remarks>
internal sealed class KernelCrashes(string pstoreDirectory, CrashStore store)
{
    private static readonly Logger Log = LogManager.GetLogger("crash");
    private readonly Lock _gate = new();
    private readonly KernelCrashLog _log = new(pstoreDirectory, runDirectory: string.Empty);
    private KernelCrash[]? _unsaved;

    /// <summary>Reads the records at the start. What fails is tried again by <see cref="Confirm"/>.</summary>
    internal void Read()
    {
        try
        {
            Save();
        }
        catch (Exception exception) when (CrashReporter.IsStorageError(exception))
        {
            Log.Error($"The crashes of the kernel are not saved yet: {exception.Message}");
        }
    }

    /// <summary>Erases the records whose reports are on the disk.</summary>
    /// <exception cref="IOException">A report is not on the disk, and nothing was erased, or a record cannot be erased. The other storage errors of <see cref="CrashReporter.IsStorageError"/> are possible too.</exception>
    internal void Confirm()
    {
        lock (_gate)
        {
            Save();
            if (_log.EraseRecords() is { } failure) throw failure;
        }
    }

    private void Save()
    {
        lock (_gate)
        {
            if (_unsaved is null)
            {
                _log.ReadRecords(out IOException? failure);
                if (failure is not null) Log.Warn($"{failure.Message} They stay where they are.");
                int older = Math.Max(0, _log.Crashes.Count - CrashReportStore.MaxReportsPerComponent);
                if (older > 0) Log.Warn($"The kernel has crashed {_log.Crashes.Count} times. The oldest {older} get no report.");
                _unsaved = [.. _log.Crashes.Skip(older)];
            }

            var unsaved = new List<KernelCrash>();
            foreach (KernelCrash crash in _unsaved)
            {
                (bool isNew, bool isSaved) = store.AddKernelCrash(crash);
                if (isNew) Log.Error($"The kernel failed at {crash.Time.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC ({crash.Reason}): {crash.Cause}");
                if (!isSaved) unsaved.Add(crash);
            }

            _unsaved = [.. unsaved];
            if (unsaved.Count > 0) throw new IOException("The reports of the crashes of the kernel cannot be written.");
        }
    }
}
