// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;
using XenoAtom.Melody.Linux;
using XenoAtom.Melody.Packaging;

namespace XenoAtom.Melody.Contracts;

/// <summary>
/// Runs the installed packages, and writes the copy of the system that does not run. System offers it, for <c>melody.update</c> alone, which has checked what comes from outside. System computes itself what
/// each package can do, checks the signature of an image again, and believes nothing that it can check: a package could have taken <c>melody.update</c> over.
/// </summary>
[MelodyContract("melody.packages", 1, Json = typeof(PackagesJson), MaxAttachments = 3)]
public interface IPackages
{
    /// <summary>Gets what the image trusts, and what this start of the machine does with packages.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The state.</returns>
    [RequiresPermission("apply", PermissionLevel.Restricted)]
    [Idempotent]
    Task<PackagesInfo> GetInfoAsync(CancellationToken cancellationToken = default);

    /// <summary>Checks a set, as the build checks an image, and changes nothing. The folder of each package has to be there.</summary>
    /// <param name="set">The set.</param>
    /// <param name="package">The id of the package whose rights the caller wants to know, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The rights and the errors.</returns>
    [RequiresPermission("apply", PermissionLevel.Restricted)]
    [Idempotent]
    Task<PackageSetCheck> CheckAsync(PackageSet set, string? package, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the set that runs. System stops and starts only the services that are different, and brings the old set back when one of the new ones does not work. The set belongs to System and not to the
    /// connection: when the stream breaks, another call with the same set tells how it has ended, because it does nothing when the set runs already. The stream fails with
    /// <see cref="PackagesErrorCodes.Refused"/> when the set has an error, with <see cref="PackagesErrorCodes.Busy"/> while System changes other services, and with
    /// <see cref="JsonRpcErrorCodes.WrongState"/> outside of the normal system, which runs no packages.
    /// </summary>
    /// <param name="set">The set.</param>
    /// <param name="cancellationToken">Ends the stream. The change goes on.</param>
    /// <returns>The states. The last one is <see cref="DeploymentResult.Done"/> or <see cref="DeploymentResult.Undone"/>.</returns>
    [RequiresPermission("apply", PermissionLevel.Restricted)]
    IAsyncEnumerable<DeploymentState> ApplyAsync(PackageSet set, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the state directory of a package that is not installed any more. The call fails with <see cref="JsonRpcErrorCodes.WrongState"/> when a service with this id is there, also one of the image.
    /// </summary>
    /// <param name="package">The id of the package.</param>
    /// <param name="user">The user to whom the directory has to belong.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the directory is gone.</returns>
    [RequiresPermission("apply", PermissionLevel.Restricted)]
    [Deadline(120)]
    [Idempotent]
    Task DeleteStateAsync(string package, int user, CancellationToken cancellationToken = default);

    /// <summary>Gets the two copies of the system on the disk. The call fails with <see cref="JsonRpcErrorCodes.WrongState"/> when the machine was not started from such a disk.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The copies.</returns>
    [RequiresPermission("apply", PermissionLevel.Restricted)]
    [Idempotent]
    Task<SystemVersions> GetCopiesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the copy of the system that does not run, and reads it back from the disk. System checks the signature with the keys of the image before it reads anything of the image, and the hashes in
    /// <paramref name="imageJson"/> decide whether the files are right, also when somebody changes them in the meantime. The stream fails with <see cref="PackagesErrorCodes.Refused"/> when the signature
    /// is not one of the keys of the image (a development image also accepts an image without a signature), with <see cref="PackagesErrorCodes.CopyFailed"/> when the copy was not written completely: it
    /// cannot start then, and the next call begins again. It fails with <see cref="JsonRpcErrorCodes.WrongState"/> or <see cref="JsonRpcErrorCodes.InvalidParams"/> when nothing has changed.
    /// </summary>
    /// <param name="imageJson">The content of <c>image.json</c>.</param>
    /// <param name="signature">The content of <c>image.sig</c>, or <see langword="null"/>.</param>
    /// <param name="os">The read-only image, open to read.</param>
    /// <param name="kernel">The kernel, open to read.</param>
    /// <param name="initramfs">The initramfs, open to read.</param>
    /// <param name="cancellationToken">Ends the stream, and stops to write.</param>
    /// <returns>The progress. The last item has the step <see cref="UpdateSteps.Done"/>.</returns>
    [RequiresPermission("apply", PermissionLevel.Restricted)]
    IAsyncEnumerable<CopyProgress> WriteOtherCopyAsync(string imageJson, string? signature, OwnedFd os, OwnedFd kernel, OwnedFd initramfs, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the copy of the system that runs on another disk, with the pairing and the settings of this machine, reads it back, and adds the disk to the boot menu of the firmware. System erases nothing for it: it refuses a disk that
    /// <see cref="IStorage.PrepareDiskAsync"/> has not prepared with <see cref="PrepareOptions.WithSystem"/>, one with a system, and the one that Melody runs from. The stream fails with
    /// <see cref="JsonRpcErrorCodes.WrongState"/> when nothing has changed, and with <see cref="PackagesErrorCodes.CopyFailed"/> when the disk was not written completely: it does not start then, and the
    /// next call begins again.
    /// </summary>
    /// <param name="disk">The path of the disk, such as <c>/dev/nvme0n1</c>.</param>
    /// <param name="cancellationToken">Ends the stream, and stops to write.</param>
    /// <returns>The progress. The last item has the step <see cref="UpdateSteps.Done"/>, and <see cref="CopyProgress.Warning"/> when the firmware has refused the entry.</returns>
    [RequiresPermission("apply", PermissionLevel.Restricted)]
    IAsyncEnumerable<CopyProgress> InstallToDiskAsync(string disk, CancellationToken cancellationToken = default);

    /// <summary>
    /// Restarts the machine to try the other copy once. When it does not work, the copy that runs now starts again. The call fails with <see cref="JsonRpcErrorCodes.WrongState"/> when the other copy
    /// cannot start, and with <see cref="PackagesErrorCodes.Busy"/> while the copy is written or the services change.
    /// </summary>
    /// <param name="waitForPc">Whether the other copy only counts as working after <see cref="ConfirmAsync"/>.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the restart is ordered.</returns>
    [RequiresPermission("apply", PermissionLevel.Restricted)]
    Task TryOtherCopyAsync(bool waitForPc, CancellationToken cancellationToken = default);

    /// <summary>Tells System that the PC reaches the copy on trial, which waits for it before it counts as working. It does nothing when no copy waits.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when System knows it.</returns>
    [RequiresPermission("apply", PermissionLevel.Restricted)]
    [Idempotent]
    Task ConfirmAsync(CancellationToken cancellationToken = default);
}

/// <summary>The codes of <see cref="JsonRpcException.Code"/> that <see cref="IPackages"/> has besides those of <see cref="JsonRpcErrorCodes"/>.</summary>
public static class PackagesErrorCodes
{
    /// <summary>System changes other services or a copy of the system now. The message tells what.</summary>
    public const int Busy = 1;

    /// <summary>The set has an error, and nothing has changed.</summary>
    public const int Refused = 2;

    /// <summary>The copy of the system was not written completely, and cannot start.</summary>
    public const int CopyFailed = 3;
}

/// <summary>What the image trusts, and what this start of the machine does with packages.</summary>
/// <param name="Trust">Whom the image trusts.</param>
/// <param name="IsDevelopment">Whether it is a development image, which also trusts the paired PC.</param>
/// <param name="RunsPackages">Whether packages run. In the rescue mode, only the services of the image do.</param>
/// <param name="IsStored">Whether the files of the services are on the disk. It is <see langword="false"/> when the disk is missing or damaged: they are in memory then, and the packages are not there.</param>
/// <param name="LeftOut">The packages of the running set that do not run.</param>
public sealed record PackagesInfo(ImageTrust Trust, bool IsDevelopment, bool RunsPackages, bool IsStored, LeftOutPackage[] LeftOut)
{
    /// <summary>Gets whether a development image refuses the paired PC as a source, as a release image does: the boot option <c>melody.strict=1</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsStrict { get; init; }

    /// <summary>
    /// Gets the step after which each change of the packages stops, for a test that cuts the power there, or <see langword="null"/>: the boot option <c>melody.test_crash=package-&lt;step&gt;</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TestStop { get; init; }
}

/// <summary>A package that is installed and does not run, because it does not fit the image.</summary>
/// <param name="Id">The id of the package.</param>
/// <param name="Reason">Why, and what to do.</param>
public sealed record LeftOutPackage(string Id, string Reason);

/// <summary>What System says of a set.</summary>
/// <param name="Rights">What the package asks for that the caller has named. <see cref="RequestedRight.NeedsAcceptance"/> looks at <see cref="PackageEntry.Accepted"/>.</param>
/// <param name="ImageVersion">The version of this service in the image, or <see langword="null"/> when the image does not have it.</param>
/// <param name="Errors">Why the set cannot run. The missing acceptance of the named package is not among them.</param>
public sealed record PackageSetCheck(RequestedRight[] Rights, string? ImageVersion, string[] Errors);

/// <summary>How far a copy of the system is.</summary>
/// <param name="Step">What System does now: <see cref="UpdateSteps.Checking"/>, <see cref="UpdateSteps.Writing"/>, <see cref="UpdateSteps.Verifying"/> or <see cref="UpdateSteps.Done"/>.</param>
/// <param name="Percent">How much of this step is done, from 0 to 100.</param>
public sealed record CopyProgress(string Step, int Percent)
{
    /// <summary>Gets what a person should know although the copy is complete, or <see langword="null"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Warning { get; init; }
}

/// <summary>The types of <see cref="IPackages"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(PackageSet))]
[JsonSerializable(typeof(PackagesInfo))]
[JsonSerializable(typeof(PackageSetCheck))]
[JsonSerializable(typeof(DeploymentState))]
[JsonSerializable(typeof(SystemVersions))]
[JsonSerializable(typeof(CopyProgress))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(bool))]
public sealed partial class PackagesJson : JsonSerializerContext;
