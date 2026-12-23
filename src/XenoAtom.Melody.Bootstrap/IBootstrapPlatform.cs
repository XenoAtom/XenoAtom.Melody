// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Linux.Process;
using XenoAtom.Melody.Devices;
using XenoAtom.Melody.Diagnostics;
using XenoAtom.Melody.Runtime;

namespace XenoAtom.Melody.Bootstrap;

/// <summary>What <see cref="IBootstrapPlatform.MountPersistentStorage"/> has found.</summary>
public enum StorageState
{
    /// <summary><c>/melody</c> is mounted.</summary>
    Mounted,

    /// <summary>The disk has no file system of Melody yet. System has to prepare it, and refuses when there is something else on it.</summary>
    NotPrepared,

    /// <summary>There is no disk, or it cannot be mounted. This is never a reason to format one.</summary>
    Failed,
}

/// <summary>The result of <see cref="IBootstrapPlatform.MountPersistentStorage"/>.</summary>
/// <param name="State">What it has found.</param>
/// <param name="Disk">The whole disk to prepare, with <see cref="StorageState.NotPrepared"/>.</param>
/// <param name="Reason">What is wrong, with <see cref="StorageState.Failed"/>.</param>
public sealed record StorageResult(StorageState State, string? Disk = null, string? Reason = null)
{
    internal static StorageResult Mounted { get; } = new(StorageState.Mounted);

    internal static StorageResult NotPrepared(string disk) => new(StorageState.NotPrepared, Disk: disk);

    internal static StorageResult Failed(string reason) => new(StorageState.Failed, Reason: reason);
}

/// <summary>A Stage 2 to start.</summary>
/// <param name="GenerationId">Its generation.</param>
/// <param name="GenerationDirectory">The folder of the generation.</param>
/// <param name="Target">What it has to do.</param>
public sealed record SystemLaunch(string GenerationId, string GenerationDirectory, BootTarget Target);

/// <summary>
/// Represents a running Stage 2 <c>XenoAtom.Melody.System</c> instance supervised by PID 1.
/// </summary>
public interface ISystemProcessHandle : IDisposable
{
    /// <summary>Gets the Linux process ID of the launched Stage 2 process.</summary>
    int Pid { get; }

    /// <summary>Gets the immutable generation identifier launched by this handle.</summary>
    string GenerationId { get; }

    /// <summary>Gets the next message that Stage 2 has sent. It never waits.</summary>
    /// <param name="message">The message.</param>
    /// <returns><see langword="false"/> when there is none.</returns>
    bool TryReceive(out SystemMessage message);

    /// <summary>
    /// Checks whether the Stage 2 process has exited and returns its exit code or terminating signal.
    /// </summary>
    bool TryPollExit(out int exitCode);

    /// <summary>Ends a Stage 2 that hangs, so that a crash report tells where. It returns at once, and the process ends a moment later.</summary>
    void Abort();

    /// <summary>
    /// Has Stage 2 stop its services and itself, and attempts bounded cleanup of its cgroup and those of its components.
    /// The controller logs cleanup failures without retrying the stop or changing the exit status.
    /// </summary>
    /// <param name="reason"><see cref="SystemMessageKind.Stop"/> when the boot goes on, otherwise what happens to the machine.</param>
    void StopAndCleanup(SystemMessageKind reason);
}

/// <summary>
/// Platform boundary for <see cref="BootstrapController"/> enabling deterministic unit testing
/// of the entire PID 1 boot, build, readiness, rollback, reaping, and recovery state machine.
/// </summary>
public interface IBootstrapPlatform
{
    /// <summary>Runs Stage 1 kernel filesystem mounts, feature probes, RTC check, entropy wait, and loopback bring-up.</summary>
    EarlySystemInitReport InitializeEarlySystem(BootConfig config);

    /// <summary>Gets how many boots in a row have ended with a kernel panic before this one.</summary>
    int PreviousPanics => 0;

    /// <summary>
    /// Records that the image of this boot works. A copy of the system that was on trial, or that replaces a default copy without
    /// files, becomes the default one. The generations and boot records of images that no longer exist are deleted.
    /// </summary>
    void ConfirmImage(BootConfig config)
    {
    }

    /// <summary>Orders the boot loader to start the other copy of the system at the next start.</summary>
    /// <returns>Whether a restart starts the other copy, and a message for the console.</returns>
    (bool Succeeded, string Message) OrderOtherCopy(BootConfig config) => (false, "This platform has no other copy of the system.");

    /// <summary>
    /// Mounts <c>/melody</c> when the boot failed before that, only so that <see cref="CopyKernelLog"/> can tell the other copy of the
    /// system why. It does nothing without a formatted disk.
    /// </summary>
    void MountStorageForLog(BootConfig config)
    {
    }

    /// <summary>
    /// Initializes the plug-and-play <see cref="DeviceManager"/>: subscribes to <c>NETLINK_KOBJECT_UEVENT</c>,
    /// loads the kernel module database, runs any explicit boot module list, performs multi-wave sysfs coldplug
    /// <c>MODALIAS</c> autoloading, and applies least-privilege <c>/dev</c> permissions and symlinks.
    /// </summary>
    DeviceManagerReport InitializeDeviceManager(string moduleListPath);

    /// <summary>
    /// Handles the events of new devices: loads the drivers that the initramfs has for them, and sets their rights and links in <c>/dev</c>.
    /// Only while System does not run, because its devices service does the same. The first call after System reads all devices again.
    /// </summary>
    /// <returns>The number of events.</returns>
    int PollHotplugEvents();

    /// <summary>
    /// Makes the system image the read-only root, before anything is started from it. The EROFS OS image
    /// (<c>melody.os=&lt;dev|auto&gt;</c> or <c>serial=melody-os</c>) replaces the initramfs. Without an OS image, an initramfs that
    /// contains the system becomes read-only.
    /// </summary>
    /// <returns>
    /// <see langword="false"/> when the OS image is missing or cannot be the root: the system stays in the writable initramfs, for
    /// the console.
    /// </returns>
    bool EnterSystemRoot(BootConfig config);

    /// <summary>
    /// Mounts the writable <c>/melody</c>: the partition of the configured disk, or a tmpfs when none is configured. It never writes to a disk without the file system of Melody.
    /// </summary>
    StorageResult MountPersistentStorage(BootConfig config);

    /// <summary>
    /// Mounts an empty <c>/melody</c> in the memory, for a System that prepares or repairs the machine while the disk cannot be used.
    /// </summary>
    /// <exception cref="Exception">It cannot be mounted.</exception>
    void MountTemporaryStorage();

    /// <summary>Lets go of <c>/melody</c>, before it is mounted again. No System runs meanwhile.</summary>
    /// <exception cref="Exception">It cannot be detached.</exception>
    void DetachStorage();

    /// <summary>
    /// Copies the kernel log to the mounted <c>/melody</c>, for the messages that no process stores while Stage 2 does not run. It does
    /// nothing if the log has no message after the last copy. A failure is only logged.
    /// </summary>
    void CopyKernelLog()
    {
    }

    /// <summary>Gets the latest messages of this boot from the kernel log, for the console.</summary>
    /// <param name="warningsOnly">Leaves out the messages below a warning.</param>
    /// <returns>The messages of the kernel, PID 1 and Stage 2, or <see langword="null"/> without a kernel log.</returns>
    string? DescribeLog(bool warningsOnly) => null;

    /// <summary>Computes the frozen source-tree generation identity hash, or returns <see langword="null"/> if sources are absent.</summary>
    string? ComputeSourceIdentity(BootConfig config);

    /// <summary>Executes the isolated offline build worker to build and install <paramref name="generationId"/>.</summary>
    Task<BuildWorkerResult> RunBuildAsync(string generationId, CancellationToken cancellationToken);

    /// <summary>
    /// Shows the shared frameworks that were added to <c>/melody</c> since it was mounted. A generation can need one, and is only complete
    /// with it. No Stage 2 runs meanwhile.
    /// </summary>
    void ShowAddedFrameworks()
    {
    }

    /// <summary>Launches Stage 2 (<c>XenoAtom.Melody.System.dll</c>) for an exact immutable generation.</summary>
    ISystemProcessHandle LaunchSystem(SystemLaunch launch, BootConfig config);

    /// <summary>Reaps all exited orphaned child processes via nonblocking <c>waitid(P_ALL, ...)</c>.</summary>
    /// <returns>The number of reaped children.</returns>
    int ReapOrphanedChildren();

    /// <summary>
    /// Tells the hardware watchdog that PID 1 works. Every loop of PID 1 calls it at least once per second, and nothing else does: a
    /// timer would go on when the loop hangs. Without a watchdog it does nothing.
    /// </summary>
    void FeedWatchdog();

    /// <summary>Flushes dirty buffers on mounted filesystems prior to reboot/poweroff. The watchdog waits longer from then on.</summary>
    void SyncFilesystems();

    /// <summary>Invokes Linux <c>reboot(2)</c> with the requested shutdown command. The watchdog covers a restart that hangs, but not a machine that is off.</summary>
    void ExecuteReboot(RebootCommand command);
}
