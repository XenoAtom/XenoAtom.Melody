// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.JsonRpc;
using XenoAtom.Melody.Contracts;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Packaging;
using XenoAtom.Melody.Storage;

namespace XenoAtom.Melody.SystemHost;

/// <summary>What <see cref="PackagesService"/> needs of the disk and of the firmware. The members that take long run on another thread, and none needs the loop.</summary>
internal interface IPackagesMachine
{
    /// <summary>Gets whether <c>/melody</c> is on the disk. Without it, the files of the services are in memory, and the packages are not there.</summary>
    bool IsStored { get; }

    /// <summary>Gets the trial of a copy that has to wait for the PC before it counts as working, or <see langword="null"/>. It is read once, at the start of System.</summary>
    SystemTrial? WaitingTrial { get; }

    /// <summary>
    /// Gets whether PID 1 only tries this start: another copy of the system or another generation runs again, unless System says that this one works. It is read once, at the start of System.
    /// </summary>
    bool IsOnTrial { get; }

    /// <summary>Reads the number of the set of installed packages that <c>melody.update</c> starts the machine with. It is another one than the set that runs, as long as that one is on trial.</summary>
    /// <exception cref="InvalidDataException">The file is damaged.</exception>
    /// <exception cref="IOException">The file cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">A part of the path is a link.</exception>
    /// <exception cref="LinuxException">A part of the path is a link, or cannot be opened.</exception>
    int ReadCurrentSet();

    /// <summary>Reads the files of an installed package.</summary>
    /// <param name="entry">The package.</param>
    /// <exception cref="InvalidDataException">The files are not those of the package.</exception>
    /// <exception cref="IOException">A file is missing, or cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">A part of a path is a link.</exception>
    /// <exception cref="LinuxException">A part of a path is a link, or cannot be opened.</exception>
    PackageFiles ReadFiles(PackageEntry entry);

    /// <summary>Reads the two copies of the system. A trial of the copy that runs waits for the PC as long as it is <see cref="WaitingTrial"/>, and one of the other copy has failed.</summary>
    /// <exception cref="JsonRpcException">The machine was not started from a disk with two copies (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
    /// <exception cref="IOException">The disk cannot be read.</exception>
    /// <exception cref="LinuxException">The disk cannot be read.</exception>
    SystemVersions GetCopies();

    /// <summary>Writes the copy of the system that does not run, and reads it back.</summary>
    /// <param name="image">The description of the image, whose signature was checked.</param>
    /// <param name="os">The read-only image. The machine owns it from now on.</param>
    /// <param name="kernel">The kernel. The machine owns it from now on.</param>
    /// <param name="initramfs">The initramfs. The machine owns it from now on.</param>
    /// <param name="onStep">What to do after each step.</param>
    /// <param name="cancellationToken">Stops between two parts of the content.</param>
    /// <exception cref="JsonRpcException">The machine was not started from a disk with two copies (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
    /// <exception cref="InvalidOperationException">The other copy cannot be written now. Nothing has changed.</exception>
    /// <exception cref="InvalidDataException">The image does not fit, or its content is damaged.</exception>
    /// <exception cref="IOException">A file cannot be read, or the disk cannot be written.</exception>
    /// <exception cref="LinuxException">The disk cannot be written.</exception>
    Task WriteOtherAsync(SystemImageInfo image, OwnedFd os, OwnedFd kernel, OwnedFd initramfs, Func<SystemCopyStep, Task> onStep, CancellationToken cancellationToken);

    /// <summary>Installs the copy of the system that runs on another disk, reads it back, and adds the disk to the boot menu of the firmware.</summary>
    /// <param name="disk">The path of the disk.</param>
    /// <param name="settings">What this machine has set, from <see cref="SettingsManager.ExportAsync"/>, or <see langword="null"/>.</param>
    /// <param name="onStep">What to do after each step.</param>
    /// <param name="cancellationToken">Stops between two parts of the content.</param>
    /// <returns>A warning for a person when the firmware does not take the entry, or <see langword="null"/>.</returns>
    /// <exception cref="JsonRpcException">The machine was not started from a disk with two copies (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
    /// <exception cref="InvalidOperationException">The system cannot be installed on this disk. Nothing has changed.</exception>
    /// <exception cref="InvalidDataException">The system does not fit on the disk, or a content is damaged.</exception>
    /// <exception cref="IOException">The running system cannot be read, or the disk cannot be written.</exception>
    /// <exception cref="LinuxException">The disk cannot be written.</exception>
    Task<string?> InstallToDiskAsync(string disk, TransferredSettings? settings, Func<SystemCopyStep, Task> onStep, CancellationToken cancellationToken);

    /// <summary>Orders the start of the other copy once, at the next start of the machine. It writes the disk and the firmware on another thread.</summary>
    /// <param name="waitForPc">Whether it only counts as working after the PC has confirmed it.</param>
    /// <exception cref="JsonRpcException">The machine was not started from a disk with two copies (<see cref="JsonRpcErrorCodes.WrongState"/>).</exception>
    /// <exception cref="InvalidOperationException">The other copy cannot start, or is the default one.</exception>
    /// <exception cref="IOException">The trial cannot be stored.</exception>
    /// <exception cref="LinuxException">The firmware does not take the order.</exception>
    Task StartOtherOnceAsync(bool waitForPc);

    /// <summary>Restarts the machine soon after this call.</summary>
    void Reboot();

    /// <summary>Deletes the state directory of a service that is not there, without following a link.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="user">The user to whom the directory has to belong.</param>
    /// <returns>Whether there was a directory.</returns>
    /// <exception cref="UnauthorizedAccessException">It is a link, or belongs to another user.</exception>
    /// <exception cref="IOException">It cannot be deleted.</exception>
    bool DeleteState(string service, int user);
}
