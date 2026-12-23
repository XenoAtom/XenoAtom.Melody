// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// What System does so that no crash is lost and no crashed process hangs. While the crash service is ready, the kernel sends it all dumps, and each crashed process waits until its dump is received.
/// At all other times, the kernel writes a file. System also gives the service what only System can see: the reports of .NET, how each process has ended, and what an earlier System has left.
/// </summary>
/// <remarks>Everything runs on the loop of the manager, except the work with files.</remarks>
internal sealed class ServiceCrashes : IDisposable
{
    /// <summary>The service that receives the crashes.</summary>
    internal const string CrashService = "melody.crash";

    /// <summary>How many ended processes wait for the crash service. A service that crashes all the time would otherwise fill the memory while no crash service runs.</summary>
    internal const int MaxEnded = 16;

    /// <summary>How many processes of the crash service get the same crash. When all of them have ended without storing it, it may be the reason. It is less than the failures after which the service does not start again.</summary>
    internal const int MaxReceivers = 3;

    /// <summary>The time until System tries again.</summary>
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

    /// <summary>How long a crashed process waits for the next process of the crash service. One that takes longer hangs.</summary>
    internal static readonly TimeSpan ReceiverDelay = TimeSpan.FromSeconds(15);

    /// <summary>A process that crashed just before the kernel got its new setting reaches the socket within this time.</summary>
    internal static readonly TimeSpan LastConnectionDelay = TimeSpan.FromSeconds(1);

    private static readonly Logger Log = LogManager.GetLogger("services");

    private readonly ServiceManager _manager;
    private readonly SystemClient _system;
    private readonly CrashFiles _files;
    private readonly TimeProvider _time;
    private readonly bool _hasCrashService;

    // What the service does not have yet: first what an earlier System has left, then the processes that have ended, the oldest first.
    private readonly List<Crash> _waiting = [];
    private IServiceProcess? _process;
    private CancellationTokenSource _processChanged = new();
    private Crash? _passing;
    private bool _hasSearched;
    private bool _isBootConfirmed;
    private bool _isWorking;
    private bool _isPassing;
    private bool _isSocketUsed;
    private bool _isDisposed;

    /// <summary>Creates the object.</summary>
    /// <param name="plan">Tells whether there is a crash service.</param>
    /// <param name="manager">Tells when the crash service comes and goes.</param>
    /// <param name="system">Connects System with the crash service.</param>
    /// <param name="files">The kernel and the disk.</param>
    /// <param name="time">The clock.</param>
    internal ServiceCrashes(BootPlan plan, ServiceManager manager, SystemClient system, CrashFiles files, TimeProvider time)
    {
        _manager = manager;
        _system = system;
        _files = files;
        _time = time;
        _hasCrashService = plan.Find(CrashService) is not null;
        manager.Ready += OnReady;
        manager.Down += OnDown;
        manager.Changed += OnChanged;
        manager.IsReceiving = service => service == CrashService && _isPassing;
    }

    /// <summary>Gets how many crashes System keeps, because the service does not have them yet.</summary>
    internal int Count => _waiting.Count;

    /// <summary>A process has ended. When a signal has ended it, the crash service gets what is known about it.</summary>
    /// <param name="service">The service of the process.</param>
    /// <param name="processId">The process.</param>
    /// <param name="exit">How it has ended.</param>
    /// <param name="reportFolder">The folder in which .NET may have left a report. It belongs to this object from now on.</param>
    internal void Add(string service, int processId, ServiceExit exit, OwnedFd? reportFolder)
    {
        // A process that hangs can leave a report and still be killed later, so SIGKILL is a reason to look for one.
        if (exit.Signal is not { } signal || !_hasCrashService || _isDisposed)
        {
            reportFolder?.Dispose();
            return;
        }

        _waiting.Add(new Crash(service, processId) { Folder = reportFolder, Signal = IsCrash(signal) ? signal : null, Time = _time.GetUtcNow() });
        if (_waiting.Count(static crash => crash.File is null) > MaxEnded)
        {
            Crash oldest = _waiting.Find(crash => crash.File is null && crash != _passing)!;
            Log.Warn($"The crash of {oldest.Component} (pid {oldest.ProcessId}) gets no report, because no crash service has taken it.");
            Remove(oldest);
        }
        _ = PassAllAsync();
    }

    /// <summary>This boot works, so the crash service can erase the kernel panics of the boots before. When all services stop, the crash service stops only after that.</summary>
    internal void ConfirmBoot()
    {
        if (!_hasCrashService || _isDisposed) return;
        _isBootConfirmed = true;
        _ = PassAllAsync();
    }

    /// <summary>Lets go of everything. What an earlier System has left stays on the disk.</summary>
    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;
        _manager.Ready -= OnReady;
        _manager.Down -= OnDown;
        _manager.Changed -= OnChanged;
        SetProcess(null);
        foreach (Crash crash in _waiting) crash.Folder?.Dispose();
        _waiting.Clear();
    }

    private static bool IsCrash(int signal) => signal is
        3 or 4 or 5 or 6 or 7 or 8 or 11 or 24 or 25 or 31; // The signals with a core dump, see signal(7).

    private void OnReady(string service, IServiceProcess process)
    {
        if (service != CrashService) return;
        SetProcess(process);
        try
        {
            _files.UseSocket();
            _isSocketUsed = true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Error(exception, "The kernel does not send the crashes to the crash service.");
        }
        _ = PassAllAsync();
    }

    private void OnDown(string service, string reason)
    {
        // One that was never ready has changed nothing.
        if (service != CrashService || _process is null) return;
        SetProcess(null);
        try
        {
            // Those that wait already are for the next process of the service.
            if (_isSocketUsed) _files.UseFiles();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Error(exception, "A process that crashes now may hang, because the crash service does not run.");
        }
        if (_isSocketUsed) _ = ReleaseLateAsync();
    }

    private void OnChanged()
    {
        // When the service does not come back, nobody else would let these processes end.
        if (!_isSocketUsed || _process is not null || IsComing()) return;
        _isSocketUsed = false;
        _ = ReleaseWaitingAsync();
    }

    private bool IsComing() => Array.Find(_manager.List(), static status => status.Id == CrashService)!.State is not (ServiceState.Failed or ServiceState.Stopped);

    // A service that hangs at each start is coming for ever.
    private async Task ReleaseLateAsync()
    {
        CancellationToken processChanged = _processChanged.Token;
        await Task.Delay(ReceiverDelay, _time, processChanged).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        if (!processChanged.IsCancellationRequested) ReleaseWaiting();
    }

    private async Task ReleaseWaitingAsync()
    {
        ReleaseWaiting();
        await Task.Delay(LastConnectionDelay, _time);
        if (!_isDisposed && _process is null && !IsComing()) ReleaseWaiting();
    }

    private void ReleaseWaiting()
    {
        try
        {
            if (_files.ReleaseWaiting() is > 0 and var count) Log.Warn($"{count} crashes get no dump, because the crash service does not run.");
        }
        catch (LinuxException exception)
        {
            Log.Error(exception, "Crashed processes may hang, because the crash service does not run.");
        }
    }

    private void SetProcess(IServiceProcess? process)
    {
        _process = process;
        _processChanged.Cancel();
        _processChanged = new CancellationTokenSource();
    }

    /// <summary>Gives the service everything that waits, one after the other, until nothing is left or the service ends.</summary>
    private async Task PassAllAsync()
    {
        if (_isWorking) return;
        _isWorking = true;
        string? lastProblem = null;
        while (_process is { } process && (!_hasSearched || _waiting.Count > 0 || _isBootConfirmed))
        {
            CancellationToken processChanged = _processChanged.Token;
            _isPassing = true;
            string? problem = await TryPassAllAsync(process);
            if (problem is null || _process != process) continue;
            if (problem != lastProblem) Log.Warn($"The crash service does not store everything yet: {problem}");
            lastProblem = problem;
            EndPassing();
            await Task.Delay(RetryDelay, _time, processChanged).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
        _isWorking = false;
        EndPassing();
    }

    // When all services stop, the crash service can go now. It does not wait for another attempt: a disk that is full is still full then.
    private void EndPassing()
    {
        _isPassing = false;
        _manager.ReviewStop();
    }

    /// <returns>Why something is left that the service can take later, or <see langword="null"/>.</returns>
    private async Task<string?> TryPassAllAsync(IServiceProcess process)
    {
        JsonRpcConnection? connection = null;
        try
        {
            if (!_hasSearched)
            {
                IReadOnlyList<SystemCrashFile> files = await FindAsync();
                _hasSearched = true;
                if (_isDisposed) return null;
                _waiting.InsertRange(0, files.Select(static file => new Crash(SystemContracts.Provider, file.ProcessId) { File = file }));
                if (_process != process) return null;
            }

            connection = _system.Open<ICrash>();
            ICrash service = connection.GetClient<ICrash>();
            while (_waiting.Count > 0)
            {
                Crash crash = _passing = _waiting[0];
                if (crash.Receiver != process && ++crash.ReceiverCount > MaxReceivers)
                {
                    // A file of an earlier System stays for the next boot.
                    Log.Error($"The crash of {crash.Component} (pid {crash.ProcessId}) gets no report, because the crash service has ended {MaxReceivers} times without storing it.");
                    Remove(crash);
                    continue;
                }
                crash.Receiver = process;
                await PassAsync(service, crash);
                if (_isDisposed) return null;
                Remove(crash);
            }

            if (_isBootConfirmed)
            {
                await service.BootConfirmedAsync();
                _isBootConfirmed = false;
            }
            return null;
        }
        catch (Exception exception) when (exception is JsonRpcException or LinuxException)
        {
            return exception.Message;
        }
        finally
        {
            _passing = null;
            if (connection is not null) _ = connection.CloseAsync();
        }
    }

    private async Task<IReadOnlyList<SystemCrashFile>> FindAsync()
    {
        try
        {
            return await Task.Run(_files.Find);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Error(exception, "What an earlier System has left when it crashed cannot be read. It stays for the next one.");
            return [];
        }
    }

    /// <exception cref="JsonRpcException">The service cannot store it now.</exception>
    private async Task PassAsync(ICrash service, Crash crash)
    {
        if (crash.File is { } file)
        {
            // One that cannot be read stays for the next System. What comes after it must not wait: the kernel panics count until the service knows that this boot works.
            if (await PassFileAsync(service, crash, file.Kind, () => _files.Open(file))) await DeleteAsync(file);
            return;
        }

        if (crash.Folder is { } folder)
        {
            await PassFileAsync(service, crash, CrashFile.RuntimeReport, () => _files.OpenReport(folder));
            folder.Dispose();
            crash.Folder = null;
        }
        if (crash.Signal is { } signal) await TryAsync(crash, () => service.AddExitAsync(crash.Component, crash.ProcessId, signal, crash.Time));
    }

    /// <returns><see langword="false"/> when the file cannot be read.</returns>
    private static async Task<bool> PassFileAsync(ICrash service, Crash crash, CrashFile kind, Func<OwnedFd?> open)
    {
        OwnedFd? file;
        try
        {
            file = await Task.Run(open);
        }
        catch (Exception exception) when (exception is LinuxException or IOException or UnauthorizedAccessException)
        {
            Log.Warn($"What {crash.Component} (pid {crash.ProcessId}) has left when it crashed cannot be read: {exception.Message}");
            return false;
        }

        if (file is null) return true;
        using (file) await TryAsync(crash, () => service.AddFileAsync(kind, crash.Component, crash.ProcessId, file));
        return true;
    }

    /// <summary>Calls the service. When it refuses for good, there is nothing to wait for.</summary>
    private static async Task TryAsync(Crash crash, Func<Task> call)
    {
        try
        {
            await call();
        }
        catch (JsonRpcException exception) when (exception.Code is JsonRpcErrorCodes.Exhausted or JsonRpcErrorCodes.InvalidParams)
        {
            Log.Warn($"The crash service does not take what {crash.Component} (pid {crash.ProcessId}) has left when it crashed: {exception.Message}");
        }
    }

    private async Task DeleteAsync(SystemCrashFile file)
    {
        try
        {
            await Task.Run(() => _files.Delete(file));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The service knows a crash that it gets twice.
            Log.Warn($"'{file.Path}' cannot be deleted: {exception.Message}");
        }
    }

    private void Remove(Crash crash)
    {
        _waiting.Remove(crash);
        crash.Folder?.Dispose();
    }

    /// <summary>A crash that the service does not have yet.</summary>
    private sealed class Crash(string component, int processId)
    {
        internal string Component => component;

        internal int ProcessId => processId;

        /// <summary>Gets the file of an earlier System. Then nothing else is known.</summary>
        internal SystemCrashFile? File { get; init; }

        /// <summary>Gets or sets the folder in which .NET may have left a report, until the service has it.</summary>
        internal OwnedFd? Folder { get; set; }

        /// <summary>Gets the signal that ended the process, when it is one of a crash.</summary>
        internal int? Signal { get; init; }

        internal DateTimeOffset Time { get; init; }

        /// <summary>Gets or sets the last process of the crash service that got this crash.</summary>
        internal IServiceProcess? Receiver { get; set; }

        /// <summary>Gets or sets how many processes of the crash service got it.</summary>
        internal int ReceiverCount { get; set; }
    }
}
