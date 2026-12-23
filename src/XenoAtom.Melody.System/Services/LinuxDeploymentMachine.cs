// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using Microsoft.Win32.SafeHandles;
using XenoAtom.JsonRpc;
using XenoAtom.Linux;
using XenoAtom.Linux.FileSystem;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.SystemHost;

/// <summary>The machine of a <see cref="DeploymentManager"/>: it asks the services of this machine. On the loop.</summary>
/// <param name="client">Opens their contracts.</param>
/// <param name="update">Writes the other copy of the system from a disk, on any thread.</param>
/// <param name="end">Stops everything, and then sends a message to PID 1. It must not wait.</param>
internal sealed class LinuxDeploymentMachine(SystemClient client, Func<string, string?, CancellationToken, Task<DiskUpdate>> update, Action<SystemMessage> end) : IDeploymentMachine
{
    // The log returns at most this many.
    private const int MaxMessages = 1000;

    private static readonly Logger Log = LogManager.GetLogger("deploy");

    /// <summary>
    /// Mounts the folders for services and for debuggers from the PC. The rest of <c>/run</c> has <c>noexec</c>, with which .NET cannot load an assembly. An earlier System of this boot can have mounted
    /// them already.
    /// </summary>
    internal static void MountFolders()
    {
        Mount(DeploymentStorage.ServicesFolder, DeploymentCheck.ServicesSize, "No service can be deployed");
        Mount($"{DeploymentRecord.Folder}/{DebuggerFiles.FolderName}", DeploymentCheck.DebuggersSize, "No debugger can start");
    }

    private static void Mount(string folder, long size, string effect)
    {
        if (File.ReadLines("/proc/self/mountinfo").Any(line => line.Split(' ')[4] == folder)) return;
        MountStepResult mount = EarlySystemInit.MountVirtualFs(folder, "tmpfs", MountAttrFlags.NoSuid | MountAttrFlags.NoDev, $"size={size}");
        if (!mount.Succeeded) Log.Error($"{effect}: {folder} cannot be mounted ({mount.Error}).");
    }

    public Task<Stream> OpenFileAsync(string sha256, CancellationToken cancellationToken) => AskAsync<IDevlink, Stream>(async devlink =>
    {
        OwnedFd file = await devlink.OpenFileAsync(sha256, cancellationToken);
        return new FileStream(new SafeFileHandle(file.Detach(), ownsHandle: true), FileAccess.Read, bufferSize: 0);
    });

    public Task<LogEntry[]> GetMessagesAsync(string component, TimeSpan since, CancellationToken cancellationToken) => AskAsync<ILog, LogEntry[]>(async log =>
    {
        var entries = new List<LogEntry>();
        await foreach (LogEntry entry in log.QueryAsync(new LogQuery(Component: component, Count: MaxMessages), cancellationToken))
        {
            if (entry.Uptime >= since) entries.Add(entry);
        }
        return entries.ToArray();
    });

    public Task<string?> FindCrashReportAsync(string component, TimeSpan since, CancellationToken cancellationToken) => AskAsync<ICrash, string?>(async crashes =>
    {
        // The clock can have been set meanwhile. Then a report of the same service from before is better than none.
        DateTimeOffset start = DateTimeOffset.UtcNow - (TimeSpan.FromMilliseconds(Environment.TickCount64) - since);
        return (await crashes.ListAsync(cancellationToken)).FirstOrDefault(crash => crash.Component == component && crash.Time >= start)?.Id;
    });

    public Task StartGenerationAsync(string generation)
    {
        end(new SystemMessage(SystemMessageKind.Restart, generation));
        return Task.CompletedTask;
    }

    // It writes some hundred megabytes, and the loop has to answer PID 1 meanwhile.
    public Task<DiskUpdate> UpdateFromDiskAsync(string disk, string? extraArguments, CancellationToken cancellationToken) => Task.Run(() => update(disk, extraArguments, cancellationToken), CancellationToken.None);

    public void Reboot() => end(new SystemMessage(SystemMessageKind.Reboot));

    private async Task<TResult> AskAsync<T, TResult>(Func<T, Task<TResult>> ask) where T : class
    {
        JsonRpcConnection connection = client.Open<T>();
        try
        {
            return await ask(connection.GetClient<T>());
        }
        finally
        {
            _ = connection.CloseAsync();
        }
    }
}
