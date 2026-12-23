// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.SystemHost;

/// <summary>
/// Writes the copy of the system that does not run, from another disk, and orders its trial at the next start of the machine.
/// </summary>
internal static class SystemUpdate
{
    private const string GenerationsFolder = "/melody/bin";
    private const int OrderStep = (int)SystemCopyStep.Complete + 1;

    private static readonly Logger Log = LogManager.GetLogger("update");

    /// <summary>Gets the generations of the machine, with the one of the image.</summary>
    /// <exception cref="InvalidDataException">The image has several generations, or one with an invalid id.</exception>
    internal static GenerationStore OpenGenerations()
    {
        var generations = new GenerationStore(GenerationsFolder);
        generations.UseImage(RootFileSystem.ImagePath + GenerationsFolder);
        return generations;
    }

    /// <summary>
    /// Writes and orders the other copy.
    /// </summary>
    /// <param name="config">The kernel parameters of this boot.</param>
    /// <param name="generationId">The generation of this process.</param>
    /// <param name="diskPath">The disk with the new version, such as <c>/dev/vdb</c>.</param>
    /// <param name="extraArguments">Kernel parameters to add to those of the new version, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Ends the update. The machine then starts the copy that runs.</param>
    /// <returns>What was written.</returns>
    /// <exception cref="JsonRpcException">There is no update, for the reason in the message. A failure while it is written is also in the log.</exception>
    public static async Task<DiskUpdate> RunAsync(BootConfig config, string generationId, string diskPath, string? extraArguments, CancellationToken cancellationToken)
    {
        if (config.Copy is not { } current) throw Refuse("The boot loader did not start this system, so there is no other copy to write.");
        try
        {
            IReadOnlyList<BlockDeviceInfo> disks = BlockDeviceDiscovery.EnumerateDisks();
            BlockDeviceInfo? disk = disks.FirstOrDefault(disk => disk.DevicePath == diskPath);
            if (disk is null) throw Refuse($"There is no disk {diskPath}.");
            if (disk == SystemCopies.FindDisk(disks, current.EspPartition)) throw Refuse($"This system was started from {diskPath}. An update needs another disk.");

            GenerationStore generations = OpenGenerations();
            using SystemDiskSource source = SystemDiskSource.Open(disk, extraArguments);
            using SystemCopies copies = SystemCopies.Open(current, disks, generations);
            char other = copies.Other.Letter;
            Log.Info($"Updating copy {other} of the system with version {source.Image.Version}, generation '{source.Image.Generation}', from {diskPath}.");

            var clock = Stopwatch.StartNew();
            await copies.WriteOtherAsync(source, step => StepDoneAsync((int)step, step.ToString()), cancellationToken).ConfigureAwait(false);
            copies.StartOtherOnce(waitForPc: false);
            await StepDoneAsync(OrderStep, "Ordered").ConfigureAwait(false);
            return new DiskUpdate(other.ToString(), source.Image.Version, source.Image.Generation);

            async Task StepDoneAsync(int number, string name)
            {
                Log.Info($"Update of copy {other}, step {number} of {OrderStep}: {name}, after {clock.ElapsedMilliseconds} ms.");
                await SystemTestCrash.StopUpdateAsync(config, generationId, number, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or JsonRpcException))
        {
            Log.Error(exception, "The update failed. This system stays the one that starts.");
            throw Refuse(exception.Message);
        }
    }

    private static JsonRpcException Refuse(string reason) => new(JsonRpcErrorCodes.WrongState, reason);
}
