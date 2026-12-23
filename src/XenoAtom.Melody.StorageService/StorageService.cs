// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Runtime.CompilerServices;
using System.Threading.Channels;
using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;

namespace XenoAtom.Melody.StorageService;

/// <summary>Knows the disks of the machine, and prepares one for Melody when System asks for it.</summary>
/// <remarks>Everything that touches a disk can wait for seconds, or for minutes when all of it is read. So it never runs on the loop.</remarks>
[MelodyService("melody.storage")]
[UseDevice("disks", ReadWrite = true)]
[UseProgram("mkfs.fat")]
[UseProgram("mke2fs")]
[ServiceLimits(MemoryMiB = 128)]
internal sealed class StorageService(ServiceContext context, TimeProvider time, IDevices devices) : IStorage, IServiceStart
{
    private static readonly TimeSpan s_retryDelay = TimeSpan.FromSeconds(1);

    private readonly Watched<DiskInfo[]?> _infos = new(null);
    private readonly SemaphoreSlim _reading = new(1);
    private readonly HashSet<string> _withHiddenData = [];
    private DeviceEntry[] _devices = [];
    private DiskList _disks = DiskList.Empty;
    private string[] _failures = [];
    private bool _isPreparing;

    /// <summary>Gets what the service needs from the kernel. A test replaces it.</summary>
    internal IDiskMachine Machine { get; init; } = new LinuxDiskMachine();

    public Task StartAsync(CancellationToken cancellationToken)
    {
        context.RunInBackground(WatchDevicesAsync);
        return Task.CompletedTask;
    }

    public async Task<DiskInfo[]> ListDisksAsync(CancellationToken cancellationToken)
    {
        await foreach (DiskInfo[] infos in WatchDisksAsync(cancellationToken)) return infos;
        throw new OperationCanceledException(cancellationToken);
    }

    public async IAsyncEnumerable<DiskInfo[]> WatchDisksAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (DiskInfo[]? infos in _infos.WatchAsync(cancellationToken))
        {
            if (infos is not null) yield return infos; // There is none before the first answer about the devices.
        }
    }

    public async IAsyncEnumerable<PrepareProgress> PrepareDiskAsync(string disk, PrepareOptions options, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options is { WithSystem: true, Id: null }) throw new JsonRpcException(JsonRpcErrorCodes.InvalidParams, "A disk for a system needs the id that ListDisksAsync has for it, so that no other one is erased.");
        if (_isPreparing) throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "Another disk is being prepared.");
        _isPreparing = true;
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, context.Stopping);
        Task preparation = Task.CompletedTask;
        try
        {
            await ListDisksAsync(cancellationToken);
            await ReadDisksAsync(); // The rules need the disks of now.
            Disk found = _disks.Find(disk) ?? throw new JsonRpcException(JsonRpcErrorCodes.NotFound, $"There is no disk {disk}.");
            Channel<PrepareProgress> progress = Channel.CreateUnbounded<PrepareProgress>();
            preparation = PrepareAsync(found, options, progress.Writer, ended.Token);
            await foreach (PrepareProgress item in progress.Reader.ReadAllAsync(cancellationToken)) yield return item;
        }
        finally
        {
            // Nobody may start the next preparation while a program of this one still writes.
            ended.Cancel();
            await preparation;
            _isPreparing = false;
        }
    }

    /// <summary>Prepares a disk, and ends the stream of its progress, with the reason if it failed. It never throws.</summary>
    private async Task PrepareAsync(Disk disk, PrepareOptions options, ChannelWriter<PrepareProgress> progress, CancellationToken cancellationToken)
    {
        context.Log.Info($"Preparing {disk.Path} ({disk.Model}, {disk.Facts.Bytes} bytes){(options.WithSystem ? " for a system" : "")}{(options.EraseExisting ? ", and erasing what is on it" : "")}");
        Exception? failure = null;
        try
        {
            DiskList disks = _disks;
            await Task.Run(() => new DiskPreparer(Machine).PrepareAsync(disks, disk, options, item => progress.TryWrite(item), cancellationToken), CancellationToken.None);
            _withHiddenData.Remove(disk.Path);
            await ReadDisksAsync();
            context.Log.Info($"{disk.Path} is ready");
            progress.TryWrite(new PrepareProgress(PrepareSteps.Done, 100));
        }
        catch (DiskProtectedException exception)
        {
            context.Log.Warn(exception.Message);
            failure = new JsonRpcException(StorageErrorCodes.DiskProtected, exception.Message);
            if (exception.HasData && _withHiddenData.Add(disk.Path)) await ReadDisksAsync();
        }
        catch (PreparationFailedException exception)
        {
            context.Log.Error(exception.Message);
            failure = new JsonRpcException(StorageErrorCodes.PreparationFailed, exception.Message);
            await ReadDisksAsync();
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        progress.Complete(failure);
    }

    private async Task WatchDevicesAsync(CancellationToken stopping)
    {
        string? lastReason = null;
        while (true)
        {
            try
            {
                await foreach (DeviceEntry[] entries in devices.WatchAsync("block", stopping))
                {
                    lastReason = null;
                    _devices = entries;
                    await ReadDisksAsync();
                }
            }
            catch (JsonRpcException exception)
            {
                // The end of this service would also end a program that formats a disk.
                if (exception.Message != lastReason) context.Log.Warn($"The devices are not known at the moment: {exception.Message}");
                lastReason = exception.Message;
            }
            await Task.Delay(s_retryDelay, time, stopping);
        }
    }

    /// <summary>Reads the disks again. The latest call sees all changes that came before it.</summary>
    private async Task ReadDisksAsync()
    {
        await _reading.WaitAsync();
        try
        {
            DeviceEntry[] entries = _devices;
            var failures = new List<string>();
            _disks = await Task.Run(() => DiskList.Read(entries, Machine, failures.Add));
            foreach (string failure in failures.Except(_failures)) context.Log.Warn(failure); // Once, and not again with each other device that comes or goes.
            _failures = [.. failures];

            _withHiddenData.RemoveWhere(path => _disks.Find(path) is null);
            DiskInfo[] infos = [.. _disks.Disks.Select(disk => disk.ToInfo()).Select(info => info.Content == DiskContent.Blank && _withHiddenData.Contains(info.Path) ? info with { Content = DiskContent.Other } : info)];
            if (_infos.Value is not { } previous || !previous.SequenceEqual(infos)) _infos.Value = infos;
        }
        finally
        {
            _reading.Release();
        }
    }
}
