// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.SystemHost;

/// <summary>Has the storage service prepare the disk of the machine, and decides whether its data can be lost.</summary>
/// <param name="manager">Has the loop.</param>
/// <param name="system">Connects System with the storage service.</param>
/// <param name="config">The parameters of the kernel. Only there, a person can allow that data is lost.</param>
/// <param name="time">The clock.</param>
/// <param name="gate">Keeps other writers away from the disk until the last attempt ends.</param>
internal sealed class SetupRunner(ServiceManager manager, SystemClient system, BootConfig config, TimeProvider time, ChangeGate gate)
{
    /// <summary>How long the preparation can go on without any progress. A large disk that has a slow sector still makes some.</summary>
    internal static readonly TimeSpan ProgressLimit = TimeSpan.FromMinutes(10);

    /// <summary>How often it begins, when the storage service ends in between.</summary>
    internal const int MaxTries = 3;

    /// <summary>The time until it begins again.</summary>
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(1);

    private static readonly Logger Log = LogManager.GetLogger("setup");

    /// <summary>Prepares a disk. From any thread.</summary>
    /// <param name="disk">The path of the disk.</param>
    /// <param name="cancellationToken">Ends the preparation before its next step.</param>
    /// <returns><see langword="null"/> when the disk is ready, or why it is not.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was cancelled.</exception>
    internal async Task<string?> RunAsync(string disk, CancellationToken cancellationToken)
    {
        string? problem = null;
        await manager.Loop.InvokeAsync(async () => problem = await RunOnLoopAsync(disk, cancellationToken)).ConfigureAwait(false);
        return problem;
    }

    private async Task<string?> RunOnLoopAsync(string disk, CancellationToken cancellationToken)
    {
        if (gate.Busy is { } busy) return busy;
        using ChangeGate.Pass pass = gate.Enter($"System is preparing the disk '{disk}'. Wait until it is ready, and try again.", PackagesErrorCodes.Busy);
        DiskInfo? first = null;
        bool erases = false;
        for (int attempt = 1; ; attempt++)
        {
            using var limit = new CancellationTokenSource(ProgressLimit, time);
            using var both = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellationToken);
            JsonRpcConnection? connection = null;
            try
            {
                connection = system.Open<IStorage>();
                IStorage storage = connection.GetClient<IStorage>();
                DiskInfo? found = Array.Find(await storage.ListDisksAsync(both.Token), info => info.Path == disk);
                if (found is null) return "There is no such disk any more.";
                if (first is null)
                {
                    first = found;
                    erases = MayErase(found);
                    Log.Info($"Preparing the disk '{disk}' ('{found.Model}', {found.Bytes} bytes, {found.Content}){(erases ? ". Its data is lost, as melody.install_force=1 asks" : "")}.");
                }
                else if (found.Model != first.Model || found.Bytes != first.Bytes)
                {
                    // The permission was not for this one.
                    return "Another disk has its name now.";
                }

                PrepareProgress? last = null;
                await foreach (PrepareProgress progress in storage.PrepareDiskAsync(disk, new PrepareOptions(erases), both.Token))
                {
                    limit.CancelAfter(ProgressLimit);
                    if (progress.Step == PrepareSteps.Done)
                    {
                        Log.Info($"The disk '{disk}' is ready.");
                        return null;
                    }
                    if (last?.Step == progress.Step && last.Percent / 10 == progress.Percent / 10) continue;
                    last = progress;
                    Log.Info($"Preparing '{disk}': {progress.Step} {progress.Percent} %.");
                }
                return "The storage service has stopped before the last step.";
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return $"Nothing has happened for {ProgressLimit.TotalMinutes:0} minutes.";
            }
            catch (JsonRpcException exception) when (exception.Code == JsonRpcErrorCodes.Unavailable && attempt < MaxTries)
            {
                Log.Warn($"The storage service has ended, and prepares the disk again: {exception.Message}");
            }
            catch (JsonRpcException exception) when (exception.Code == StorageErrorCodes.DiskProtected && !erases && first is { IsBootDisk: false, IsReadOnly: false } && CanBeErased(first))
            {
                return $"{exception.Message} If all data of this disk can be lost, start with melody.install={disk} melody.install_force=1.";
            }
            catch (Exception exception) when (exception is JsonRpcException or LinuxException)
            {
                return exception.Message;
            }
            finally
            {
                if (connection is not null) _ = connection.CloseAsync();
            }
            await Task.Delay(RetryDelay, time, cancellationToken);
        }
    }

    /// <summary>Only when a person names this one disk.</summary>
    private bool MayErase(DiskInfo disk) => config.InstallForce && config.InstallTarget == disk.Path && CanBeErased(disk);

    /// <summary>
    /// Only when the service has read what is on the disk, and it is not Melody. A machine that keeps the option would otherwise lose its data on the day on which a sector cannot be read: PID 1 does
    /// not find the file system then, and a disk that could not be read for a moment can be the one of Melody.
    /// </summary>
    private static bool CanBeErased(DiskInfo disk) => disk.Content is DiskContent.Blank or DiskContent.Other;
}
