// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Diagnostics;
using System.Text;
using Microsoft.Win32.SafeHandles;
using XenoAtom.JsonRpc;
using XenoAtom.Logging;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Linux.FileSystem;
using XenoAtom.Melody.Packaging;
using XenoAtom.Melody.Runtime;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.SystemHost;

/// <summary>The disk and the firmware of this machine, for <see cref="PackagesService"/>.</summary>
internal sealed class LinuxPackagesMachine : IPackagesMachine
{
    private const int OrderStep = (int)SystemCopyStep.Complete + 1;

    private static readonly Logger Log = LogManager.GetLogger("update");

    private readonly BootConfig _config;
    private readonly string _generationId;
    private readonly GenerationStore _generations;
    private readonly string _stateRoot;
    private readonly Action _reboot;

    /// <summary>Creates the object, and reads the trial of the copy that runs.</summary>
    /// <param name="config">The kernel parameters of this boot.</param>
    /// <param name="generationId">The generation of System.</param>
    /// <param name="generations">The generations, in the directory that both copies use.</param>
    /// <param name="stateRoot">The folder of the state directories of the services, <c>/melody/state</c>.</param>
    /// <param name="isStored">Whether <c>/melody</c> is on the disk.</param>
    /// <param name="reboot">Restarts the machine. It must not wait.</param>
    internal LinuxPackagesMachine(BootConfig config, string generationId, GenerationStore generations, string stateRoot, bool isStored, Action reboot)
    {
        _config = config;
        _generationId = generationId;
        _generations = generations;
        _stateRoot = stateRoot;
        _reboot = reboot;
        IsStored = isStored;
        if (config.Copy is { } current && SystemTrial.Load(generations.RootDirectory) is { WaitForPc: true, Failed: false } trial && trial.Copy == current.Letter) WaitingTrial = trial;
        IsOnTrial = config.Copy is { Reason: BootCopyReason.Trial } || generations.LoadBootRecord(out _).PendingGenerationId == generationId;
    }

    /// <inheritdoc />
    public bool IsStored { get; }

    /// <inheritdoc />
    public SystemTrial? WaitingTrial { get; }

    /// <inheritdoc />
    public bool IsOnTrial { get; }

    /// <inheritdoc />
    public int ReadCurrentSet() => PackagePlan.ReadCurrentNumber($"{_stateRoot}/{PackageLayout.UpdateService}");

    /// <inheritdoc />
    public PackageFiles ReadFiles(PackageEntry entry) => PackagePlan.ReadFiles($"{_stateRoot}/{PackageLayout.UpdateService}", entry);

    /// <inheritdoc />
    public SystemVersions GetCopies()
    {
        using SystemCopies copies = Open();
        SystemTrial? trial = SystemTrial.Load(_generations.RootDirectory);
        SystemVersionTrial? last = trial is null ? null : new SystemVersionTrial(trial.Copy.ToString(), trial.Generation, trial.Time,
            HasFailed: trial.Failed || trial.Copy != copies.Current.Letter, WaitsForPc: trial == WaitingTrial);
        return new SystemVersions(copies.Current.Letter.ToString(), copies.Default.ToString(), [Describe(copies.Current), Describe(copies.Other)], last);

        static SystemVersion Describe(SystemCopy copy) => new(copy.Letter.ToString(), copy.CanStart, copy.Image?.Version, copy.Image?.Generation) { HasHardware = copy.Image is { HasHardware: true } };
    }

    /// <inheritdoc />
    public async Task WriteOtherAsync(SystemImageInfo image, OwnedFd os, OwnedFd kernel, OwnedFd initramfs, Func<SystemCopyStep, Task> onStep, CancellationToken cancellationToken)
    {
        // It writes some hundred megabytes, and the loop has to answer PID 1 meanwhile.
        await Task.Run(async () =>
        {
            var handles = new SafeFileHandle[] { new(os.Detach(), ownsHandle: true), new(kernel.Detach(), ownsHandle: true), new(initramfs.Detach(), ownsHandle: true) };
            SystemFileSource source;
            try
            {
                source = new SystemFileSource(image, handles[0], handles[1], handles[2]);
            }
            catch
            {
                foreach (SafeFileHandle handle in handles) handle.Dispose();
                throw;
            }

            using (source)
            {
                using SystemCopies copies = Open();
                char other = copies.Other.Letter;
                var clock = Stopwatch.StartNew();
                await copies.WriteOtherAsync(source, async step =>
                {
                    Log.Info($"Update of copy {other}, step {(int)step} of {OrderStep}: {step}, after {clock.ElapsedMilliseconds} ms.");
                    await onStep(step).ConfigureAwait(false);
                    await SystemTestCrash.StopUpdateAsync(_config, _generationId, (int)step, cancellationToken).ConfigureAwait(false);
                }, cancellationToken).ConfigureAwait(false);
            }
        }, CancellationToken.None).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<string?> InstallToDiskAsync(string disk, TransferredSettings? settings, Func<SystemCopyStep, Task> onStep, CancellationToken cancellationToken) => Task.Run(async () =>
    {
        BootCopy current = GetCurrent();
        byte[] pairing = KernelRights.ReadPairing() ?? throw new InvalidOperationException("This machine is not paired, so nobody could reach the installed system. Start it from a stick that 'melody usb' has made.");
        using SystemInstaller installer = SystemInstaller.Open(current, BlockDeviceDiscovery.EnumerateDisks(), disk);
        var clock = Stopwatch.StartNew();
        return await installer.WriteAsync(pairing, settings?.Settings, settings?.Secrets, async step =>
        {
            Log.Info($"Installation on {disk}: {step}, after {clock.ElapsedMilliseconds} ms.");
            await onStep(step).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }, CancellationToken.None);

    /// <inheritdoc />
    public async Task StartOtherOnceAsync(bool waitForPc)
    {
        char other = await Task.Run(() =>
        {
            using SystemCopies copies = Open();
            copies.StartOtherOnce(waitForPc);
            return copies.Other.Letter;
        }).ConfigureAwait(false);
        Log.Info($"Update of copy {other}, step {OrderStep} of {OrderStep}: Ordered.");
        await SystemTestCrash.StopUpdateAsync(_config, _generationId, OrderStep, CancellationToken.None).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Reboot() => _reboot();

    /// <inheritdoc />
    public bool DeleteState(string service, int user)
    {
        string path = $"{_stateRoot}/{service}";
        if (LinuxFs.Statx(BorrowedFd.AtFdCwd, Encoding.UTF8.GetBytes(path), StatxAtFlags.SymlinkNoFollow, StatxMask.Type | StatxMask.Uid, out StatxBuffer stat) is { IsError: true } failed)
        {
            if (failed.Error == LinuxError.NoSuchFileOrDirectory) return false;
            failed.ThrowIfError($"stat {path}");
        }
        if (!stat.IsDirectory || stat.Uid != (uint)user) throw new UnauthorizedAccessException($"{path} is not a directory of the user {user}.");

        // Away from its name first, so that a new service with this id never finds half of it. .NET deletes a link, and not what it points to.
        string deleting = $"{_stateRoot}/.deleting-{service}-{Guid.NewGuid():N}";
        Directory.Move(path, deleting);
        Directory.Delete(deleting, recursive: true);
        return true;
    }

    private SystemCopies Open() => SystemCopies.Open(GetCurrent(), BlockDeviceDiscovery.EnumerateDisks(), _generations);

    private BootCopy GetCurrent() =>
        _config.Copy ?? throw new JsonRpcException(JsonRpcErrorCodes.WrongState, "The boot loader did not start this system, so there are no two copies of it on the disk.");
}
