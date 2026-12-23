// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;
using XenoAtom.Linux;
using XenoAtom.Melody.Services;

namespace XenoAtom.Melody.Contracts;

/// <summary>
/// Replaces a service or System itself while the machine runs. System offers it, only in a development image. A deployment belongs to System and not to the connection of the one who started it. It
/// reports success when the new version works; otherwise it attempts to restore the old one. <see cref="DeploymentState.Error"/> also reports a failure to restore it.
/// </summary>
[MelodyContract("melody.deploy", 1, Json = typeof(DeployJson), MaxAttachments = 1)]
public interface IDeploy
{
    /// <summary>
    /// Starts a deployment. All files have to be on the machine already, which <see cref="IDevlink.GetMissingFilesAsync"/> tells. The call fails with <see cref="DeployErrorCodes.Busy"/> while
    /// another deployment runs. One that only watches a version, whose next version the same owner sends now, is done instead. It fails with <see cref="JsonRpcErrorCodes.WrongState"/> outside of the normal system: the setup and rescue modes always run what is in the read-only image.
    /// </summary>
    /// <param name="request">What to deploy.</param>
    /// <param name="cancellationToken">Has no effect after the deployment has begun.</param>
    /// <returns>The number of the deployment, for <see cref="WatchAsync"/>.</returns>
    [RequiresPermission("deploy", PermissionLevel.Development)]
    Task<int> StartAsync(DeploymentRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives the state of a deployment now, then each time it changes, and ends with the deployment. It can be called again after a lost connection, also when the deployment has already ended. The
    /// stream fails with <see cref="JsonRpcErrorCodes.NotFound"/> when this boot has no such deployment.
    /// </summary>
    /// <param name="deployment">The number of the deployment.</param>
    /// <param name="cancellationToken">Ends the stream. The deployment goes on.</param>
    /// <returns>The states. The last one is <see cref="DeploymentResult.Done"/> or <see cref="DeploymentResult.Undone"/>.</returns>
    [RequiresPermission("deploy", PermissionLevel.Development)]
    [Idempotent]
    IAsyncEnumerable<DeploymentState> WatchAsync(int deployment, CancellationToken cancellationToken = default);

    /// <summary>
    /// Tells System that the PC still reaches the machine. After a deployment that can cut the connection, System waits for this and otherwise undoes it. It does nothing for a deployment that
    /// needs no confirmation, or that has it already. The call fails with <see cref="JsonRpcErrorCodes.NotFound"/> when this boot has no such deployment, with
    /// <see cref="JsonRpcErrorCodes.WrongState"/> before the new version is ready, because the connection could still be one of the old version, and with <see cref="DeployErrorCodes.Undone"/> when
    /// it came too late.
    /// </summary>
    /// <param name="deployment">The number of the deployment.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when System knows it.</returns>
    [RequiresPermission("deploy", PermissionLevel.Development)]
    [Idempotent]
    Task ConfirmAsync(int deployment, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes the deployed version of a service. The installed version returns, or none when the image does not have the service. The call fails with <see cref="JsonRpcErrorCodes.NotFound"/> when
    /// no version is deployed, and with <see cref="DeployErrorCodes.Busy"/> while another deployment runs.
    /// </summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="cancellationToken">Has no effect after the deployment has begun.</param>
    /// <returns>The number of the deployment that brings the installed version back.</returns>
    [RequiresPermission("deploy", PermissionLevel.Development)]
    Task<int> RemoveAsync(string service, CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts a service again with the diagnostics of .NET, so that a profiler can connect, and waits until it is ready. It is for a service of the image, which runs without them; one that was
    /// deployed always has them. The next start of a service of the image is a normal one again, whatever the reason for it is. The call fails with <see cref="JsonRpcErrorCodes.NotFound"/> when the
    /// machine has no such service, with <see cref="DeployErrorCodes.StartFailed"/> and the reason when it does not start, with <see cref="JsonRpcErrorCodes.WrongState"/> outside of the normal
    /// system, and with <see cref="DeployErrorCodes.Busy"/> while a deployment runs. A service that carries the connection of the caller also ends this call. It starts again anyway.
    /// </summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="cancellationToken">Stops to wait. The service still starts again.</param>
    /// <returns>A task that ends when the service is ready.</returns>
    [RequiresPermission("deploy", PermissionLevel.Development)]
    [Deadline(60)]
    Task RestartForDiagnosticsAsync(string service, CancellationToken cancellationToken = default);

    /// <summary>
    /// Brings the installed version of a service back after a time, as <see cref="RemoveAsync"/> does, unless another version is deployed before. It is for a tool that does not know whether another
    /// one comes: <c>dotnet watch</c> ends <c>melody run</c> for each new version, and also at its own end. A deployment that still runs counts too. When it has failed, this is about the version before it.
    /// The call fails with <see cref="JsonRpcErrorCodes.NotFound"/> when no version of the service is deployed or a later deployment of it has begun, so nobody removes the version of somebody else, and with
    /// <see cref="JsonRpcErrorCodes.WrongState"/> for a service without which no PC reaches the machine: its removal needs a confirmation at once.
    /// </summary>
    /// <param name="deployment">The number of the latest deployment of the service.</param>
    /// <param name="seconds">The time, from 1 second to 1 hour. It replaces the one of an earlier call.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends at once.</returns>
    [RequiresPermission("deploy", PermissionLevel.Development)]
    Task RemoveLaterAsync(int deployment, int seconds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a connection into the process of a service that runs for development. System opens it, so nobody else needs a right to look into other processes. A descriptor cannot leave the machine:
    /// a program on the PC uses <c>MelodyDevice.OpenTunnelAsync</c>. The call fails with <see cref="JsonRpcErrorCodes.NotFound"/> when the machine has no such service, with
    /// <see cref="DeployErrorCodes.NoDiagnostics"/> when it runs without diagnostics, and with <see cref="JsonRpcErrorCodes.WrongState"/> when it takes no connection now.
    /// </summary>
    /// <param name="request">What to connect with.</param>
    /// <param name="cancellationToken">Stops to wait. An open connection stays.</param>
    /// <returns>The connection. The caller disposes it. It ends with the process of the service.</returns>
    [RequiresPermission("deploy", PermissionLevel.Development)]
    [Deadline(24 * 60 * 60)] // Hot Reload waits until the service starts, and a developer can take a break.
    Task<OwnedFd> OpenTunnelAsync(TunnelRequest request, CancellationToken cancellationToken = default);

    /// <summary>Gives the latest deployments of this boot, the latest one first, without their messages.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>At most 20 deployments.</returns>
    [RequiresPermission("deploy", PermissionLevel.Development)]
    [Idempotent]
    Task<DeploymentState[]> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes the copy of the system that does not run, with the version on another disk, and restarts the machine to try it once. When it does not work, the copy that runs now starts again. The call
    /// fails with <see cref="JsonRpcErrorCodes.WrongState"/> when the machine or the disk does not fit, and with <see cref="DeployErrorCodes.Busy"/> while a deployment or another update runs. Nothing
    /// has changed then.
    /// </summary>
    /// <param name="disk">The disk with the new version, such as <c>/dev/vdb</c>.</param>
    /// <param name="extraArguments">Kernel parameters to add to those of the new version, or <see langword="null"/>.</param>
    /// <param name="cancellationToken">Ends the update. The machine then keeps the copy that runs.</param>
    /// <returns>What was written. The restart follows at once, so the connection can break before the answer arrives.</returns>
    [RequiresPermission("deploy", PermissionLevel.Development)]
    [Deadline(900)]
    Task<DiskUpdate> UpdateFromDiskAsync(string disk, string? extraArguments, CancellationToken cancellationToken = default);
}

/// <summary>The codes of <see cref="JsonRpcException.Code"/> that <see cref="IDeploy"/> has besides those of <see cref="JsonRpcErrorCodes"/>.</summary>
public static class DeployErrorCodes
{
    /// <summary>Another deployment runs. The message tells which one, and who started it.</summary>
    public const int Busy = 1;

    /// <summary>The deployment is undone already.</summary>
    public const int Undone = 2;

    /// <summary>The service runs without the diagnostics of .NET. <see cref="IDeploy.RestartForDiagnosticsAsync"/> starts it with them.</summary>
    public const int NoDiagnostics = 3;

    /// <summary>The service was started for development, and is not ready. The message tells why.</summary>
    public const int StartFailed = 4;
}

/// <summary>What to deploy.</summary>
/// <param name="Kind">What it is.</param>
/// <param name="Id">The id of the service, or that of the generation.</param>
/// <param name="Files">
/// All its files. Those of a service are below its folder, and one of them is its <c>service.json</c>. Those of a generation are below <c>/melody</c>: <c>bin/gen-&lt;id&gt;/…</c> and
/// <c>shared/XenoAtom.Melody.App/&lt;version&gt;/…</c>.
/// </param>
/// <param name="Owner">Who asks, for people: the same name as in <see cref="IDevlink.ClaimAsync"/>.</param>
public sealed record DeploymentRequest(DeploymentKind Kind, string Id, DeployedFile[] Files, string Owner)
{
    /// <summary>
    /// Gets what the first start of the new version of a service needs, or <see langword="null"/>. Each service that is deployed has the diagnostics of .NET, also without this. The machine does not
    /// take variables of the environment, so nothing else can be set for a process.
    /// </summary>
    public DevelopmentLaunch? Launch { get; init; }
}

/// <summary>What a deployment replaces.</summary>
public enum DeploymentKind
{
    /// <summary>A service. It lives in memory, and the next start of the machine has the installed version again.</summary>
    Service = 0,

    /// <summary>A generation: System and all services of the image, with their shared framework.</summary>
    Generation = 1,
}

/// <summary>A file that the PC has sent to the machine.</summary>
/// <param name="Path">Its path, with <c>/</c>.</param>
/// <param name="Sha256">Its SHA-256, as 64 hexadecimal digits in lower case.</param>
/// <param name="Length">Its length in bytes.</param>
public sealed record DeployedFile(string Path, string Sha256, long Length);

/// <summary>The state of a deployment.</summary>
/// <param name="Id">The number of the deployment.</param>
/// <param name="Kind">What it replaces.</param>
/// <param name="Target">The id of the service or of the generation.</param>
/// <param name="Result">How it ended.</param>
/// <param name="Step">What System does now, or did last, for people, such as <c>starting</c>. Later versions can have others.</param>
/// <param name="NeedsConfirmation">Whether System waits for <see cref="IDeploy.ConfirmAsync"/> now. A tool calls it over a new connection, which proves that the PC still reaches the machine.</param>
/// <param name="Error">Why the deployment failed, including any failure to restore the previous version, or <see langword="null"/>.</param>
/// <param name="MissingGrant">The line that the image needs to have this service, or <see langword="null"/> when the image grants it already.</param>
/// <param name="Messages">The latest messages of the service since the start of the new version, 16 KiB at most.</param>
/// <param name="CrashReport">The id of the report about a crash of the new version, or <see langword="null"/>.</param>
/// <param name="ReadyAfter">How long the new version has taken from its start until it was ready, or <see langword="null"/> while it is not ready.</param>
public sealed record DeploymentState(int Id, DeploymentKind Kind, string Target, DeploymentResult Result, string Step, bool NeedsConfirmation, string? Error,
    string? MissingGrant, LogEntry[] Messages, string? CrashReport, TimeSpan? ReadyAfter);

/// <summary>How a deployment ended.</summary>
public enum DeploymentResult
{
    /// <summary>It has not ended.</summary>
    Running = 0,

    /// <summary>The new version works.</summary>
    Done = 1,

    /// <summary>The deployment failed. <see cref="DeploymentState.Error"/> also says when the previous version could not be restored.</summary>
    Undone = 2,
}

/// <summary>A copy of the system that was written from a disk, and starts next, on trial.</summary>
/// <param name="Copy">The copy, <c>A</c> or <c>B</c>.</param>
/// <param name="Version">The version of its image.</param>
/// <param name="Generation">The generation of its image.</param>
public sealed record DiskUpdate(string Copy, string Version, string Generation);

/// <summary>The types of <see cref="IDeploy"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(DeploymentRequest))]
[JsonSerializable(typeof(DeploymentState))]
[JsonSerializable(typeof(DeploymentState[]))]
[JsonSerializable(typeof(DiskUpdate))]
[JsonSerializable(typeof(TunnelRequest))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(string))]
public sealed partial class DeployJson : JsonSerializerContext;
