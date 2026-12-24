// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;

namespace XenoAtom.Melody.Contracts;

/// <summary>The services of the machine: which ones run, why one does not run, and how to start and stop them. System offers it.</summary>
[MelodyContract("melody.services", 1, Json = typeof(ServicesJson))]
public interface IServices
{
    /// <summary>Gets the state of all services of the image.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The services, sorted by their id.</returns>
    [Idempotent]
    Task<ServiceStatus[]> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Tells why a service runs or does not run. The call fails with <see cref="JsonRpcErrorCodes.NotFound"/> when the image has no such service.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>What System knows about the service.</returns>
    [Idempotent]
    Task<ServiceExplanation> ExplainAsync(string service, CancellationToken cancellationToken = default);

    /// <summary>Gives the state of all services now, then each time one of them changes. A slow reader misses some states, but never the last one.</summary>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>All services each time, sorted by their id.</returns>
    [Idempotent]
    IAsyncEnumerable<ServiceStatus[]> WatchAsync(CancellationToken cancellationToken = default);

    /// <summary>Gets how long each service took to start.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The first start of each service of this boot.</returns>
    [Idempotent]
    Task<BootTrace> GetBootTraceAsync(CancellationToken cancellationToken = default);

    /// <summary>Gets the contracts of the machine. Each provider describes its own ones: every connection answers <c>rpc.discover</c>.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The contracts, sorted by their name.</returns>
    [Idempotent]
    Task<ContractInfo[]> ListContractsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Starts a service, also one that has failed too often, and waits until it is ready. It does nothing when the service runs. The call fails with
    /// <see cref="ServicesErrorCodes.StartFailed"/> and the reason when the service does not start.
    /// </summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="cancellationToken">Stops to wait. The service still starts.</param>
    /// <returns>A task that ends when the service is ready.</returns>
    [RequiresPermission("control", PermissionLevel.Restricted)]
    [Deadline(45)]
    Task StartAsync(string service, CancellationToken cancellationToken = default);

    /// <summary>Stops a service. It starts again when somebody calls it.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="cancellationToken">Stops to wait. The service still stops.</param>
    /// <returns>A task that ends when no process of the service exists.</returns>
    [RequiresPermission("control", PermissionLevel.Restricted)]
    [Deadline(30)]
    Task StopAsync(string service, CancellationToken cancellationToken = default);

    /// <summary>Stops a service, starts it, and waits until it is ready. It fails as <see cref="StartAsync"/> does.</summary>
    /// <param name="service">The id of the service.</param>
    /// <param name="cancellationToken">Stops to wait. The service still starts again.</param>
    /// <returns>A task that ends when the service is ready.</returns>
    [RequiresPermission("control", PermissionLevel.Restricted)]
    [Deadline(75)]
    Task RestartAsync(string service, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a group of settings, with the values that its service has or gets at its next start. The call fails with <see cref="JsonRpcErrorCodes.NotFound"/> when no service of the machine has the group.
    /// </summary>
    /// <param name="service">The name of the group, such as <c>melody.network</c>. It is the id of the service, or this id and one more word.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>All settings of the group, also those of each entry that it has now. There are none for the id of a service without settings.</returns>
    [Idempotent]
    [RequiresPermission("read-settings", PermissionLevel.Sensitive)]
    Task<ServiceSetting[]> ListSettingsAsync(string service, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes the value of this machine for a setting. A service that runs with another value starts again, and the call waits until it is ready. It fails with
    /// <see cref="JsonRpcErrorCodes.NotFound"/> when the machine has no such setting, with <see cref="JsonRpcErrorCodes.InvalidParams"/> when the setting cannot have the value, and with
    /// <see cref="JsonRpcErrorCodes.WrongState"/> when the value cannot be saved. It fails with <see cref="ServicesErrorCodes.Busy"/> while System changes something else, with <see cref="ServicesErrorCodes.StartFailed"/> and the reason when the service does not start, or when
    /// it refuses the value. The value is saved all the same.
    /// </summary>
    /// <param name="service">The name of the group, such as <c>melody.network</c>.</param>
    /// <param name="name">The path of the setting, such as <c>nameServers</c>, or <c>cards/52:54:00:12:34:56/address</c> for a member of an entry.</param>
    /// <param name="value">The value. The items of a list are separated by commas. <see langword="null"/> removes the value of this machine, so that the one of the image or of the service counts again.</param>
    /// <param name="cancellationToken">Stops to wait.</param>
    /// <returns>A task that ends when the value is saved, and the service has it.</returns>
    [RequiresPermission("change-settings", PermissionLevel.Restricted)]
    [Deadline(75)]
    Task ChangeSettingAsync(string service, string name, string? value, CancellationToken cancellationToken = default);

    /// <summary>Stops all services and switches the machine off.</summary>
    /// <param name="cancellationToken">Has no effect after the machine has begun to stop.</param>
    /// <returns>A task that ends when the machine has begun to stop.</returns>
    [RequiresPermission("power", PermissionLevel.Restricted)]
    Task PowerOffAsync(CancellationToken cancellationToken = default);

    /// <summary>Stops all services and starts the machine again.</summary>
    /// <param name="cancellationToken">Has no effect after the machine has begun to stop.</param>
    /// <returns>A task that ends when the machine has begun to stop.</returns>
    [RequiresPermission("power", PermissionLevel.Restricted)]
    Task RebootAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops all services and starts a generation of this image, without a restart of the machine. Its earlier failures do not count any more. When it does not work, the last one
    /// that worked starts again. The call fails with <see cref="JsonRpcErrorCodes.NotFound"/> when the machine does not have the generation, and with
    /// <see cref="JsonRpcErrorCodes.WrongState"/> when it was deployed and no PC has confirmed it. It fails with <see cref="ServicesErrorCodes.Busy"/> while System changes something that the restart would cut.
    /// </summary>
    /// <param name="generation">The id of the generation, or <see langword="null"/> for the last one that worked. In the setup and the rescue mode, it is the one that the machine would start after a restart.</param>
    /// <param name="cancellationToken">Has no effect after the services have begun to stop.</param>
    /// <returns>A task that ends when the services have begun to stop.</returns>
    [RequiresPermission("power", PermissionLevel.Restricted)]
    Task StartGenerationAsync(string? generation, CancellationToken cancellationToken = default);
}

/// <summary>The codes of <see cref="JsonRpcException.Code"/> that <see cref="IServices"/> has besides those of <see cref="JsonRpcErrorCodes"/>.</summary>
public static class ServicesErrorCodes
{
    /// <summary>The service did not start. The message tells why.</summary>
    public const int StartFailed = 1;

    /// <summary>System changes something else now, so this change cannot begin. The message tells what.</summary>
    public const int Busy = 2;
}

/// <summary>What a service does now.</summary>
public enum ServiceState
{
    /// <summary>It does not run, and nobody needs it.</summary>
    Stopped = 0,

    /// <summary>It should run, and waits for a condition of the machine.</summary>
    Waiting = 1,

    /// <summary>Its process exists, and is not ready yet.</summary>
    Starting = 2,

    /// <summary>It runs and answers.</summary>
    Ready = 3,

    /// <summary>It is asked to end, and its process still exists.</summary>
    Stopping = 4,

    /// <summary>It has failed, and starts again after a delay.</summary>
    Backoff = 5,

    /// <summary>It has failed too often. It starts again only by hand.</summary>
    Failed = 6,
}

/// <summary>The state of a service.</summary>
/// <param name="Id">The id of the service.</param>
/// <param name="Version">Its version.</param>
/// <param name="State">What it does now.</param>
/// <param name="Since">When this state began.</param>
/// <param name="ProcessId">Its process, or <see langword="null"/> when there is none.</param>
/// <param name="Restarts">How often it was started again after a failure, since the machine started or the service got another version.</param>
public sealed record ServiceStatus(string Id, string Version, ServiceState State, DateTimeOffset Since, int? ProcessId, int Restarts);

/// <summary>Why a service runs or does not run.</summary>
/// <param name="Status">Its state.</param>
/// <param name="Reason">Why it was started the last time: <c>boot</c> because it belongs to the target, <c>demand</c> because somebody called it, <c>hand</c> because somebody asked for it. Later versions can have more. <see langword="null"/> if it never was.</param>
/// <param name="RequestedBy">Who called it or asked for it, or the name of the target.</param>
/// <param name="WaitsFor">The conditions that are not true yet.</param>
/// <param name="WaitingConnections">How many clients wait until it is ready.</param>
/// <param name="LastFailure">Why it ended or did not start the last time that it failed.</param>
/// <param name="NextAttempt">When it starts again.</param>
public sealed record ServiceExplanation(ServiceStatus Status, string? Reason, string? RequestedBy, string[] WaitsFor, int WaitingConnections, string? LastFailure, DateTimeOffset? NextAttempt);

/// <summary>How the services started. All times are in microseconds since the start of the kernel.</summary>
/// <param name="Target">The target that was started.</param>
/// <param name="Services">The services that were asked for, in this order.</param>
public sealed record BootTrace(string Target, ServiceTrace[] Services);

/// <summary>The first start of a service.</summary>
/// <param name="Service">The id of the service.</param>
/// <param name="Reason">Why it was started, as in <see cref="ServiceExplanation.Reason"/>.</param>
/// <param name="RequestedBy">Who called it or asked for it, or the name of the target.</param>
/// <param name="Requested">When somebody needed it.</param>
/// <param name="Started">When its process was started, or <see langword="null"/>.</param>
/// <param name="Ready">When it was ready, or <see langword="null"/>.</param>
public sealed record ServiceTrace(string Service, string Reason, string RequestedBy, long Requested, long? Started, long? Ready);

/// <summary>A contract that a service of the machine offers.</summary>
/// <param name="Name">The name, such as <c>melody.time</c>.</param>
/// <param name="Version">The version, such as <c>1.2</c>.</param>
/// <param name="Provider">The id of the service, or <c>melody.system</c>.</param>
/// <param name="Permissions">The permissions that some of its methods need.</param>
public sealed record ContractInfo(string Name, string Version, string Provider, string[] Permissions);

/// <summary>A setting of a service.</summary>
/// <param name="Name">The path in its group, such as <c>servers</c>, or <c>cards/52:54:00:12:34:56/address</c> for a member of an entry. It is empty for a <paramref name="Problem"/> of the whole group.</param>
/// <param name="Value">The value that counts, as a text, or <see langword="null"/> when nobody sets one. The items of a list are separated by commas. It is never a secret.</param>
/// <param name="Source">Who sets it: <c>default</c> is the service itself, <c>image</c> the image, <c>machine</c> a value of <see cref="IServices.ChangeSettingAsync"/>, and <c>command-line</c> the
/// kernel parameter <c>melody.set</c>. The later one of these wins. There can be more of them in the future.</param>
/// <param name="Description">What the setting does and what a value looks like.</param>
/// <param name="Problem">Why something that was set does not count, or <see langword="null"/>. Then <paramref name="Value"/> is the one that counts instead. It does not repeat the wrong value.</param>
public sealed record ServiceSetting(string Name, string? Value, string Source, string Description, string? Problem = null);

/// <summary>The types of <see cref="IServices"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true)]
[JsonSerializable(typeof(ServiceStatus[]))]
[JsonSerializable(typeof(ServiceExplanation))]
[JsonSerializable(typeof(BootTrace))]
[JsonSerializable(typeof(ContractInfo[]))]
[JsonSerializable(typeof(ServiceSetting[]))]
public sealed partial class ServicesJson : JsonSerializerContext;
