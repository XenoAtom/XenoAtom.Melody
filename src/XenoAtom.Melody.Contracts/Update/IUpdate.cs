// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Contracts;

/// <summary>
/// Installs, updates and removes packages, and replaces the system with another image. The service checks what comes from outside, and tells System what to run. Each change is an operation, and one of
/// them runs at a time. It ends in one of two ways: the new version works, or the old one is back.
/// </summary>
[MelodyContract("melody.update", 1, Json = typeof(UpdateJson))]
public interface IUpdate
{
    /// <summary>Gets the installed packages. The call fails with <see cref="UpdateErrorCodes.NoDisk"/> when the machine runs without its disk, because nobody knows then what is installed.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The packages, sorted by their id, also those that do not run.</returns>
    [Idempotent]
    Task<InstalledPackage[]> ListPackagesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Tells what a package is and what it asks for, and installs nothing. The call fails with <see cref="JsonRpcErrorCodes.NotFound"/> when the machine does not have the file, and with
    /// <see cref="UpdateErrorCodes.Refused"/> when the file is not a package that this machine accepts.
    /// </summary>
    /// <param name="sha256">The SHA-256 of the package file, which the PC has sent with <c>PUT /files/&lt;sha256&gt;</c>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What it is, and why it cannot be installed as it is.</returns>
    [RequiresPermission("install", PermissionLevel.Restricted)]
    [Deadline(300)]
    [Idempotent]
    Task<PackageCheck> CheckPackageAsync(string sha256, CancellationToken cancellationToken = default);

    /// <summary>
    /// Installs a package, or another version of it. The operation fails when a right is missing in <paramref name="accepted"/>, and lists all that are missing. The rights that were accepted for the
    /// installed version still count when both versions have the same source.
    /// </summary>
    /// <param name="sha256">The SHA-256 of the package file, which the PC has sent with <c>PUT /files/&lt;sha256&gt;</c>.</param>
    /// <param name="accepted">The names of the rights that a person has accepted, from <see cref="RequestedRight.Name"/>.</param>
    /// <param name="cancellationToken">Has no effect after the operation has begun.</param>
    /// <returns>The number of the operation, for <see cref="WatchAsync"/>.</returns>
    [RequiresPermission("install", PermissionLevel.Restricted)]
    Task<int> InstallPackageAsync(string sha256, string[] accepted, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a package. When it has replaced a service of the image, that one runs again. The operation fails, and names the others, when they need the package. The call fails with
    /// <see cref="JsonRpcErrorCodes.NotFound"/> when the machine does not know the package.
    /// </summary>
    /// <param name="package">The id of the package. With <paramref name="deleteState"/>, it can be one that was removed before.</param>
    /// <param name="deleteState">Whether the data of its service is deleted too. Nothing brings it back.</param>
    /// <param name="cancellationToken">Has no effect after the operation has begun.</param>
    /// <returns>The number of the operation, for <see cref="WatchAsync"/>.</returns>
    [RequiresPermission("install", PermissionLevel.Restricted)]
    Task<int> RemovePackageAsync(string package, bool deleteState, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes the last installation or removal back, and with each further call the one before. The data of the services stays as it is: an older version has to read what the newer one has written. The
    /// call fails with <see cref="JsonRpcErrorCodes.NotFound"/> when there is nothing to take back.
    /// </summary>
    /// <param name="cancellationToken">Has no effect after the operation has begun.</param>
    /// <returns>The number of the operation, for <see cref="WatchAsync"/>.</returns>
    [RequiresPermission("install", PermissionLevel.Restricted)]
    Task<int> UndoAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the two copies of the system on the disk. The call fails with <see cref="JsonRpcErrorCodes.WrongState"/> when the machine was not started from a disk with two copies.
    /// </summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The copies, and how the last trial of one has ended.</returns>
    [Idempotent]
    Task<SystemVersions> GetSystemAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes an image into the copy of the system that does not run, and restarts the machine to try it. The connection breaks then. The new copy stays only when somebody calls
    /// <see cref="ConfirmAsync"/> in it. Otherwise the machine goes back to the copy that runs now, by itself.
    /// </summary>
    /// <param name="image">The image. The PC has sent its three files with <c>PUT /files/&lt;sha256&gt;</c>.</param>
    /// <param name="cancellationToken">Has no effect after the operation has begun.</param>
    /// <returns>The number of the operation, for <see cref="WatchAsync"/>. The last state before the restart has the step <see cref="UpdateSteps.Restarting"/>.</returns>
    [RequiresPermission("install", PermissionLevel.Restricted)]
    Task<int> InstallImageAsync(ImageFiles image, CancellationToken cancellationToken = default);

    /// <summary>
    /// Restarts the machine with the other copy of the system, which was the running one before the last update. It is a trial, as after <see cref="InstallImageAsync"/>. The call fails with
    /// <see cref="JsonRpcErrorCodes.WrongState"/> when the other copy cannot start.
    /// </summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the restart is ordered.</returns>
    [RequiresPermission("install", PermissionLevel.Restricted)]
    Task RollBackImageAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Tells the machine that the PC still reaches it. A new copy of the system waits for this, and so does an operation whose state has <see cref="UpdateState.NeedsConfirmation"/>. A tool calls it over
    /// a new connection, which is the proof. It does nothing when nobody waits.
    /// </summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when System knows it.</returns>
    [RequiresPermission("install", PermissionLevel.Restricted)]
    [Idempotent]
    Task ConfirmAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Installs the system that runs, for example from a USB stick, on another disk, with the pairing and the settings of this machine, and adds the disk to the boot menu of the firmware. The
    /// next start without the stick is from this disk. It erases nothing: the operation fails, and changes nothing, when <see cref="IStorage.PrepareDiskAsync"/> has not prepared the disk with <see cref="PrepareOptions.WithSystem"/>,
    /// when a system is on it, or when Melody runs from it. After a failure in the middle, the disk does not start, and the next call begins again.
    /// </summary>
    /// <param name="disk">The path of the disk, from <see cref="DiskInfo.Path"/>.</param>
    /// <param name="cancellationToken">Has no effect after the operation has begun.</param>
    /// <returns>The number of the operation, for <see cref="WatchAsync"/>. <see cref="UpdateState.Warning"/> tells when the firmware has refused the entry.</returns>
    [RequiresPermission("install", PermissionLevel.Restricted)]
    Task<int> InstallToDiskAsync(string disk, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives the state of an operation now, then each time it changes, and ends with the operation. It can be called again after a lost connection, also when the operation has already ended. The stream
    /// fails with <see cref="JsonRpcErrorCodes.NotFound"/> when the service does not know the operation, for example after a restart: <see cref="ListPackagesAsync"/> and <see cref="GetSystemAsync"/>
    /// tell then what runs.
    /// </summary>
    /// <param name="operation">The number of the operation.</param>
    /// <param name="cancellationToken">Ends the stream. The operation goes on.</param>
    /// <returns>The states. The last one is <see cref="DeploymentResult.Done"/> or <see cref="DeploymentResult.Undone"/>.</returns>
    [Idempotent]
    IAsyncEnumerable<UpdateState> WatchAsync(int operation, CancellationToken cancellationToken = default);
}

/// <summary>The codes of <see cref="JsonRpcException.Code"/> that <see cref="IUpdate"/> has besides those of <see cref="JsonRpcErrorCodes"/>.</summary>
public static class UpdateErrorCodes
{
    /// <summary>Another operation runs. The message tells which one.</summary>
    public const int Busy = 1;

    /// <summary>The machine does not accept the package or the image. The message tells why, and what to do.</summary>
    public const int Refused = 2;

    /// <summary>The machine runs without its disk, so it neither knows its packages nor can change them.</summary>
    public const int NoDisk = 3;
}

/// <summary>An installed package.</summary>
/// <param name="Id">Its id, which is the one of its service.</param>
/// <param name="Version">Its version.</param>
/// <param name="Source">Who vouches for it: <c>pc</c>, or <c>nuget.org/</c> and the name of the owner.</param>
/// <param name="Accepted">The names of the rights that a person has accepted.</param>
/// <param name="Problem">Why it does not run, or <see langword="null"/> when it is a part of the running system.</param>
public sealed record InstalledPackage(string Id, string Version, string Source, string[] Accepted, string? Problem);

/// <summary>What a package is, and what it asks for.</summary>
/// <param name="Id">Its id, which is the one of its service.</param>
/// <param name="Version">Its version.</param>
/// <param name="InstalledVersion">The version that it would replace: of the installed package, or of the image. It is <see langword="null"/> when the machine has none.</param>
/// <param name="Source">Who vouches for it: <c>pc</c>, or <c>nuget.org/</c> and the name of the owner.</param>
/// <param name="Rights">Everything that it asks for.</param>
/// <param name="Errors">Why it cannot be installed, even when all rights are accepted. It is empty when nothing is in the way.</param>
public sealed record PackageCheck(string Id, string Version, string? InstalledVersion, string Source, RequestedRight[] Rights, string[] Errors);

/// <summary>Something that a package asks for.</summary>
/// <param name="Name">Its name, for <see cref="IUpdate.InstallPackageAsync"/>, such as <c>listen:7000</c>.</param>
/// <param name="Level">How much harm it can do.</param>
/// <param name="Description">What the package can do with it, for people.</param>
/// <param name="NeedsAcceptance">Whether a person has to accept it, because it is not harmless and nobody has accepted it before.</param>
public sealed record RequestedRight(string Name, PermissionLevel Level, string Description, bool NeedsAcceptance);

/// <summary>An image. Its description has the length and the SHA-256 of its three files: the kernel, the initramfs and the read-only image.</summary>
/// <param name="ImageJson">The content of <c>image.json</c>, exactly as the builder has written it.</param>
/// <param name="Signature">The content of <c>image.sig</c>, which is Base64, or <see langword="null"/>. Only a development image accepts another one without a signature.</param>
public sealed record ImageFiles(string ImageJson, string? Signature);

/// <summary>The two copies of the system on the disk.</summary>
/// <param name="Running">The copy that runs, <c>A</c> or <c>B</c>.</param>
/// <param name="Default">The copy that starts after a reset. It is another one than the running copy during a trial.</param>
/// <param name="Copies">What is in them.</param>
/// <param name="LastTrial">The trial that runs, or the last one when it has failed, or <see langword="null"/>.</param>
public sealed record SystemVersions(string Running, string Default, SystemVersion[] Copies, SystemVersionTrial? LastTrial);

/// <summary>A copy of the system.</summary>
/// <param name="Copy">The copy, <c>A</c> or <c>B</c>.</param>
/// <param name="CanStart">Whether the machine can start it. An update that was interrupted leaves a copy that cannot.</param>
/// <param name="Version">The version of its image, or <see langword="null"/> when nothing describes it.</param>
/// <param name="Generation">The generation of its image, or <see langword="null"/>.</param>
public sealed record SystemVersion(string Copy, bool CanStart, string? Version, string? Generation)
{
    /// <summary>Gets whether its image has the drivers and the firmware of real machines, and not only those of a virtual one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasHardware { get; init; }
}

/// <summary>A start of a copy that has to prove that it works.</summary>
/// <param name="Copy">The copy, <c>A</c> or <c>B</c>.</param>
/// <param name="Generation">The generation of its image, or <see langword="null"/>.</param>
/// <param name="Time">When it was ordered.</param>
/// <param name="HasFailed">Whether the machine went back to the other copy.</param>
/// <param name="WaitsForPc">Whether the copy still waits for <see cref="IUpdate.ConfirmAsync"/>.</param>
public sealed record SystemVersionTrial(string Copy, string? Generation, DateTimeOffset Time, bool HasFailed, bool WaitsForPc);

/// <summary>The state of an operation.</summary>
/// <param name="Id">The number of the operation.</param>
/// <param name="Title">What it does, for people, such as <c>install sample.clock 1.2.0</c>.</param>
/// <param name="Result">How it ended.</param>
/// <param name="Step">What it does now, or did last, one of <see cref="UpdateSteps"/>. Later versions can have others.</param>
/// <param name="Percent">How much of this step is done, from 0 to 100.</param>
/// <param name="NeedsConfirmation">Whether it waits for <see cref="IUpdate.ConfirmAsync"/> now.</param>
/// <param name="Error">Why it was undone and what to do, or <see langword="null"/>.</param>
public sealed record UpdateState(int Id, string Title, DeploymentResult Result, string Step, int Percent, bool NeedsConfirmation, string? Error)
{
    /// <summary>Gets what a person should know although the operation is done, or <see langword="null"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Warning { get; init; }
}

/// <summary>The values of <see cref="UpdateState.Step"/>.</summary>
public static class UpdateSteps
{
    /// <summary>It copies the files and checks them.</summary>
    public const string Checking = "checking";

    /// <summary>It extracts a package.</summary>
    public const string Extracting = "extracting";

    /// <summary>System stops and starts the services that are different.</summary>
    public const string Applying = "applying";

    /// <summary>System writes a copy of the system.</summary>
    public const string Writing = "writing";

    /// <summary>System reads this copy back from the disk.</summary>
    public const string Verifying = "verifying";

    /// <summary>The machine restarts.</summary>
    public const string Restarting = "restarting";

    /// <summary>It has ended.</summary>
    public const string Done = "done";
}

/// <summary>The types of <see cref="IUpdate"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(InstalledPackage[]))]
[JsonSerializable(typeof(PackageCheck))]
[JsonSerializable(typeof(SystemVersions))]
[JsonSerializable(typeof(ImageFiles))]
[JsonSerializable(typeof(UpdateState))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(bool))]
public sealed partial class UpdateJson : JsonSerializerContext;
