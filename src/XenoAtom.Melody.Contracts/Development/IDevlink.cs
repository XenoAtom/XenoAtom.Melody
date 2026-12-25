// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Text.Json.Serialization;
using XenoAtom.Melody.Linux;

namespace XenoAtom.Melody.Contracts;

/// <summary>The door of the machine for the PCs that are paired with it. Only a development image has it. <c>PUT /files/&lt;sha256&gt;</c> at the same address stores a file.</summary>
[MelodyContract("melody.devlink", 1, Json = typeof(DevlinkJson), MaxAttachments = 1)]
public interface IDevlink
{
    /// <summary>Tells which machine this is, and what a program finds on it.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The machine.</returns>
    [Idempotent]
    Task<DeviceInfo> GetDeviceAsync(CancellationToken cancellationToken = default);

    /// <summary>Tells which files still have to be sent. The machine keeps the other ones for at least ten minutes from now on, and as long as it has space for them.</summary>
    /// <param name="hashes">The SHA-256 of each file, as 64 hexadecimal digits in lower case.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Those that the machine does not have.</returns>
    [Idempotent]
    Task<string[]> GetMissingFilesAsync(string[] hashes, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a file that the PC has sent, only to read. Whoever uses it copies it first and then checks the hash of the copy, because the file still belongs to this service. The call fails with
    /// <see cref="JsonRpcErrorCodes.NotFound"/> when the machine does not have the file.
    /// </summary>
    /// <param name="sha256">The SHA-256 of the file.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The file.</returns>
    [RequiresPermission("files", PermissionLevel.Restricted)]
    [Idempotent]
    Task<OwnedFd> OpenFileAsync(string sha256, CancellationToken cancellationToken = default);

    /// <summary>
    /// Tells the other tools who works with this machine. It is a courtesy and protects nothing: a tool asks before it changes something. The owner of a claim makes it longer with another call.
    /// </summary>
    /// <param name="owner">A name for people, such as that of a program and its folder.</param>
    /// <param name="minutes">For how long, from 1 to 60.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Whether the machine is now claimed by <paramref name="owner"/>, or by whom else.</returns>
    [Idempotent]
    Task<DeviceClaim> ClaimAsync(string owner, int minutes, CancellationToken cancellationToken = default);

    /// <summary>Ends a claim. It does nothing when somebody else has it.</summary>
    /// <param name="owner">The name of the claim.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the claim is gone.</returns>
    [Idempotent]
    Task ReleaseAsync(string owner, CancellationToken cancellationToken = default);

    /// <summary>Gives the PCs that are connected now, then each time one comes or goes. A PC stays some seconds after its last connection, because a command opens one only for a moment.</summary>
    /// <param name="cancellationToken">Ends the stream.</param>
    /// <returns>All PCs each time, the one that came first at the start.</returns>
    [Idempotent]
    IAsyncEnumerable<DevlinkSession[]> WatchSessionsAsync(CancellationToken cancellationToken = default);

    /// <summary>Gives the PCs that the machine lets in.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The PCs. The first one has paired the machine, and the other ones were added.</returns>
    [Idempotent]
    Task<PairedPc[]> ListPcsAsync(CancellationToken cancellationToken = default);

    /// <summary>Lets another PC in, which then has full control of the machine too. It is no error when it was already added with this name.</summary>
    /// <param name="name">Its name: letters from a to z, digits and hyphens. No other PC has it.</param>
    /// <param name="key">The SHA-256 of its public key, as 64 hexadecimal digits in lower case.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the PC can connect.</returns>
    [RequiresPermission("pair", PermissionLevel.Restricted)]
    [Idempotent]
    Task AddPcAsync(string name, string key, CancellationToken cancellationToken = default);

    /// <summary>Lets a PC that was added no longer in, and closes its connections. The one that has paired the machine cannot be removed: only a new pairing replaces it.</summary>
    /// <param name="name">Its name.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that ends when the PC has no connection any more.</returns>
    [RequiresPermission("pair", PermissionLevel.Restricted)]
    Task RemovePcAsync(string name, CancellationToken cancellationToken = default);
}

/// <summary>A machine.</summary>
/// <param name="Name">Its name, as the PC gave it.</param>
/// <param name="Version">The version of Melody.</param>
/// <param name="Generation">The generation of System that runs.</param>
/// <param name="Framework">The name of the shared framework, with which each program runs.</param>
/// <param name="FrameworkVersion">Its version.</param>
/// <param name="Assemblies">Its assemblies. A program brings only others, and those that differ.</param>
/// <param name="Claim">Who works with the machine now, or <see langword="null"/>. <see cref="DeviceClaim.IsGranted"/> is always <see langword="true"/> here: this call does not know who asks.</param>
public sealed record DeviceInfo(string Name, string Version, string Generation, string Framework, string FrameworkVersion, DeviceAssembly[] Assemblies, DeviceClaim? Claim)
{
    /// <summary>Gets the architecture for which a System or an image has to be built, <c>x64</c> or <c>arm64</c>, or <see langword="null"/> from an older version of Melody.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Architecture { get; init; }
}

/// <summary>An assembly of the shared framework.</summary>
/// <param name="File">The name of its file.</param>
/// <param name="Sha256">The SHA-256 of the file, as 64 hexadecimal digits in lower case.</param>
public sealed record DeviceAssembly(string File, string Sha256);

/// <summary>Who works with a machine.</summary>
/// <param name="IsGranted">Whether it is the one who asked.</param>
/// <param name="Owner">The name of whoever works with it.</param>
/// <param name="Left">How long the claim lasts, without another call.</param>
public sealed record DeviceClaim(bool IsGranted, string Owner, TimeSpan Left);

/// <summary>A PC that is connected with a machine. It has shown its key.</summary>
/// <param name="Pc">Its name, for people.</param>
/// <param name="Address">The address from which it came first.</param>
/// <param name="Since">Since when, by the clock of the machine.</param>
public sealed record DevlinkSession(string Pc, string Address, DateTimeOffset Since);

/// <summary>A PC that a machine lets in.</summary>
/// <param name="Name">The name that it got when it was added, or <see langword="null"/> for the PC that has paired the machine.</param>
/// <param name="Key">The SHA-256 of its public key, as 64 hexadecimal digits in lower case.</param>
public sealed record PairedPc(string? Name, string Key);

/// <summary>The types of <see cref="IDevlink"/>.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DeviceInfo))]
[JsonSerializable(typeof(DeviceClaim))]
[JsonSerializable(typeof(DevlinkSession[]))]
[JsonSerializable(typeof(PairedPc[]))]
[JsonSerializable(typeof(string[]))]
public sealed partial class DevlinkJson : JsonSerializerContext;
